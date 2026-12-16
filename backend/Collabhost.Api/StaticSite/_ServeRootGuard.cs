using System.ComponentModel;
using System.Net;

using Collabhost.Api.Capabilities;
using Collabhost.Api.Capabilities.Configurations;
using Collabhost.Api.Data.AppTypes;
using Collabhost.Api.Proxy;
using Collabhost.Api.Registry;
using Collabhost.Api.Supervisor;

namespace Collabhost.Api.StaticSite;

// The one rule for the folder a file-server app (a static site, or any app type whose routing
// serves files) may have the proxy serve. A folder passes only when all three hold.
//
// Its text holds no braces. The proxy reads the root as a template on every request, expanding
// placeholders (request headers among them, so a visitor could choose the folder) and dropping
// the backslash of an escaped brace. Without braces it passes the text through unchanged, so the
// folder the proxy serves is the folder checked here.
//
// Its text is a full path. The proxy resolves a relative root against its own working folder,
// which is an editable setting of the proxy app, so a relative root names no fixed folder.
//
// It doesn't overlap any folder Collabhost or its proxy keeps secrets in: it isn't one, doesn't
// contain one, and doesn't sit inside one. Both sides are canonicalized first (links resolved,
// case and Unicode form folded) and compared by whole path segments.
//
// The protected folders are the ones this process actually uses, as it resolved them at startup,
// plus the proxy's storage and configuration folders worked out at every check from the proxy as
// launched and as its current settings would launch it. They are never read from an installer
// table, which would be a second model of the layout.
//
// The guard runs at registration, at boot, on every proxy route sync and at Start. The route sync
// is the enforcement: it is what every served root passes through, and it catches rows that
// predate the rule, an app type's default folder, a folder that became a link, and the proxy's
// storage moving under a site.
public sealed class ServeRootGuard
(
    CollabhostFolders folders,
    AppStore appStore,
    CapabilityStore capabilityStore,
    TypeStore typeStore,
    ProcessSupervisor supervisor,
    ProxySettings proxySettings,
    ILogger<ServeRootGuard> logger
)
{
    private const string _proxySlug = "proxy";

    private readonly CollabhostFolders _folders = folders
        ?? throw new ArgumentNullException(nameof(folders));

    private readonly AppStore _appStore = appStore
        ?? throw new ArgumentNullException(nameof(appStore));

    private readonly CapabilityStore _capabilityStore = capabilityStore
        ?? throw new ArgumentNullException(nameof(capabilityStore));

    private readonly TypeStore _typeStore = typeStore
        ?? throw new ArgumentNullException(nameof(typeStore));

    private readonly ProcessSupervisor _supervisor = supervisor
        ?? throw new ArgumentNullException(nameof(supervisor));

    private readonly ProxySettings _proxySettings = proxySettings
        ?? throw new ArgumentNullException(nameof(proxySettings));

    private readonly ILogger<ServeRootGuard> _logger = logger
        ?? throw new ArgumentNullException(nameof(logger));

    // What was last logged, so the set, a proxy-plan failure and an unresolvable folder are each
    // logged when they change, not on every sync.
    private readonly Lock _logLock = new();
    private string _loggedFolders = "";
    private string _loggedPlanFailure = "";
    private string _loggedUnresolved = "";

    // Works out the protected folders once, for a pass over one or more roots (a sync checks
    // every site against the same set).
    public async Task<ServeRootCheck> BeginAsync(CancellationToken ct)
    {
        var protectedFolders = new List<ProtectedFolder>(_folders.Enumerate());

        protectedFolders.AddRange(await ResolveProxyFoldersAsync(ct));

        var canonical = new List<CanonicalFolder>(protectedFolders.Count);
        var unresolved = new List<string>();

        foreach (var folder in protectedFolders)
        {
            string path;

            try
            {
                path = PathCanonicalizer.Canonicalize(folder.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Not fail-closed: refusing every site over one unreadable ancestor of one
                // protected folder would take every site dark. Its deepest ancestor that does
                // resolve, with the rest appended, still catches a link above the failure.
                path = PathCanonicalizer.CanonicalizeThroughAncestor(folder.Path);
                unresolved.Add($"{folder.Label} at '{folder.Path}' ({ex.Message})");
            }

            canonical.Add(new CanonicalFolder(folder, PathComparison.Segments(path)));
        }

        LogWhenChanged(protectedFolders, unresolved);

        return new ServeRootCheck(canonical);
    }

    // The verdict for one root, working the protected set out for it alone.
    public async Task<ServeRootVerdict> CheckAsync(string location, CancellationToken ct)
    {
        var check = await BeginAsync(ct);

        return check.Check(location);
    }

    // The verdict for an existing app, or null when the app serves no folder (no routing, a
    // reverse proxy, or no location set yet: route generation skips a file server with no
    // location, so there is nothing to check).
    public async Task<ServeRootVerdict?> CheckAppAsync(App app, ServeRootCheck check, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(check);

        var location = await ResolveServedLocationAsync(app, ct);

        return location is null ? null : check.Check(location);
    }

    public async Task<ServeRootVerdict?> CheckAppAsync(App app, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);

        var location = await ResolveServedLocationAsync(app, ct);

        return location is null ? null : (await BeginAsync(ct)).Check(location);
    }

    // The folder text an app's route would serve, or null when it serves none.
    public async Task<string?> ResolveServedLocationAsync(App app, CancellationToken ct)
    {
        if (!_typeStore.HasBinding(app.AppTypeSlug, "routing"))
        {
            return null;
        }

        var routing = await _capabilityStore.ResolveAsync<RoutingConfiguration>("routing", app, ct);

        if (routing is null || routing.ServeMode != ServeMode.FileServer)
        {
            return null;
        }

        var artifact = await _capabilityStore.ResolveAsync<ArtifactConfiguration>("artifact", app, ct);

        return string.IsNullOrWhiteSpace(artifact?.Location) ? null : artifact.Location;
    }

    private async Task<List<ProtectedFolder>> ResolveProxyFoldersAsync(CancellationToken ct)
    {
        var result = new List<ProtectedFolder>();

        var proxy = await _appStore.GetBySlugAsync(_proxySlug, ct);

        if (proxy is null)
        {
            // No proxy app: Collabhost runs no proxy, so nothing is served. A storage path set
            // anyway may still hold keys from an earlier proxy.
            if (_proxySettings.StoragePath is { } storagePath && Path.IsPathFullyQualified(storagePath))
            {
                result.Add(new ProtectedFolder("the proxy's storage folder", storagePath));
            }

            return result;
        }

        // (a) The proxy as launched. Kept after the process exits, because the keys it wrote
        // stay on disk. Read without the supervisor's lock: it is written once, before the
        // record is registered, and never changed.
        if (_supervisor.GetProcess(proxy.Id)?.Launch is { } launch)
        {
            result.AddRange
            (
                ProxyStorageFolders.For(launch.WorkingDirectory, launch.Environment, _proxySettings.StoragePath, "as launched")
            );
        }

        // (b) The proxy as its current settings would launch it: where it will write after its
        // next restart, so a site that contains that folder is refused before the keys land
        // there. Built by the same side-effect-free function every launch is built from.
        try
        {
            var plan = await _supervisor.PlanLaunchAsync(proxy, ct);

            result.AddRange
            (
                ProxyStorageFolders.For
                (
                    plan.DiscoveredProcess.WorkingDirectory,
                    plan.ChildEnvironment(),
                    _proxySettings.StoragePath,
                    "as its settings would launch it"
                )
            );

            LogPlanFailureWhenChanged("");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not fail-closed. While the plan fails, the proxy can't start under these settings
            // either (the start path builds every launch from the same plan), so nothing writes
            // to the folders they would name; refusing every site instead would take every
            // static site dark over one bad edit of the proxy app.
            LogPlanFailureWhenChanged(ex.Message);
        }

        return result;
    }

    private void LogWhenChanged(List<ProtectedFolder> protectedFolders, List<string> unresolved)
    {
        var folderText = string.Join('\n', protectedFolders.Select(folder => $"{folder.Label} at {folder.Path}"));
        var unresolvedText = string.Join('\n', unresolved);

        bool foldersChanged;
        bool unresolvedChanged;

        lock (_logLock)
        {
            foldersChanged = !string.Equals(folderText, _loggedFolders, StringComparison.Ordinal);
            unresolvedChanged = !string.Equals(unresolvedText, _loggedUnresolved, StringComparison.Ordinal);

            _loggedFolders = folderText;
            _loggedUnresolved = unresolvedText;
        }

        if (foldersChanged)
        {
            foreach (var folder in protectedFolders)
            {
                _logger.LogInformation("Static sites may not serve {Label} at {Path}", folder.Label, folder.Path);
            }
        }

        if (unresolvedChanged)
        {
            foreach (var entry in unresolved)
            {
                _logger.LogWarning
                (
                    "Couldn't resolve the links in {Folder}; static-site folders are compared against its nearest resolvable parent instead",
                    entry
                );
            }
        }
    }

    private void LogPlanFailureWhenChanged(string failure)
    {
        lock (_logLock)
        {
            if (string.Equals(failure, _loggedPlanFailure, StringComparison.Ordinal))
            {
                return;
            }

            _loggedPlanFailure = failure;
        }

        if (failure.Length > 0)
        {
            _logger.LogWarning
            (
                "Couldn't work out where the proxy app would keep its keys from its current settings ({Failure}). "
                + "Static-site folders are checked against Collabhost's own folders and the proxy as launched. "
                + "The proxy can't start under these settings either; fix the proxy app's settings.",
                failure
            );
        }
    }
}

// The protected folders for one pass, canonicalized once.
public sealed class ServeRootCheck
{
    private readonly IReadOnlyList<CanonicalFolder> _protected;

    internal ServeRootCheck(IReadOnlyList<CanonicalFolder> protectedFolders) => _protected = protectedFolders;

    public ServeRootVerdict Check(string location)
    {
        ArgumentNullException.ThrowIfNull(location);

        if (location.AsSpan().IndexOfAny('{', '}') >= 0)
        {
            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.Brace,
                $"artifact.location: '{location}' contains '{{' or '}}'. The proxy reads braces as placeholders, "
                + "so the folder it would serve isn't the one named. Use a folder whose path has no braces."
            );
        }

        if (!Path.IsPathFullyQualified(location))
        {
            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.Relative,
                $"artifact.location: '{location}' is not a full path. The proxy would resolve it against its own "
                + "working folder, which can change. Use the full path of a folder of the site's own."
            );
        }

        if (DescribeUncheckablePath(location) is { } uncheckable)
        {
            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.CouldNotVerify,
                $"artifact.location: couldn't verify '{location}': {uncheckable}. Use a local path."
            );
        }

        string[] segments;

        try
        {
            segments = PathComparison.Segments(PathCanonicalizer.Canonicalize(location));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.CouldNotVerify,
                $"artifact.location: couldn't verify the folder '{location}': {ex.Message} "
                + "Fix access to the folder, then try again."
            );
        }

        foreach (var folder in _protected)
        {
            var relation = PathComparison.Relate(segments, folder.Segments);

            if (relation == PathRelation.Unrelated)
            {
                continue;
            }

            var verb = relation switch
            {
                PathRelation.Is => "is",
                PathRelation.Contains => "contains",
                _ => "sits inside"
            };

            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.Overlap,
                $"artifact.location: '{location}' {verb} {folder.Folder.Label} ('{folder.Folder.Path}'). "
                + "A static site's folder must not be, contain or sit inside Collabhost's own folders; "
                + "give the site a folder of its own."
            );
        }

        return ServeRootVerdict.Accepted(new ServeRoot(location));
    }

    // Windows device paths (\\?\, \\.\) and UNC paths whose host is this machine: canonicalization
    // can't map them back to the local path they name, so they can't be compared.
    private static string? DescribeUncheckablePath(string location)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (location.StartsWith(@"\\?\", StringComparison.Ordinal) || location.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return "device paths can't be compared with Collabhost's folders";
        }

        if (!location.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var host = location[2..].Split('\\', 2)[0];

        var local = host is "." or "localhost"
            || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

        return local ? "a network path to this machine can't be compared with Collabhost's folders" : null;
    }
}

public enum ServeRootRefusalReason
{
    Brace,
    Relative,
    Overlap,
    CouldNotVerify
}

public sealed record ServeRootVerdict(ServeRoot? Root, ServeRootRefusalReason? Reason, string? Message)
{
    public bool IsAccepted => Root is not null;

    public static ServeRootVerdict Accepted(ServeRoot root) => new(root, null, null);

    public static ServeRootVerdict Refused(ServeRootRefusalReason reason, string message) => new(null, reason, message);
}

// A folder the guard accepted for the proxy to serve. Only the guard makes one (an architecture
// test holds that), and a file-server route carries one in place of text, so no route reaches
// the proxy with a root that skipped the guard, and none with an empty root, which the proxy
// would read as its own working folder.
public sealed class ServeRoot
{
    internal ServeRoot(string path) => Path = path;

    public string Path { get; }

    public override string ToString() => Path;
}

public sealed record ProtectedFolder(string Label, string Path);

internal sealed record CanonicalFolder(ProtectedFolder Folder, string[] Segments);

// The folders Collabhost itself uses, as this process resolved them at startup.
public sealed record CollabhostFolders
(
    string DataDirectory,
    string ContentRoot,
    string ProgramDirectory,
    string? ConfigurationFile,
    string CrashLogDirectory,
    string UserTypesDirectory
)
{
    public IEnumerable<ProtectedFolder> Enumerate()
    {
        yield return new ProtectedFolder("Collabhost's data folder", DataDirectory);
        yield return new ProtectedFolder("Collabhost's content root", ContentRoot);
        yield return new ProtectedFolder("Collabhost's program folder", ProgramDirectory);

        if (!string.IsNullOrWhiteSpace(ConfigurationFile) && Path.GetDirectoryName(Path.GetFullPath(ConfigurationFile)) is { } configurationFolder)
        {
            yield return new ProtectedFolder("Collabhost's configuration folder", configurationFolder);
        }

        yield return new ProtectedFolder("Collabhost's crash-log folder", CrashLogDirectory);
        yield return new ProtectedFolder("Collabhost's app-types folder", UserTypesDirectory);

        // INSTALL.md tells Linux and macOS operators to keep secrets.env (the admin key, the DNS
        // token) and otel.env in ~/.config/collabhost. Collabhost never reads the folder itself,
        // so this is the one entry taken from a convention rather than from a resolved value. The
        // user unit names %h/.config/collabhost literally, so the $HOME form is protected whatever
        // XDG_CONFIG_HOME says.
        if (OperatingSystem.IsWindows())
        {
            yield break;
        }

        if (Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } configHome
            && Path.IsPathFullyQualified(configHome))
        {
            yield return new ProtectedFolder("the operator's Collabhost secrets folder", Path.Combine(configHome, "collabhost"));
        }

        if (Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home
            && Path.IsPathFullyQualified(home))
        {
            yield return new ProtectedFolder("the operator's Collabhost secrets folder", Path.Combine(home, ".config", "collabhost"));
        }
    }
}
