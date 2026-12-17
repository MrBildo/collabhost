using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Collabhost.Api.Proxy;
using Collabhost.Api.StaticSite;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Collabhost.Api.Tests.StaticSite;

// The static-site folder rule where it is enforced: route generation, which every served folder
// passes through, the boot pass, and Start. Each test boots its own Collabhost (the real Program)
// with a proxy app, because each one moves the proxy's settings or Collabhost's rows. A host boots
// in about a second; these tests add roughly that much each to the suite's time. They join the
// "Api" collection because a test there sets COLLABHOST_DATA_PATH to a folder it later deletes, and a
// host booting meanwhile would take that folder as its data folder (see ApiFixture.cs).
[Collection("Api")]
public sealed class ServeRootEnforcementTests
{
    private const string _overlapPhrase = "must not be, contain or sit inside Collabhost's own folders";

    // Rows written by a release before the rule: one in Collabhost's data folder, one whose text
    // lets a visitor choose the folder, one relative. None reaches the proxy as a served folder.
    [Fact]
    public async Task RouteGeneration_RowsFromBeforeTheRule_ServeOnly503()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var relative = RelativeTextOutsideEveryProtectedFolder();

        // Precondition: resolved against the test's own working folder, the relative text lands
        // outside every protected folder, so only the relative-text check can refuse it.
        var check = await host.Services.GetRequiredService<ServeRootGuard>().BeginAsync(CancellationToken.None);

        check.Check(Path.GetFullPath(relative)).IsAccepted.ShouldBeTrue
        (
            $"the relative row's text '{relative}' resolves into a protected folder on this runner; pick another"
        );

        var dataRow = await host.SeedSiteRowAsync("old-data", host.Scratch.DataDirectory);
        var braceRow = await host.SeedSiteRowAsync("old-brace", Path.Combine(host.Scratch.SitesDirectory, "a{http.request.header.X-Root}"));
        var relativeRow = await host.SeedSiteRowAsync("old-relative", relative);

        var config = await host.SyncAsync();

        foreach (var (slug, reason, phrase) in new[]
        {
            (dataRow.Slug, ServeRootRefusalReason.Overlap, _overlapPhrase),
            (braceRow.Slug, ServeRootRefusalReason.Brace, "contains '{' or '}'"),
            (relativeRow.Slug, ServeRootRefusalReason.Relative, "is not a full path")
        })
        {
            LoadedRoute.IsServiceUnavailable(config, slug).ShouldBeTrue($"'{slug}' should get the 503 route");
            host.Proxy.IsRouteEnabled(slug).ShouldBeFalse();
            host.Warnings.Count($"Static site '{slug}' is not being served ({reason})").ShouldBe(1);

            using (var detail = JsonDocument.Parse(await host.Client.GetStringAsync($"/api/v1/apps/{slug}")))
            {
                detail.RootElement.GetProperty("status").GetString().ShouldBe("stopped", "the dashboard should show a refused site as stopped");
            }

            var start = await host.StartRestAsync(slug);
            var startText = await ReadTextAsync(start);

            start.StatusCode.ShouldBe(HttpStatusCode.Conflict, startText);
            startText.ShouldContain(phrase);

            (await host.GetAppAsync(slug)).StoppedByOperator.ShouldBeFalse();
        }

        foreach (var root in LoadedRoute.AllRoots(config))
        {
            root.IndexOfAny(['{', '}']).ShouldBe(-1, $"a served root carries a brace: {root}");
            Path.IsPathFullyQualified(root).ShouldBeTrue($"a served root is relative: {root}");
            root.ShouldNotStartWith(host.Scratch.DataDirectory, Case.Insensitive);
        }
    }

    // The proxy's storage moves into a served site through the proxy app's own settings, with no
    // restart of anything: the next sync refuses the site. Then a refusal sticks after its cause
    // goes away, and Start is what clears it.
    [Fact]
    public async Task ProxyStorageMovesIntoSite_RefusedAtNextSync_StaysRefusedUntilStart()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var site = host.Scratch.NewSite("moved-into");

        await RegisterAndStartAsync(host, "moved-into", site);

        LoadedRoute.AllRoots(await host.SyncAsync()).ShouldContain(site);

        await host.SetProxyDataHomeAsync(Path.Combine(site, "store"));

        var refused = await host.SyncAsync();

        LoadedRoute.IsServiceUnavailable(refused, "moved-into").ShouldBeTrue("the site contains the proxy's new data folder");
        host.Warnings.Count("Static site 'moved-into' is not being served (Overlap)").ShouldBe(1);

        await host.SetProxyDataHomeAsync(Path.Combine(host.Scratch.Root, "proxy-data-elsewhere"));

        var afterCauseGone = await host.SyncAsync();

        LoadedRoute.IsServiceUnavailable(afterCauseGone, "moved-into").ShouldBeTrue
        (
            "a refusal sticks: route generation never re-enables a route"
        );

        (await host.StartRestAsync("moved-into")).StatusCode.ShouldBe(HttpStatusCode.OK);

        LoadedRoute.AllRoots(await host.SyncAsync()).ShouldContain(site);
    }

    // Refused, then stopped by the operator: when the cause goes away the site stays stopped,
    // because a refusal and a Stop are the same route bit and nothing re-enables it.
    [Fact]
    public async Task RefusedThenStopped_CauseGone_StaysStopped()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var site = host.Scratch.NewSite("refused-stopped");

        await RegisterAndStartAsync(host, "refused-stopped", site);

        await host.SetProxyDataHomeAsync(Path.Combine(site, "store"));
        await host.SyncAsync();

        (await host.StopRestAsync("refused-stopped")).StatusCode.ShouldBe(HttpStatusCode.OK);

        await host.SetProxyDataHomeAsync(Path.Combine(host.Scratch.Root, "proxy-data-elsewhere"));

        var config = await host.SyncAsync();

        LoadedRoute.IsServiceUnavailable(config, "refused-stopped").ShouldBeTrue();
        host.Proxy.IsRouteEnabled("refused-stopped").ShouldBeFalse();
        (await host.GetAppAsync("refused-stopped")).StoppedByOperator.ShouldBeTrue();
    }

    // A served site whose folder now overlaps, refused at Start with no sync in between: Start
    // disables the route itself and asks for a sync, so it doesn't keep serving until the next one.
    [Fact]
    public async Task Start_FolderNowOverlaps_DisablesRouteAndSyncs()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var site = host.Scratch.NewSite("start-refused");

        await RegisterAndStartAsync(host, "start-refused", site);

        LoadedRoute.AllRoots(await host.SyncAsync()).ShouldContain(site);

        await host.SetProxyDataHomeAsync(Path.Combine(site, "store"));

        var start = await host.StartRestAsync("start-refused");

        start.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ReadTextAsync(start)).ShouldContain(_overlapPhrase);
        host.Proxy.IsRouteEnabled("start-refused").ShouldBeFalse();
        (await host.GetAppAsync("start-refused")).StoppedByOperator.ShouldBeFalse();

        // Start requested a sync; the background loop sends it.
        await WaitUntilAsync(() => host.Caddy.LastConfig is { } config && LoadedRoute.IsServiceUnavailable(config, "start-refused"));
    }

    // The proxy's settings can't be launched (its folder is gone): the guard checks the rest of
    // the set rather than refusing every site, says so once, and changes nothing in the supervisor.
    [Fact]
    public async Task ProxySettingsCannotLaunch_SafeSiteServed_OthersStillRefused_SupervisorUntouched()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var proxyBefore = await host.WaitForProxyLaunchAsync();
        var bootstrap = Directory.GetFiles(Path.Combine(host.Scratch.DataDirectory, "proxy")).Single();
        var bootstrapWritten = File.GetLastWriteTimeUtc(bootstrap);

        var safe = host.Scratch.NewSite("still-safe");

        await RegisterAndStartAsync(host, "still-safe", safe);

        await host.SeedSiteRowAsync("in-data", Path.Combine(host.Scratch.DataDirectory, "site"));
        await host.SeedSiteRowAsync("in-launched-storage", Path.Combine(host.Scratch.ProxyDirectory, "caddy", "site"));

        Directory.Delete(host.Scratch.ProxyDirectory, recursive: true);

        var config = await host.SyncAsync();

        await host.SyncAsync();
        (await host.StartRestAsync("still-safe")).StatusCode.ShouldBe(HttpStatusCode.OK);
        await host.SyncAsync();

        LoadedRoute.AllRoots(config).ShouldContain(safe);
        LoadedRoute.IsServiceUnavailable(config, "in-data").ShouldBeTrue();
        LoadedRoute.IsServiceUnavailable(config, "in-launched-storage").ShouldBeTrue
        (
            "the proxy as launched still keeps its keys in its working folder's caddy folder"
        );

        host.Warnings.Count("Couldn't work out where the proxy app would keep its keys").ShouldBe(1);

        var proxyAfter = host.Supervisor.GetProcess(proxyBefore.AppId).ShouldNotBeNull();

        proxyAfter.ShouldBeSameAs(proxyBefore, "the guard parked or replaced the running proxy's record");
        proxyAfter.Launch.ShouldNotBeNull();
        host.Runner.Starts.Count.ShouldBe(1);
        File.GetLastWriteTimeUtc(bootstrap).ShouldBe(bootstrapWritten, "the guard rewrote the proxy's bootstrap file");
    }

    // Flags that would make the proxy load a config or an environment Collabhost didn't give it are
    // removed from its arguments at launch, each with a warning; the injected --config stays.
    [Theory]
    [InlineData("run --resume", "--resume")]
    [InlineData("run -r", "-r")]
    [InlineData("run -er", "-r")]
    [InlineData("run --envfile override.env", "--envfile override.env")]
    [InlineData("run --envfile=override.env", "--envfile=override.env")]
    public async Task ProxyLaunch_ConfigOverrideFlags_Removed(string arguments, string removed)
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        (await host.PutSettingsAsync("proxy", "process", "arguments", arguments)).IsSuccessStatusCode.ShouldBeTrue();

        // Stop and start the proxy through the supervisor: a launch is what reads its arguments.
        // (The recording runner's proxy never leaves Starting, which Restart rejects.)
        var proxy = await host.GetAppAsync("proxy");

        await host.Supervisor.KillAppAsync(proxy.Id, CancellationToken.None);
        await host.Supervisor.StartAppAsync(proxy.Id, CancellationToken.None);

        var launched = host.Runner.Starts[^1].Arguments ?? "";

        launched.ShouldNotContain("--resume");
        launched.ShouldNotContain("--envfile");
        launched.Split(' ').ShouldNotContain("-r");
        launched.Split(' ').ShouldNotContain("-er");
        launched.ShouldContain("--config");
        host.Warnings.Count($"Removed '{removed}' from the proxy's arguments").ShouldBe(1);
    }

    // A type that serves files and starts with Collabhost, whose default folder is in Collabhost's
    // data folder: after a restart its route is still off. Auto-start enables routes at boot, so
    // the boot pass has to run after it.
    [Fact]
    public async Task Boot_AutoStartedSiteInDataFolder_RouteStaysDisabled()
    {
        var scratch = GuardScratch.Create();

        try
        {
            var userType = JsonSerializer.Serialize
            (
                new
                {
                    slug = "guard-autostart-docs",
                    displayName = "Auto-started docs",
                    description = "A file-server type that auto-starts, with its default folder in the data folder",
                    bindings = new
                    {
                        artifact = new { location = Path.Combine(scratch.DataDirectory, "docs") },
                        routing = new { domainPattern = "{slug}.{baseDomain}", serveMode = "FileServer", spaFallback = false },
                        autoStart = new { enabled = true }
                    }
                }
            ).Replace("\"autoStart\"", "\"auto-start\"", StringComparison.Ordinal);

            var options = new GuardHostOptions
            {
                Scratch = scratch,
                UserTypes = new Dictionary<string, string>(StringComparer.Ordinal) { ["guard-autostart-docs.json"] = userType }
            };

            await using (var first = await StaticSiteGuardHost.StartAsync(options))
            {
                var app = new Collabhost.Api.Registry.App
                {
                    Slug = "autostart-docs",
                    DisplayName = "autostart-docs",
                    AppTypeSlug = "guard-autostart-docs"
                };

                await first.Services.GetRequiredService<Collabhost.Api.Registry.AppStore>()
                    .CreateWithOverridesAsync(app, [], CancellationToken.None);
            }

            await using var restarted = await StaticSiteGuardHost.StartAsync(options);

            restarted.Proxy.IsRouteEnabled("autostart-docs").ShouldBeFalse();
            restarted.Warnings.Count("Static site 'autostart-docs' is not being served (Overlap)").ShouldBe(1);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            scratch.Delete();
        }
    }

    // A relative proxy storage path is where the proxy opens it, against the proxy's working
    // folder, never against Collabhost's.
    [Fact]
    public async Task Register_SiteAtRelativeProxyStorage_ResolvedAgainstProxyWorkingFolder_Refused()
    {
        await using var host = await StaticSiteGuardHost.StartAsync
        (
            new GuardHostOptions
            {
                Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["Proxy:StoragePath"] = "store" }
            }
        );

        var response = await host.RegisterRestAsync("at-store", Path.Combine(host.Scratch.ProxyDirectory, "store"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadTextAsync(response)).ShouldContain("the proxy's storage folder");
    }

    // A served folder replaced by a link into Collabhost's data folder after registration: the next
    // sync catches what registration couldn't see.
    [Fact]
    public async Task SiteFolderSwappedForLinkToData_RefusedAtNextSync()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var site = host.Scratch.NewSite("swapped");

        await RegisterAndStartAsync(host, "swapped", site);

        LoadedRoute.AllRoots(await host.SyncAsync()).ShouldContain(site);

        Directory.Delete(site, recursive: true);
        CreateDirectoryLink(site, host.Scratch.DataDirectory);

        var config = await host.SyncAsync();

        LoadedRoute.IsServiceUnavailable(config, "swapped").ShouldBeTrue();
        host.Warnings.Count("Static site 'swapped' is not being served (Overlap)").ShouldBe(1);
    }

    // A link to the data folder registered directly: canonicalization sees through it.
    [Fact]
    public async Task Register_LinkToDataFolder_Refused()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var link = Path.Combine(host.Scratch.SitesDirectory, "looks-safe");

        CreateDirectoryLink(link, host.Scratch.DataDirectory);

        var response = await host.RegisterRestAsync("looks-safe", link);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadTextAsync(response)).ShouldContain(_overlapPhrase);
    }

    // A folder whose text is local but which opens a network share (here a link to this machine's
    // own admin share, which would serve the data folder): what Windows reports it opens decides.
    [Fact]
    public async Task Register_LinkToNetworkShare_Refused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "network paths are a Windows form");

        await using var host = await StaticSiteGuardHost.StartAsync();

        var data = host.Scratch.DataDirectory;
        var share = $@"\\localhost\{data[0]}${data[2..]}";

        Assert.SkipUnless(Directory.Exists(share), "this account can't open its own drive's admin share");

        var link = Path.Combine(host.Scratch.SitesDirectory, "looks-local");

        try
        {
            Directory.CreateSymbolicLink(link, share);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"creating a symbolic link needs Developer Mode or the privilege: {ex.Message}");
        }

        var response = await host.RegisterRestAsync("looks-local", link);
        var text = await ReadTextAsync(response);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, text);
        text.ShouldContain("opens the network path");
    }

    // A protected folder this account isn't allowed to reach, as a Linux system install makes the
    // proxy's default folders: its unit hides /home, where the service user's never-created home
    // points. That is an Information line, not a warning (a fresh boot's journal must stay free of
    // warnings), and nothing about the verdicts changes: a site containing the folder and a site
    // inside it are both still refused. A folder whose links fail for any other reason (here a link
    // loop) still warns.
    [Fact]
    public async Task ProtectedFolderOutOfReach_InformationNotWarning_SitesStillRefused_OtherFailuresStillWarn()
    {
        // An if with a return, not SkipWhen, so the platform analyzer sees the Unix-only calls below
        // are guarded (it doesn't read Skip as leaving the method).
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows bypasses traverse checks, so a denial there stays a warning");

            return;
        }

        await using var host = await StaticSiteGuardHost.StartAsync
        (
            new GuardHostOptions
            {
                Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Logging:LogLevel:Collabhost.Api.StaticSite.ServeRootGuard"] = "Information"
                }
            }
        );

        var outer = host.Scratch.NewSite("outer");
        var locked = Path.Combine(outer, "locked");
        var dataHome = Path.Combine(locked, "home", "data");
        var dataFolder = Path.Combine(dataHome, "caddy");

        Directory.CreateDirectory(dataHome);
        File.SetUnixFileMode(locked, UnixFileMode.None);

        try
        {
            Assert.SkipWhen(CanLookInside(locked), "this account can look inside a folder it has no permission on (root)");

            await host.SetProxyDataHomeAsync(dataHome);
            await host.SeedSiteRowAsync("contains-it", outer);
            await host.SeedSiteRowAsync("inside-it", Path.Combine(dataFolder, "site"));

            var beside = host.Scratch.NewSite("beside");

            await RegisterAndStartAsync(host, "beside", beside);

            var config = await host.SyncAsync();

            LoadedRoute.AllRoots(config).ShouldContain(beside);
            LoadedRoute.IsServiceUnavailable(config, "contains-it").ShouldBeTrue();
            LoadedRoute.IsServiceUnavailable(config, "inside-it").ShouldBeTrue();
            host.Warnings.Count("Static site 'contains-it' is not being served (Overlap)").ShouldBe(1);
            host.Warnings.Count("Static site 'inside-it' is not being served (CouldNotVerify)").ShouldBe(1);

            host.Warnings.Count("Couldn't resolve the links").ShouldBe(0, string.Join('\n', host.Warnings.All));
            host.Warnings.CountInformation
            (
                $"the proxy's data folder (as its settings would launch it) at {dataFolder} is out of reach of Collabhost's account"
            ).ShouldBe(1);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var loop = Path.Combine(host.Scratch.Root, "loop");

        File.CreateSymbolicLink(loop, loop);

        await host.SetProxyDataHomeAsync(loop);
        await host.SyncAsync();

        host.Warnings.Count
        (
            $"Couldn't resolve the links in the proxy's data folder (as its settings would launch it) at {Path.Combine(loop, "caddy")}"
        ).ShouldBe(1, string.Join('\n', host.Warnings.All));

        static bool CanLookInside(string folder)
        {
            try
            {
                File.GetAttributes(Path.Combine(folder, "anything"));

                return true;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    // Quoted and partly quoted forms of the same flags: the runners remove the quotes, so the strip
    // has to see the arguments as the proxy will receive them. What reaches the runner is the kept
    // list, written so that both parsers read it the same way, with the injected --config last.
    [Theory]
    [InlineData("run \"--resume\"", "--resume")]
    [InlineData("run --res\"\"ume", "--resume")]
    [InlineData("run \"-r\"", "-r")]
    [InlineData("run -\"e\"r", "-r")]
    [InlineData("run \"--envfile\" override.env", "--envfile override.env")]
    [InlineData("run \"--envfile=override.env\"", "--envfile=override.env")]
    [InlineData("run --env\"file\" \"over ride.env\"", "--envfile over ride.env")]
    [InlineData("run -- --watch", "--")]
    public async Task ProxyLaunch_QuotedConfigOverrideFlags_Removed(string arguments, string removed)
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var launched = await RelaunchProxyAsync(host, arguments);

        host.Warnings.Count($"Removed '{removed}' from the proxy's arguments").ShouldBe(1);

        foreach (var grammar in new[] { CommandLineGrammar.Windows, CommandLineGrammar.Unix })
        {
            var received = CaddyRunArguments.Split(launched, grammar);

            received.ShouldNotContain("--resume");
            received.ShouldNotContain("--");
            received.ShouldNotContain(argument => argument.StartsWith("--envfile", StringComparison.Ordinal));
            received.ShouldNotContain(argument => argument.Length > 1 && argument[0] == '-' && argument[1] != '-' && argument.Contains('r', StringComparison.Ordinal));
            received[^2].ShouldBe("--config", $"{grammar} reads '{launched}' without the injected --config last");
        }

        await AssertRunnerReceivesAsync(arguments);
        await AssertRunnerReceivesAsync(launched);
    }

    // A flag that takes a value, left last, would take the --config Collabhost appends as its value,
    // and the proxy would load a Caddyfile from its working folder instead. Every value-taking flag
    // of `caddy run`, long and short, quoted, and at the end of a cluster whose boolean shorthands
    // stay.
    [Theory]
    [InlineData("run --pidfile", "--pidfile", new[] { "run" })]
    [InlineData("run --pingback", "--pingback", new[] { "run" })]
    [InlineData("run --adapter", "--adapter", new[] { "run" })]
    [InlineData("run --config", "--config", new[] { "run" })]
    [InlineData("run \"--pidfile\"", "--pidfile", new[] { "run" })]
    [InlineData("run -c", "-c", new[] { "run" })]
    [InlineData("run -wa", "-a", new[] { "run", "-w" })]
    [InlineData("run -rc", "-c", new[] { "run" })]
    public async Task ProxyLaunch_ValueFlagLeftLast_Removed(string arguments, string removed, string[] expected)
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var launched = await RelaunchProxyAsync(host, arguments);

        host.Warnings.Count($"Removed '{removed}' from the proxy's arguments").ShouldBe(1);

        foreach (var grammar in new[] { CommandLineGrammar.Windows, CommandLineGrammar.Unix })
        {
            var received = CaddyRunArguments.Split(launched, grammar);

            received.Take(expected.Length).ShouldBe(expected, false, $"{grammar} reads '{launched}' differently");
            received.Count.ShouldBe(expected.Length + 2, $"{grammar} reads '{launched}' with extra arguments");
            received[^2].ShouldBe("--config", $"{grammar} reads '{launched}' without the injected --config as a flag");
        }

        await AssertRunnerReceivesAsync(launched);
    }

    // Kept arguments keep their meaning, and an unclosed quote in the operator's text no longer
    // swallows the --config Collabhost appends after it.
    [Theory]
    [InlineData("run --watch", new[] { "run", "--watch" })]
    [InlineData("run --pidfile \"C:\\pid dir\\caddy.pid\"", new[] { "run", "--pidfile", "C:\\pid dir\\caddy.pid" })]
    [InlineData("run --pidfile --resume", new[] { "run", "--pidfile", "--resume" })]
    [InlineData("run --pidfile \"unclosed", new[] { "run", "--pidfile", "unclosed" })]
    [InlineData("run --pidfile \"a\\\"b\"", new[] { "run", "--pidfile", "a\"b" })]
    [InlineData("run --pidfile \"trailing\\\\\"", new[] { "run", "--pidfile", "trailing\\" })]
    public async Task ProxyLaunch_KeptArguments_ReceivedUnchanged(string arguments, string[] expected)
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        var launched = await RelaunchProxyAsync(host, arguments);

        host.Warnings.Count("from the proxy's arguments").ShouldBe(0);

        foreach (var grammar in new[] { CommandLineGrammar.Windows, CommandLineGrammar.Unix })
        {
            var received = CaddyRunArguments.Split(launched, grammar);

            received.Take(expected.Length).ShouldBe(expected, false, $"{grammar} reads '{launched}' differently");
            received.Count.ShouldBe(expected.Length + 2, $"{grammar} reads '{launched}' with extra arguments");
            received[^2].ShouldBe("--config");
        }

        await AssertRunnerReceivesAsync(arguments);
        await AssertRunnerReceivesAsync(launched);
    }

    // Inside quotes, "" is a literal quote to both parsers; then Go leaves the quoted span and .NET
    // stays in it. The strip reads the operator's text the way this platform's runner will.
    [Fact]
    public async Task ProxyLaunch_DoubledQuoteInsideQuotes_ReadAsThisPlatformsRunnerReadsIt()
    {
        await using var host = await StaticSiteGuardHost.StartAsync();

        const string arguments = "run --pidfile \"a\"\" b\"";

        var launched = await RelaunchProxyAsync(host, arguments);

        string[] expected = OperatingSystem.IsWindows()
            ? ["run", "--pidfile", "a\"", "b"]
            : ["run", "--pidfile", "a\" b"];

        foreach (var grammar in new[] { CommandLineGrammar.Windows, CommandLineGrammar.Unix })
        {
            CaddyRunArguments.Split(launched, grammar).Take(expected.Length).ShouldBe(expected, false, $"{grammar} reads '{launched}' differently");
        }

        await AssertRunnerReceivesAsync(arguments);
        await AssertRunnerReceivesAsync(launched);
    }

    // Sets the proxy's arguments and launches it again. A launch is what reads its arguments; the
    // recording runner's proxy never leaves Starting, which Restart rejects, so kill then start.
    private static async Task<string> RelaunchProxyAsync(StaticSiteGuardHost host, string arguments)
    {
        (await host.PutSettingsAsync("proxy", "process", "arguments", arguments)).IsSuccessStatusCode.ShouldBeTrue();

        var proxy = await host.GetAppAsync("proxy");

        await host.Supervisor.KillAppAsync(proxy.Id, CancellationToken.None);
        await host.Supervisor.StartAppAsync(proxy.Id, CancellationToken.None);

        return host.Runner.Starts[^1].Arguments ?? "";
    }

    // On Linux and macOS, hands the text to .NET's own split, the one the runners use, through a
    // real process that prints each argument it receives, and compares it with the strip's own
    // reading of the same text. On Windows the proxy splits the line itself with Go's parser, and
    // there is no Go program here to ask.
    private static async Task AssertRunnerReceivesAsync(string text)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = Process.Start
        (
            new ProcessStartInfo("printf", @"%s\0 " + text)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false
            }
        )!;

        var output = await process.StandardOutput.ReadToEndAsync();

        await process.WaitForExitAsync();

        output.Split('\0', StringSplitOptions.None)[..^1].ShouldBe
        (
            CaddyRunArguments.Split(text, CommandLineGrammar.Unix),
            false,
            $".NET split '{text}' differently from the strip"
        );
    }

    private static async Task RegisterAndStartAsync(StaticSiteGuardHost host, string slug, string location)
    {
        var register = await host.RegisterRestAsync(slug, location);

        register.StatusCode.ShouldBe(HttpStatusCode.Created, await register.Content.ReadAsStringAsync());

        var start = await host.StartRestAsync(slug);

        start.StatusCode.ShouldBe(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
    }

    // Enough ".." to climb out of any working folder, then a folder of its own: it resolves to a
    // folder at the filesystem root, outside everything Collabhost uses.
    private static string RelativeTextOutsideEveryProtectedFolder() =>
        Path.Combine([.. Enumerable.Repeat("..", 40), $"collabhost-guard-relative-{Guid.NewGuid().ToString("N")[..8]}"]);

    // A directory junction on Windows (no privilege needed), a symbolic link elsewhere.
    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);

            return;
        }

        using var process = Process.Start
        (
            new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        )!;

        process.WaitForExit();
        process.ExitCode.ShouldBe(0, process.StandardError.ReadToEnd());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        condition().ShouldBeTrue("the condition never held");
    }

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
}

file static class GuardHostSettingsExtensions
{
    public static async Task<HttpResponseMessage> PutSettingsAsync(this StaticSiteGuardHost host, string slug, string section, string field, object value) =>
        await host.Client.PutAsJsonAsync
        (
            $"/api/v1/apps/{slug}/settings",
            new
            {
                changes = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal)
                {
                    [section] = new(StringComparer.Ordinal) { [field] = value }
                }
            }
        );

    // Points the proxy app's XDG_DATA_HOME somewhere through its own settings, the way an operator
    // would. Takes effect for the proxy at its next restart; the guard reads it at the next check.
    public static async Task SetProxyDataHomeAsync(this StaticSiteGuardHost host, string folder)
    {
        var response = await host.PutSettingsAsync
        (
            "proxy",
            "environment-defaults",
            "variables",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["XDG_DATA_HOME"] = folder }
        );

        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync());
    }
}
