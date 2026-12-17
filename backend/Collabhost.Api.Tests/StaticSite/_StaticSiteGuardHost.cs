using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

using Collabhost.Api.Platform;
using Collabhost.Api.Proxy;
using Collabhost.Api.Registry;
using Collabhost.Api.Supervisor;
using Collabhost.Api.Supervisor.Containment;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Shouldly;

namespace Collabhost.Api.Tests.StaticSite;

// A whole Collabhost (the real Program, its real composition) with a proxy app, for the static-site
// folder guard's tests. The proxy app is seeded the way an install seeds it, from a binary at
// Proxy:BinaryPath, and auto-started; the process runner records the launch instead of spawning
// anything, the proxy client records every configuration it is sent, and warnings are captured.
//
// Each host has a scratch folder of its own. A second host can boot on the first one's folders
// (an upgrade, or a restart) by passing it as the existing scratch.
public sealed class StaticSiteGuardHost : IAsyncDisposable
{
    public const string AdminKey = "01GUARD0TEST0KEY00000000";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly WebApplicationFactory<Program> _factory;
    private readonly bool _ownsScratch;

    private StaticSiteGuardHost(WebApplicationFactory<Program> factory, GuardScratch scratch, bool ownsScratch, RecordingRunner runner, CapturingCaddyClient caddy, WarningCapture warnings)
    {
        _factory = factory;
        _ownsScratch = ownsScratch;
        Scratch = scratch;
        Runner = runner;
        Caddy = caddy;
        Warnings = warnings;
        Client = factory.CreateClient();
        Client.DefaultRequestHeaders.Add("X-User-Key", AdminKey);
    }

    public GuardScratch Scratch { get; }

    public RecordingRunner Runner { get; }

    public CapturingCaddyClient Caddy { get; }

    public WarningCapture Warnings { get; }

    public HttpClient Client { get; }

    public IServiceProvider Services => _factory.Services;

    public ProxyManager Proxy => Services.GetRequiredService<ProxyManager>();

    public ProcessSupervisor Supervisor => Services.GetRequiredService<ProcessSupervisor>();

    public static Task<StaticSiteGuardHost> StartAsync() => StartAsync(new GuardHostOptions());

    public static async Task<StaticSiteGuardHost> StartAsync(GuardHostOptions options)
    {
        var ownsScratch = options.Scratch is null;
        var scratch = options.Scratch ?? GuardScratch.Create();

        foreach (var (fileName, json) in options.UserTypes)
        {
            await File.WriteAllTextAsync(Path.Combine(scratch.UserTypesDirectory, fileName), json);
        }

        var runner = new RecordingRunner();
        var caddy = new CapturingCaddyClient();
        var warnings = new WarningCapture();

        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder
            (
                builder =>
                {
                    builder.UseSetting("ConnectionStrings:Host", $"Data Source={Path.Combine(scratch.DataDirectory, "collabhost.db")}");
                    builder.UseSetting("Auth:AdminKey", AdminKey);
                    builder.UseSetting("TypeStore:UserTypesDirectory", scratch.UserTypesDirectory);
                    builder.UseSetting("Proxy:BaseDomain", "guard.internal");
                    builder.UseSetting("Proxy:AdminApiUrl", "http://localhost:29999");
                    builder.UseSetting("Proxy:BinaryPath", scratch.ProxyBinary);
                    builder.UseSetting("Proxy:ListenAddress", ":443");
                    builder.UseSetting("Proxy:CertLifetime", "168h");
                    builder.UseSetting("Hosting:ListenPort", "58400");
                    builder.UseSetting("Logging:LogLevel:Default", "Warning");

                    foreach (var (key, value) in options.Settings)
                    {
                        builder.UseSetting(key, value);
                    }

                    builder.ConfigureTestServices
                    (
                        services =>
                        {
                            services.AddSingleton<ICaddyClient>(caddy);
                            services.AddSingleton<IManagedProcessRunner>(runner);
                            services.AddSingleton<IProcessContainment, NullContainment>();
                            services.AddSingleton<IBootVersionWriter, NoBootVersionWriter>();
                            services.AddSingleton<ILoggerProvider>(warnings);
                        }
                    );
                }
            );

        // COLLABHOST_CONFIG_PATH is read once, while the host builds. Other hosts building at the
        // same moment would add the same optional, missing file, which changes nothing for them.
        if (options.ConfigurationFile is not null)
        {
            Environment.SetEnvironmentVariable("COLLABHOST_CONFIG_PATH", options.ConfigurationFile);
        }

        try
        {
            _ = factory.Services;
        }
        finally
        {
            if (options.ConfigurationFile is not null)
            {
                Environment.SetEnvironmentVariable("COLLABHOST_CONFIG_PATH", null);
            }
        }

        var host = new StaticSiteGuardHost(factory, scratch, ownsScratch, runner, caddy, warnings);

        // The proxy auto-starts at boot; wait until its launch is recorded on its record.
        await host.WaitForProxyLaunchAsync();

        return host;
    }

    public async Task<App> GetAppAsync(string slug) =>
        (await Services.GetRequiredService<AppStore>().GetBySlugAsync(slug, CancellationToken.None)).ShouldNotBeNull();

    public async Task<ManagedProcess> WaitForProxyLaunchAsync()
    {
        var proxy = await GetAppAsync("proxy");

        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (Supervisor.GetProcess(proxy.Id) is { Launch: not null } managed)
            {
                return managed;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException("The proxy's launch was never recorded.");
    }

    // REST registration of a file-server site of the given type with the given artifact location.
    public async Task<HttpResponseMessage> RegisterRestAsync(string slug, string location, string appTypeSlug = "static-site")
    {
        var payload = new
        {
            name = slug,
            displayName = slug,
            appTypeSlug,
            values = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal)
            {
                ["artifact"] = new(StringComparer.Ordinal) { ["location"] = location }
            }
        };

        return await Client.PostAsJsonAsync("/api/v1/apps", payload, _jsonOptions);
    }

    public async Task<HttpResponseMessage> StartRestAsync(string slug) =>
        await Client.PostAsync($"/api/v1/apps/{slug}/start", content: null);

    public async Task<HttpResponseMessage> StopRestAsync(string slug) =>
        await Client.PostAsync($"/api/v1/apps/{slug}/stop", content: null);

    // Writes a site row straight into the store, as a row from a release before the rule would
    // be: the store validates nothing, and registration would refuse these folders now.
    public async Task<App> SeedSiteRowAsync(string slug, string location, string appTypeSlug = "static-site")
    {
        var app = new App
        {
            Slug = slug,
            DisplayName = slug,
            AppTypeSlug = appTypeSlug
        };

        var artifact = new JsonObject { ["location"] = location }.ToJsonString();

        await Services.GetRequiredService<AppStore>().CreateWithOverridesAsync
        (
            app,
            [("artifact", artifact)],
            CancellationToken.None
        );

        return app;
    }

    public async Task<JsonObject> SyncAsync()
    {
        await Proxy.SyncRoutesAsync(CancellationToken.None);

        return Caddy.LastConfig.ShouldNotBeNull("the proxy was never sent a configuration");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();

        await _factory.DisposeAsync();

        // The host's pooled SQLite connection keeps the database file open after the host is
        // gone, which makes the scratch folder undeletable on Windows.
        SqliteConnection.ClearAllPools();

        if (_ownsScratch)
        {
            Scratch.Delete();
        }
    }
}

public sealed record GuardHostOptions
{
    public GuardScratch? Scratch { get; init; }

    public IDictionary<string, string> UserTypes { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public IDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string? ConfigurationFile { get; init; }
}

// The folders one host (or a host and its restart) runs on, all under one scratch root, and a
// sites folder beside them that overlaps none of Collabhost's own.
public sealed class GuardScratch
{
    private GuardScratch(string root)
    {
        Root = root;
        DataDirectory = Path.Combine(root, "collabhost-data");
        UserTypesDirectory = Path.Combine(root, "user-types");
        ProxyDirectory = Path.Combine(root, "proxy-bin");
        SitesDirectory = Path.Combine(root, "sites");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(UserTypesDirectory);
        Directory.CreateDirectory(ProxyDirectory);
        Directory.CreateDirectory(SitesDirectory);

        ProxyBinary = Path.Combine(ProxyDirectory, OperatingSystem.IsWindows() ? "caddy.exe" : "caddy");
        File.WriteAllText(ProxyBinary, "not a real proxy");
    }

    public string Root { get; }

    public string DataDirectory { get; }

    public string UserTypesDirectory { get; }

    public string ProxyDirectory { get; }

    public string ProxyBinary { get; }

    public string SitesDirectory { get; }

    public static GuardScratch Create() =>
        new(Path.Combine(Path.GetTempPath(), "collabhost-guard-tests", Guid.NewGuid().ToString("N")[..12]));

    // A folder under the sites folder, created, with a marker file.
    public string NewSite(string name)
    {
        var path = Path.Combine(SitesDirectory, name);

        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "index.html"), name);

        return path;
    }

    public void Delete()
    {
        try
        {
            // Links first, so the recursive delete never walks into what they point at.
            foreach (var entry in Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories).ToList())
            {
                var info = new DirectoryInfo(entry);

                if (info.Exists && info.LinkTarget is not null)
                {
                    info.Delete();
                }
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leaked temp folder doesn't fail a test.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }
}

public sealed class RecordingRunner : IManagedProcessRunner
{
    private readonly ConcurrentQueue<ProcessStartConfiguration> _starts = new();

    public IReadOnlyList<ProcessStartConfiguration> Starts => [.. _starts];

    public IProcessHandle Start(ProcessStartConfiguration configuration)
    {
        _starts.Enqueue(configuration);

        return new IdleHandle();
    }

    public Task<ProcessRunResult> RunToCompletionAsync
    (
        ProcessStartConfiguration configuration,
        TimeSpan timeout,
        CancellationToken ct = default
    ) =>
        Task.FromResult(new ProcessRunResult(0, false));
}

// A process that never exits on its own. Its PID belongs to no process, so nothing outside the
// supervisor ever acts on a real one.
public sealed class IdleHandle : IProcessHandle
{
    public int Pid => 0x7FFF_FFF0;

    public bool HasExited { get; private set; }

    public int? ExitCode { get; private set; }

    public event Action<int>? Exited;

    public bool TryGracefulShutdown() => false;

    public void Kill()
    {
        if (HasExited)
        {
            return;
        }

        HasExited = true;
        ExitCode = 0;
        Exited?.Invoke(0);
    }

    public void Dispose()
    {
    }
}

public sealed class CapturingCaddyClient : ICaddyClient
{
    private JsonObject? _lastConfig;

    public JsonObject? LastConfig => Volatile.Read(ref _lastConfig);

    public Task<bool> IsReadyAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<LoadConfigResult> LoadConfigAsync(JsonObject config, CancellationToken ct = default)
    {
        Volatile.Write(ref _lastConfig, (JsonObject)config.DeepClone());

        return Task.FromResult(LoadConfigResult.Ok());
    }

    public Task<JsonObject?> GetConfigAsync(CancellationToken ct = default) =>
        Task.FromResult<JsonObject?>(null);
}

// Warnings and above, and, apart, Information lines (which reach it only for categories a test
// turns up with a Logging:LogLevel setting: the host's default level is Warning).
public sealed class WarningCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly ConcurrentQueue<string> _information = new();

    public IReadOnlyList<string> All => [.. _warnings];

    public int Count(string fragment) =>
        _warnings.Count(warning => warning.Contains(fragment, StringComparison.Ordinal));

    public int CountInformation(string fragment) =>
        _information.Count(line => line.Contains(fragment, StringComparison.Ordinal));

    public ILogger CreateLogger(string categoryName) => new Capture(_warnings, _information);

    public void Dispose()
    {
    }

    private sealed class Capture(ConcurrentQueue<string> warnings, ConcurrentQueue<string> information) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>
        (
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel >= LogLevel.Warning)
            {
                warnings.Enqueue(formatter(state, exception));
            }
            else if (logLevel == LogLevel.Information)
            {
                information.Enqueue(formatter(state, exception));
            }
        }
    }
}

public sealed class NoBootVersionWriter : IBootVersionWriter
{
    public void Write(string dataDirectory, string version)
    {
    }
}

// What a route in a loaded proxy configuration does for one site.
public static class LoadedRoute
{
    public static JsonNode Find(JsonObject config, string slug)
    {
        var routes = config["apps"]!["http"]!["servers"]!.AsObject()
            .SelectMany(server => server.Value!["routes"]!.AsArray())
                .ToList();

        return routes.SingleOrDefault(route => string.Equals((string?)route!["@id"], $"route_{slug}", StringComparison.Ordinal))
            .ShouldNotBeNull($"no route for '{slug}' in the loaded configuration");
    }

    public static bool IsServiceUnavailable(JsonObject config, string slug) =>
        Find(config, slug).ToJsonString().Contains("\"status_code\":\"503\"", StringComparison.Ordinal);

    // Every vars.root the configuration hands the proxy, across all routes.
    public static IReadOnlyList<string> AllRoots(JsonObject config)
    {
        var roots = new List<string>();

        Walk(config);

        return roots;

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (string.Equals((string?)obj["handler"], "vars", StringComparison.Ordinal) && obj["root"] is JsonValue root)
                    {
                        roots.Add(root.GetValue<string>());
                    }

                    foreach (var (_, child) in obj)
                    {
                        Walk(child);
                    }

                    break;

                case JsonArray array:
                    foreach (var child in array)
                    {
                        Walk(child);
                    }

                    break;
            }
        }
    }
}
