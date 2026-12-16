using System.Text.RegularExpressions;

using Shouldly;

using Xunit;

namespace Collabhost.Api.Tests.Architecture;

// A folder reaches the proxy as a file-server root only as a ServeRoot, and only the static-site
// folder guard may make one: a ServeRoot made anywhere else in product code would carry a folder
// that skipped the guard. The constructor is internal (the tests build them to test the route
// builder), so the compiler can't hold this alone; this test does.
public partial class ServeRootConstructionTests
{
    private const string _guardFile = "StaticSite/_ServeRootGuard.cs";

    [GeneratedRegex(@"new\s+ServeRoot\s*\(|ServeRoot\s+\w+\s*=\s*new\s*\(", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex ServeRootConstruction { get; }

    [Fact]
    public void Only_the_static_site_folder_guard_constructs_a_ServeRoot()
    {
        var apiDirectory = ArchitectureTestHelpers.ApiProjectDirectory;

        var constructors = Directory.EnumerateFiles(apiDirectory, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(apiDirectory, path).Replace('\\', '/'))
                .Where
                (
                    relative => !relative.StartsWith("bin/", StringComparison.Ordinal)
                        && !relative.StartsWith("obj/", StringComparison.Ordinal)
                        && ServeRootConstruction.IsMatch(File.ReadAllText(Path.Combine(apiDirectory, relative)))
                )
                .Order(StringComparer.Ordinal)
                    .ToArray();

        constructors.ShouldBe
        (
            [_guardFile],
            "only the static-site folder guard may construct a ServeRoot; found construction in: "
                + string.Join(", ", constructors)
        );
    }
}
