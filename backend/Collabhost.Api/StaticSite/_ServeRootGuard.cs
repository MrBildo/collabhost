using System.ComponentModel;
using System.Text;

using Collabhost.Api.Capabilities;
using Collabhost.Api.Capabilities.Configurations;
using Collabhost.Api.Data.AppTypes;
using Collabhost.Api.Proxy;
using Collabhost.Api.Registry;
using Collabhost.Api.Supervisor;

namespace Collabhost.Api.StaticSite;

// The one rule for the folder a file-server app (a static site, or any app type whose routing
// serves files) may have the proxy serve. A folder passes only when all of these hold.
//
// Its text holds no braces. The proxy reads the root as a template on every request, expanding
// placeholders (request headers among them, so a visitor could choose the folder) and dropping
// the backslash of an escaped brace. Without braces it passes the text through unchanged, so the
// folder the proxy serves is the folder checked here.
//
// Its text is a full path. The proxy resolves a relative root against its own working folder,
// which is an editable setting of the proxy app, so a relative root names no fixed folder.
//
// It is a local folder. On Windows a network path (UNC, in any spelling, or a drive or link that
// opens one) is refused: a share of this machine's own disk would serve Collabhost's folders
// under a path that shares no segment with theirs, and no list of this machine's names is
// complete.
//
// It isn't a folder whose contents depend on the process opening it (/proc on Linux, /dev/fd on
// macOS): the guard resolves the folder in Collabhost's process and the proxy opens it in its own.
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
        var unresolved = new List<UnresolvedFolder>();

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
                // resolve, with the rest appended as written, still catches a link above the
                // failure. Sites are compared against that whole path, never against the
                // ancestor alone.
                path = PathCanonicalizer.CanonicalizeThroughAncestor(folder.Path);
                unresolved.Add(new UnresolvedFolder(folder, path, ex.Message, IsOutOfReach(ex)));
            }

            canonical.Add(new CanonicalFolder(folder, PathComparison.Segments(path)));
        }

        LogWhenChanged(protectedFolders, unresolved);

        return new ServeRootCheck(canonical, ProcessDependentFolders.Enumerate());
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

    // Linux and macOS refuse a path lookup (EACCES, which .NET raises as UnauthorizedAccessException)
    // only when a folder on the way can't be searched by the calling account; looking at the final
    // folder itself needs no permission. Every other lookup of that path, the proxy's opening or
    // creating it included, walks the same folders with the same account and mount table (the
    // supervisor starts the proxy with no other user and in no other namespace), so it is refused
    // the same way: the proxy can neither keep keys there nor serve them. The proxy could get
    // further only through something attached to its own binary: a setuid bit or a file capability
    // (the shipped system unit sets NoNewPrivileges, under which the kernel ignores both), or a
    // security-module profile of its own (SELinux, AppArmor). A hardened install creates this case
    // on purpose: systemd's ProtectHome hides /home, where the service user's never-created home
    // folder points, so the proxy's default folders and the secrets folder convention all land
    // there. Windows lets a process open what is below a folder it can't open (traverse checking is
    // bypassed for every account by default), so there a denial says nothing about what the proxy
    // can reach, and stays a warning.
    private static bool IsOutOfReach(Exception ex) =>
        !OperatingSystem.IsWindows() && ex is UnauthorizedAccessException;

    private void LogWhenChanged(List<ProtectedFolder> protectedFolders, List<UnresolvedFolder> unresolved)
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
                if (entry.OutOfReach)
                {
                    _logger.LogInformation
                    (
                        "{Label} at {Path} is out of reach of Collabhost's account ({Reason}). The proxy runs as the same "
                        + "account, so it can't keep or serve files there either; static-site folders are still compared against {Compared}",
                        entry.Folder.Label,
                        entry.Folder.Path,
                        entry.Reason,
                        entry.ComparedPath
                    );

                    continue;
                }

                _logger.LogWarning
                (
                    "Couldn't resolve the links in {Label} at {Path} ({Reason}); static-site folders are compared against "
                    + "{Compared}, its nearest resolvable parent with the rest of its path as written",
                    entry.Folder.Label,
                    entry.Folder.Path,
                    entry.Reason,
                    entry.ComparedPath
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

    private readonly IReadOnlyList<ProcessFolder> _processFolders;

    internal ServeRootCheck(IReadOnlyList<CanonicalFolder> protectedFolders, IReadOnlyList<string> processFolders)
    {
        _protected = protectedFolders;
        _processFolders = [.. processFolders.Select(path => new ProcessFolder(path, PathComparison.Segments(path)))];
    }

    private sealed record ProcessFolder(string Path, string[] Segments);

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

        string fullPath;

        try
        {
            fullPath = Path.GetFullPath(location);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return CouldNotVerify(location, ex.Message);
        }

        // Decided on the path as Windows will open it, not on the text: every spelling of a network
        // path (forward or mixed slashes included) comes out of GetFullPath starting with \\.
        if (IsDevicePath(fullPath))
        {
            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.CouldNotVerify,
                $"artifact.location: '{location}' is a device path, which can't be compared with Collabhost's own folders. "
                + "Use the local path of a folder of the site's own."
            );
        }

        if (IsNetworkPath(fullPath))
        {
            return NetworkPath(location, "is a network path");
        }

        string canonical;

        try
        {
            // Before the end point is resolved: through a process folder the end point may not
            // resolve here at all (/dev/stdin on a pipe), and the way is the answer either way.
            if (ProcessFolderOnTheWay(fullPath) is { } onTheWay)
            {
                return ServeRootVerdict.Refused
                (
                    ServeRootRefusalReason.ProcessFolder,
                    $"artifact.location: '{location}' leads through '{onTheWay.Path}', whose contents depend on which "
                    + "process opens it, so the proxy would serve something other than the folder Collabhost checked. "
                    + "Give the site a folder of its own."
                );
            }

            canonical = PathCanonicalizer.Canonicalize(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            return CouldNotVerify(location, ex.Message);
        }

        // A local-looking path can still open a network share: a mapped drive, or a link to a
        // share. Windows reports where it really opens.
        if (IsNetworkPath(canonical))
        {
            return NetworkPath(location, $"opens the network path '{canonical}'");
        }

        var segments = PathComparison.Segments(canonical);

        foreach (var folder in _processFolders)
        {
            var relation = PathComparison.Relate(segments, folder.Segments);

            if (relation == PathRelation.Unrelated)
            {
                continue;
            }

            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.ProcessFolder,
                $"artifact.location: '{location}' {Verb(relation)} '{folder.Path}', whose contents depend on which process "
                + "opens it, so the proxy would serve something other than the folder Collabhost checked. "
                + "Give the site a folder of its own."
            );
        }

        foreach (var folder in _protected)
        {
            var relation = PathComparison.Relate(segments, folder.Segments);

            if (relation == PathRelation.Unrelated)
            {
                continue;
            }

            return ServeRootVerdict.Refused
            (
                ServeRootRefusalReason.Overlap,
                $"artifact.location: '{location}' {Verb(relation)} {folder.Folder.Label} ('{folder.Folder.Path}'). "
                + "A static site's folder must not be, contain or sit inside Collabhost's own folders; "
                + "give the site a folder of its own."
            );
        }

        return ServeRootVerdict.Accepted(new ServeRoot(location));
    }

    // The first process folder the resolution of fullPath steps into, following each link one
    // hop at a time, or null. The end point can lie outside every process folder while the way
    // to it doesn't: /proc/self/cwd/x, a link to /proc/self, and /dev/stdin (a link into
    // /proc/self/fd) resolve to Collabhost's own working folder or files here and to the proxy's
    // in the proxy. This walk only adds refusals: every other comparison is made on the operating
    // system's own resolution of the folder, so a gap in the walk leaves a folder to those
    // comparisons and never lets one past them.
    private ProcessFolder? ProcessFolderOnTheWay(string fullPath)
    {
        // Linux's limit on links followed in one resolution; past it the resolution below fails too.
        const int maximumLinks = 40;

        if (_processFolders.Count == 0)
        {
            return null;
        }

        var pending = new Stack<string>();
        var current = "/";
        var links = 0;

        Push(pending, fullPath);

        while (pending.TryPop(out var component))
        {
            if (component is ".")
            {
                continue;
            }

            if (component is "..")
            {
                // Inside a link's target, ".." leaves the folder the walk has resolved to so far.
                current = Path.GetDirectoryName(current) ?? "/";

                continue;
            }

            var next = Path.Join(current, component);
            var segments = PathComparison.Segments(next);

            foreach (var folder in _processFolders)
            {
                if (PathComparison.Relate(segments, folder.Segments) is PathRelation.Is or PathRelation.SitsInside)
                {
                    return folder;
                }
            }

            string? target;

            try
            {
                target = new FileInfo(next).LinkTarget;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Not there yet: the rest is read as written, as the canonicalizer reads it.
                target = null;
            }

            if (target is null)
            {
                current = next;

                continue;
            }

            if (++links > maximumLinks)
            {
                return null;
            }

            if (Path.IsPathRooted(target))
            {
                current = "/";
            }

            Push(pending, target);
        }

        return null;

        // Pushed last component first, so the first comes off the stack first.
        static void Push(Stack<string> pending, string path)
        {
            var components = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

            for (var index = components.Length - 1; index >= 0; index--)
            {
                pending.Push(components[index]);
            }
        }
    }

    private static string Verb(PathRelation relation) => relation switch
    {
        PathRelation.Is => "is",
        PathRelation.Contains => "contains",
        _ => "sits inside"
    };

    private static ServeRootVerdict CouldNotVerify(string location, string detail) =>
        ServeRootVerdict.Refused
        (
            ServeRootRefusalReason.CouldNotVerify,
            $"artifact.location: couldn't verify the folder '{location}': {detail} "
            + "Fix access to the folder, then try again."
        );

    // Refused whatever machine the share is on. No list of this machine's names can be complete
    // (its addresses on every network, Windows' IPv6-literal host names, DNS and hosts-file
    // aliases), and a share of its own disk would serve Collabhost's folders under a path that
    // shares no segment with theirs.
    private static ServeRootVerdict NetworkPath(string location, string what) =>
        ServeRootVerdict.Refused
        (
            ServeRootRefusalReason.NetworkPath,
            $"artifact.location: '{location}' {what}. Collabhost can't tell a share on another machine from a share "
            + "of its own disk, so static sites are served only from local folders. "
            + "Copy the site to a local folder of its own."
        );

    // \\?\ and \\.\ (the Win32 device namespaces) and \??\ (the NT one, which Windows also opens).
    private static bool IsDevicePath(string fullPath) =>
        OperatingSystem.IsWindows()
            && (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)
                || fullPath.StartsWith(@"\??\", StringComparison.Ordinal));

    private static bool IsNetworkPath(string fullPath) =>
        OperatingSystem.IsWindows() && fullPath.StartsWith(@"\\", StringComparison.Ordinal);
}

// Folders whose contents depend on which process opens them. The guard resolves a folder in
// Collabhost's process and the proxy opens it in its own, so through one of these the two see
// different folders: /proc/self is Collabhost's process entry to the guard and the proxy's own to
// the proxy, whose root, working folder and open files it holds. /dev/fd is the same on macOS (on
// Linux it is a link into /proc). A procfs mounted somewhere else is found in the mount table.
// Windows has no such folder.
internal static class ProcessDependentFolders
{
    private const string _mountTable = "/proc/self/mounts";

    public static IReadOnlyList<string> Enumerate()
    {
        if (OperatingSystem.IsWindows())
        {
            return [];
        }

        var folders = new List<string> { "/proc", "/dev/fd" };

        try
        {
            foreach (var line in File.ReadLines(_mountTable))
            {
                // device mount-point type options dump pass, the mount point octal-escaped.
                var fields = line.Split(' ');

                if (fields.Length > 2 && string.Equals(fields[2], "proc", StringComparison.Ordinal))
                {
                    var mountPoint = UnescapeOctal(fields[1]);

                    if (!folders.Contains(mountPoint, StringComparer.Ordinal))
                    {
                        folders.Add(mountPoint);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No mount table (macOS) or none readable: the fixed folders still apply.
        }

        return folders;
    }

    // The mount table writes a space, tab, newline or backslash in a path as \ and three octal digits.
    private static string UnescapeOctal(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        var result = new StringBuilder(field.Length);
        var index = 0;

        while (index < field.Length)
        {
            if (field[index] == '\\'
                && index + 3 < field.Length
                && IsOctal(field[index + 1]) && IsOctal(field[index + 2]) && IsOctal(field[index + 3]))
            {
                result.Append((char)(((field[index + 1] - '0') * 64) + ((field[index + 2] - '0') * 8) + (field[index + 3] - '0')));
                index += 4;

                continue;
            }

            result.Append(field[index]);
            index++;
        }

        return result.ToString();

        static bool IsOctal(char character) => character is >= '0' and <= '7';
    }
}

public enum ServeRootRefusalReason
{
    Brace,
    Relative,
    Overlap,
    CouldNotVerify,
    NetworkPath,
    ProcessFolder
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

// A protected folder whose links couldn't all be resolved, and the path sites are compared against
// in its place. OutOfReach: the failure was this account being refused on the way to it.
internal sealed record UnresolvedFolder(ProtectedFolder Folder, string ComparedPath, string Reason, bool OutOfReach);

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
