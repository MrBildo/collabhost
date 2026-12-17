using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

using Collabhost.Api.StaticSite;

using Shouldly;

using Xunit;

namespace Collabhost.Api.Tests.Architecture;

// A folder reaches the proxy as a file-server root only as a ServeRoot, and only the guard's check
// may make one: a ServeRoot made anywhere else in product code would carry a folder that skipped
// the guard. The constructor is internal (the tests build them to test the route builder), so the
// compiler can't hold this alone; this test does. It reads the compiled assembly, not the source,
// so every C# spelling of a construction counts (new ServeRoot(...), a target-typed new(...) in an
// assignment, a return or an argument, and one inside a lambda or an async method, which the
// compiler moves into a nested type of the method's class).
public class ServeRootConstructionTests
{
    private static readonly Dictionary<short, OpCode> _opCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (OpCode)field.GetValue(null)!)
                .ToDictionary(code => code.Value);

    [Fact]
    public void Only_the_static_site_folder_guard_constructs_a_ServeRoot()
    {
        var constructors = ConstructionSites(typeof(ServeRoot).Assembly.Location);

        // Control: the guard's own construction is found, so an empty result can't mean the scan
        // read nothing.
        constructors.ShouldContain(site => site.StartsWith($"{nameof(ServeRootCheck)}.", StringComparison.Ordinal));

        var elsewhere = constructors
            .Where(site => !site.StartsWith($"{nameof(ServeRootCheck)}.", StringComparison.Ordinal))
                .ToArray();

        elsewhere.ShouldBeEmpty
        (
            "only the static-site folder guard may construct a ServeRoot; found construction in: "
                + string.Join(", ", elsewhere)
        );
    }

    // Every method that executes newobj on a ServeRoot constructor, as "OutermostType.Method".
    private static List<string> ConstructionSites(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var portableExecutable = new PEReader(stream);

        var metadata = portableExecutable.GetMetadataReader();
        var serveRootConstructors = ServeRootConstructorTokens(metadata);

        serveRootConstructors.ShouldNotBeEmpty("ServeRoot's constructor wasn't found in the assembly");

        var sites = new List<string>();

        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(typeHandle);

            foreach (var methodHandle in type.GetMethods())
            {
                var method = metadata.GetMethodDefinition(methodHandle);

                if (method.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                var il = portableExecutable.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();

                if (il is not null && ConstructsAny(il, serveRootConstructors))
                {
                    sites.Add($"{OutermostTypeName(metadata, type)}.{metadata.GetString(method.Name)}");
                }
            }
        }

        return sites;
    }

    private static HashSet<int> ServeRootConstructorTokens(MetadataReader metadata)
    {
        var tokens = new HashSet<int>();

        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(typeHandle);

            if (metadata.GetString(type.Name) != nameof(ServeRoot)
                || metadata.GetString(type.Namespace) != typeof(ServeRoot).Namespace)
            {
                continue;
            }

            foreach (var methodHandle in type.GetMethods())
            {
                if (metadata.GetString(metadata.GetMethodDefinition(methodHandle).Name) == ".ctor")
                {
                    tokens.Add(MetadataTokens.GetToken(methodHandle));
                }
            }
        }

        return tokens;
    }

    private static bool ConstructsAny(byte[] il, HashSet<int> constructorTokens)
    {
        var position = 0;

        while (position < il.Length)
        {
            var value = il[position] == 0xFE
                ? unchecked((short)(0xFE00 | il[position + 1]))
                : il[position];

            var code = _opCodes[value];

            position += code.Size;

            if (code == OpCodes.Newobj && constructorTokens.Contains(BitConverter.ToInt32(il, position)))
            {
                return true;
            }

            position += OperandSize(code.OperandType, il, position);
        }

        return false;
    }

    private static int OperandSize(OperandType operandType, byte[] il, int position) => operandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, position)),
        _ => 4
    };

    private static string OutermostTypeName(MetadataReader metadata, TypeDefinition type)
    {
        while (!type.GetDeclaringType().IsNil)
        {
            type = metadata.GetTypeDefinition(type.GetDeclaringType());
        }

        return metadata.GetString(type.Name);
    }
}
