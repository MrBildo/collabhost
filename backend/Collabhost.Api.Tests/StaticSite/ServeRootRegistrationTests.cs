using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Collabhost.Api.Authorization;
using Collabhost.Api.Data.AppTypes;
using Collabhost.Api.Mcp;
using Collabhost.Api.Registry;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Protocol;

using Shouldly;

using Xunit;

namespace Collabhost.Api.Tests.StaticSite;

// The static-site folder rule at registration, on both surfaces, from one table: each case is
// POSTed to /api/v1/apps and called through the MCP register_app tool, and both must refuse it
// with the same reason (or both accept it). The reason is asserted, not only the status: where the
// test runner's own folders are Collabhost's (the program folder is the test binaries' folder), a
// relative folder can also overlap, and only the reason tells a working text check from a
// missing one. In the "Api" collection for the reason ServeRootEnforcementTests gives.
[Collection("Api")]
public sealed class ServeRootRegistrationTests(ServeRootRegistrationTests.Host host)
    : IClassFixture<ServeRootRegistrationTests.Host>
{
    public enum Expect
    {
        Accepted,
        Brace,
        Relative,
        Overlap,
        NetworkPath,
        DevicePath,
        ProcessFolder
    }

    public static TheoryData<string, Expect> Cases()
    {
        var data = new TheoryData<string, Expect>
        {
            // Collabhost's own folders, every relation.
            { "data folder (is)", Expect.Overlap },
            { "parent of the data folder (contains)", Expect.Overlap },
            { "another app's data under the data folder (sits inside)", Expect.Overlap },
            { "content root", Expect.Overlap },
            { "proxy's storage folder, as its settings would launch it", Expect.Overlap },
            { "configuration folder", Expect.Overlap },
            { "dot-dot that resolves into the data folder", Expect.Overlap },
            { "data folder with a trailing separator", Expect.Overlap },
            { "a folder under the data folder that doesn't exist yet", Expect.Overlap },

            // Beside Collabhost's folders, not in them: compared by path segment, never by prefix.
            { "sibling whose name starts with the data folder's name", Expect.Accepted },
            { "a site folder of its own", Expect.Accepted },

            // Braces: the proxy reads the folder text as a template.
            { "request-header placeholder", Expect.Brace },
            { "unknown placeholder beside the data folder", Expect.Brace },
            { "a real folder named with braces", Expect.Brace },
            { "a lone closing brace", Expect.Brace },

            // Relative: the proxy would resolve it against its own working folder.
            { ".", Expect.Relative },
            { "public", Expect.Relative },
            { "dot-dot relative", Expect.Relative }
        };

        if (OperatingSystem.IsWindows())
        {
            data.Add("escaped brace that walks back to the parent", Expect.Brace);
            data.Add("drive-relative", Expect.Relative);
            data.Add("data folder in another case", Expect.Overlap);

            // Network paths, whatever machine they name and however they are spelled. Each of the
            // ones naming this machine served the proxy's keys before the rule.
            data.Add(@"UNC to localhost's admin share", Expect.NetworkPath);
            data.Add("UNC with forward slashes", Expect.NetworkPath);
            data.Add("UNC with mixed slashes", Expect.NetworkPath);
            data.Add("UNC to this machine's name", Expect.NetworkPath);
            data.Add("UNC to this machine's IPv6-literal host name", Expect.NetworkPath);
            data.Add("UNC to an address that doesn't answer", Expect.NetworkPath);
            data.Add("device path", Expect.DevicePath);
            data.Add("NT device path", Expect.DevicePath);
        }
        else
        {
            // Folders whose contents depend on the process opening them: through /proc/self the
            // proxy would serve its own root, working folder and open files.
            data.Add("/proc/self", Expect.ProcessFolder);
            data.Add("/proc", Expect.ProcessFolder);
            data.Add("/proc/thread-self", Expect.ProcessFolder);
            data.Add("/proc/self/cwd/..", Expect.ProcessFolder);
            data.Add("/dev/fd", Expect.ProcessFolder);

            // Folders that resolve out of /proc again, here to Collabhost's own working folder or
            // root and in the proxy to the proxy's: what decides is the way, not the end point.
            // The two links registered before the rule looked at the way. Here /proc/self/cwd
            // lands in the test binaries' folder, which is Collabhost's, and /dev/stdin may not
            // resolve at all (a pipe), so for those only the reason tells the rule from its absence.
            data.Add("/proc/self/cwd/<folder>", Expect.ProcessFolder);
            data.Add("a link to /proc/self, then root/<a site folder>", Expect.ProcessFolder);
            data.Add("a link to a link to /proc/self, then root/<a site folder>", Expect.ProcessFolder);

            if (new FileInfo("/dev/stdin").LinkTarget?.StartsWith("/proc/", StringComparison.Ordinal) ?? false)
            {
                data.Add("/dev/stdin", Expect.ProcessFolder);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Register_StaticSiteFolder_BothSurfacesAgree(string name, Expect expect)
    {
        var location = host.Location(name);

        var rest = await host.Guard.RegisterRestAsync(NewSlug(), location);
        var restBody = await ReadTextAsync(rest);

        var mcp = await host.RegisterMcpAsync(NewSlug(), location);
        var mcpText = mcp.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "";

        if (expect == Expect.Accepted)
        {
            rest.StatusCode.ShouldBe(HttpStatusCode.Created, restBody);
            (mcp.IsError ?? false).ShouldBeFalse(mcpText);

            return;
        }

        rest.StatusCode.ShouldBe(HttpStatusCode.BadRequest, restBody);
        (mcp.IsError ?? false).ShouldBeTrue(mcpText);

        var phrase = ReasonPhrase(expect);

        restBody.ShouldContain(phrase, Case.Sensitive, $"REST refused '{location}' for another reason: {restBody}");
        mcpText.ShouldContain(phrase, Case.Sensitive, $"MCP refused '{location}' for another reason: {mcpText}");
    }

    // A type that serves files from a folder of its own choosing: the location comes from the
    // type's default, with no override in the registration, and is still checked.
    [Fact]
    public async Task Register_UserTypeWithDefaultFolderInsideData_Refused()
    {
        var response = await host.Guard.Client.PostAsJsonAsync
        (
            "/api/v1/apps",
            new { name = NewSlug(), displayName = "docs", appTypeSlug = Host.DataDefaultTypeSlug }
        );

        var body = await ReadTextAsync(response);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        body.ShouldContain(ReasonPhrase(Expect.Overlap));
    }

    // No settings path moves the served folder: artifact.location is Locked and routing.serveMode
    // Derived, on REST and on MCP.
    [Theory]
    [InlineData("artifact", "location")]
    [InlineData("routing", "serveMode")]
    public async Task UpdateSettings_ServedFolderFields_RefusedOnBothSurfaces(string section, string field)
    {
        var slug = NewSlug();
        var site = host.Guard.Scratch.NewSite(slug);

        (await host.Guard.RegisterRestAsync(slug, site)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var value = string.Equals(field, "location", StringComparison.Ordinal)
            ? (object)host.Guard.Scratch.DataDirectory
            : "ReverseProxy";

        var rest = await host.Guard.Client.PutAsJsonAsync
        (
            $"/api/v1/apps/{slug}/settings",
            new { changes = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal) { [section] = new(StringComparer.Ordinal) { [field] = value } } }
        );

        rest.IsSuccessStatusCode.ShouldBeFalse(await rest.Content.ReadAsStringAsync());

        var mcp = await host.UpdateSettingsMcpAsync
        (
            slug,
            JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal) { [section] = new(StringComparer.Ordinal) { [field] = value } })
        );

        (mcp.IsError ?? false).ShouldBeTrue();

        var location = await host.ServedLocationAsync(slug);

        location.ShouldBe(site);
    }

    private static string ReasonPhrase(Expect expect) => expect switch
    {
        Expect.Brace => "contains '{' or '}'",
        Expect.Relative => "is not a full path",
        Expect.Overlap => "must not be, contain or sit inside Collabhost's own folders",
        Expect.NetworkPath => "static sites are served only from local folders",
        Expect.DevicePath => "is a device path",
        Expect.ProcessFolder => "whose contents depend on which process opens it",
        _ => throw new ArgumentOutOfRangeException(nameof(expect))
    };

    // Every string in a JSON body, decoded: the serializer escapes quotes and apostrophes, so the
    // raw body never matches a message containing them.
    private static async Task<string> ReadTextAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();

        try
        {
            using var document = JsonDocument.Parse(body);

            return string.Join(" | ", Strings(document.RootElement));
        }
        catch (JsonException)
        {
            return body;
        }

        static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => [element.GetString()!],
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Strings(property.Value)),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
            _ => []
        };
    }

    private static string NewSlug() => $"guard-{Guid.NewGuid().ToString("N")[..10]}";

    public sealed class Host : IAsyncLifetime
    {
        public const string DataDefaultTypeSlug = "guard-data-docs";

        private GuardScratch _scratch = null!;
        private string _configurationFolder = null!;

        public StaticSiteGuardHost Guard { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            _scratch = GuardScratch.Create();
            _configurationFolder = Path.Combine(_scratch.Root, "etc-collabhost");

            Directory.CreateDirectory(_configurationFolder);

            var userType = JsonSerializer.Serialize
            (
                new
                {
                    slug = DataDefaultTypeSlug,
                    displayName = "Docs in the data folder",
                    description = "A file-server type whose default folder is inside Collabhost's data folder",
                    bindings = new
                    {
                        artifact = new { location = Path.Combine(_scratch.DataDirectory, "docs") },
                        routing = new { domainPattern = "{slug}.{baseDomain}", serveMode = "FileServer", spaFallback = false }
                    }
                }
            );

            Guard = await StaticSiteGuardHost.StartAsync
            (
                new GuardHostOptions
                {
                    Scratch = _scratch,
                    UserTypes = new Dictionary<string, string>(StringComparer.Ordinal) { [$"{DataDefaultTypeSlug}.json"] = userType },
                    ConfigurationFile = Path.Combine(_configurationFolder, "appsettings.json")
                }
            );

            Directory.CreateDirectory(Path.Combine(_scratch.SitesDirectory, "{x}"));
        }

        public async ValueTask DisposeAsync()
        {
            await Guard.DisposeAsync();

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            _scratch.Delete();
        }

        public string Location(string name)
        {
            var data = _scratch.DataDirectory;
            var sites = _scratch.SitesDirectory;
            var separator = Path.DirectorySeparatorChar;

            return name switch
            {
                "data folder (is)" => data,
                "parent of the data folder (contains)" => _scratch.Root,
                "another app's data under the data folder (sits inside)" => Path.Combine(data, "app-data", "other"),
                "content root" => AppContext.BaseDirectory,
                "proxy's storage folder, as its settings would launch it" => Path.Combine(_scratch.ProxyDirectory, "caddy"),
                "configuration folder" => _configurationFolder,
                "dot-dot that resolves into the data folder" => Path.Combine(sites, "..", "collabhost-data", "site"),
                "data folder with a trailing separator" => data + separator,
                "a folder under the data folder that doesn't exist yet" => Path.Combine(data, "not-yet", "site"),
                "sibling whose name starts with the data folder's name" => CreateFolder(data + "-stage"),
                "a site folder of its own" => _scratch.NewSite($"own-{Guid.NewGuid().ToString("N")[..6]}"),
                "request-header placeholder" => Path.Combine(sites, "a{http.request.header.X-Root}"),
                "unknown placeholder beside the data folder" => data + "{name}",
                "a real folder named with braces" => Path.Combine(sites, "{x}"),
                "a lone closing brace" => Path.Combine(sites, "a}"),
                "." => ".",
                "public" => "public",
                "dot-dot relative" => Path.Combine("..", "x"),
                "escaped brace that walks back to the parent" => sites + @"\a\{\..\..\collabhost-data",
                "drive-relative" => "C:site",
                "data folder in another case" => data.ToUpperInvariant(),
                "UNC to localhost's admin share" => AdminShare(@"\\localhost\", data),
                "UNC with forward slashes" => AdminShare("//localhost/", data).Replace('\\', '/'),
                "UNC with mixed slashes" => AdminShare(@"/\localhost\", data),
                "UNC to this machine's name" => AdminShare($@"\\{Environment.MachineName}\", data),
                "UNC to this machine's IPv6-literal host name" => AdminShare(@"\\0--1.ipv6-literal.net\", data),
                "UNC to an address that doesn't answer" => @"\\192.0.2.1\share\site",
                "device path" => @"\\?\" + data,
                "NT device path" => @"\??\" + data,
                "/proc/self" or "/proc" or "/proc/thread-self" or "/proc/self/cwd/.." or "/dev/fd" or "/dev/stdin" => name,
                "/proc/self/cwd/<folder>" => $"/proc/self/cwd/site-{Guid.NewGuid().ToString("N")[..6]}",
                "a link to /proc/self, then root/<a site folder>" =>
                    LinkTo("/proc/self") + "/root" + _scratch.NewSite($"own-{Guid.NewGuid().ToString("N")[..6]}"),
                "a link to a link to /proc/self, then root/<a site folder>" =>
                    LinkTo(LinkTo("/proc/self")) + "/root" + _scratch.NewSite($"own-{Guid.NewGuid().ToString("N")[..6]}"),
                _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such case")
            };
        }

        public async Task<CallToolResult> RegisterMcpAsync(string name, string installDirectory)
        {
            await using var scope = Guard.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;

            var tools = new RegistrationTools
            (
                services.GetRequiredService<AppStore>(),
                services.GetRequiredService<TypeStore>(),
                services.GetRequiredService<CreateAppOperation>(),
                services.GetRequiredService<DeleteAppOperation>(),
                services.GetRequiredService<ICurrentUser>(),
                services.GetRequiredService<AppDataPathResolver>(),
                services.GetRequiredService<McpRequestAuthenticator>()
            );

            return await tools.RegisterAppAsync
            (
                name,
                "static-site",
                installDirectory,
                settings: null,
                authKey: StaticSiteGuardHost.AdminKey,
                CancellationToken.None
            );
        }

        public async Task<CallToolResult> UpdateSettingsMcpAsync(string slug, string settings)
        {
            await using var scope = Guard.Services.CreateAsyncScope();

            var tools = ActivatorUtilities.CreateInstance<ConfigurationTools>(scope.ServiceProvider);

            return await tools.UpdateSettingsAsync(slug, settings, StaticSiteGuardHost.AdminKey, CancellationToken.None);
        }

        public async Task<string?> ServedLocationAsync(string slug)
        {
            var app = await Guard.GetAppAsync(slug);

            return await Guard.Services
                .GetRequiredService<Collabhost.Api.StaticSite.ServeRootGuard>()
                    .ResolveServedLocationAsync(app, CancellationToken.None);
        }

        // A local folder through its drive's administrative share, e.g. \\localhost\C$\x for C:\x.
        private static string AdminShare(string prefix, string localPath) =>
            $"{prefix}{localPath[0]}${localPath[2..]}";

        // A symbolic link in the sites folder (Linux and macOS: no privilege needed) to target.
        private string LinkTo(string target)
        {
            var link = Path.Combine(_scratch.SitesDirectory, $"link-{Guid.NewGuid().ToString("N")[..6]}");

            Directory.CreateSymbolicLink(link, target);

            return link;
        }

        private static string CreateFolder(string path)
        {
            Directory.CreateDirectory(path);

            return path;
        }
    }
}
