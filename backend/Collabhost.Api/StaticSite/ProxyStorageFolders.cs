namespace Collabhost.Api.StaticSite;

// Where the proxy (Caddy) keeps its keys and its saved configuration, worked out from the folder it
// was (or would be) started in and the environment it was (or would be) given. This is the one
// place Collabhost models another program's rule, so it follows Caddy's own source
// (storage.go, v2.11.9).
//
// The data folder is XDG_DATA_HOME plus caddy when that variable is set. Otherwise it is AppData
// plus Caddy on Windows, the home folder's Library/Application Support/Caddy on macOS, and the
// home folder's .local/share/caddy elsewhere, falling back to caddy in the working folder. It
// holds the local CA's keys and certificates (the default storage), the ACME server's database
// and instance.uuid, whatever the storage setting says.
//
// The configuration folder is XDG_CONFIG_HOME plus caddy when that variable is set. Otherwise it
// is the user configuration folder (AppData on Windows, the home folder's Library/Application
// Support on macOS, the home folder's .config elsewhere) plus Caddy on Windows and macOS or caddy
// elsewhere, falling back to caddy in the working folder. It holds autosave.json.
//
// Every relative result is resolved against the proxy's working folder, as Caddy opens it, and
// never against Collabhost's. Collabhost gives Caddy no APPDATA and no XDG_* variables, so on
// Windows the data folder falls back to ./caddy in the proxy's working folder; that fallback is
// always included, whatever the environment says, which also covers a misjudged rule.
internal static class ProxyStorageFolders
{
    public static IEnumerable<ProtectedFolder> For
    (
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string? storagePath,
        string plan
    )
    {
        var folder = Path.GetFullPath(workingDirectory);

        if (!string.IsNullOrWhiteSpace(storagePath))
        {
            yield return new ProtectedFolder($"the proxy's storage folder ({plan})", Resolve(folder, storagePath));
        }

        yield return new ProtectedFolder($"the proxy's data folder ({plan})", DataFolder(folder, environment));

        yield return new ProtectedFolder($"the proxy's fallback storage folder ({plan})", Path.Combine(folder, "caddy"));

        yield return new ProtectedFolder($"the proxy's configuration folder ({plan})", ConfigurationFolder(folder, environment));
    }

    private static string DataFolder(string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        if (Read(environment, "XDG_DATA_HOME") is { } dataHome)
        {
            return Resolve(workingDirectory, Path.Combine(dataHome, "caddy"));
        }

        if (OperatingSystem.IsWindows())
        {
            return Read(environment, "AppData") is { } appData
                ? Resolve(workingDirectory, Path.Combine(appData, "Caddy"))
                : Path.Combine(workingDirectory, "caddy");
        }

        var home = Read(environment, "HOME");

        return home is null
            ? Path.Combine(workingDirectory, "caddy")
            : OperatingSystem.IsMacOS()
                ? Resolve(workingDirectory, Path.Combine(home, "Library", "Application Support", "Caddy"))
                : Resolve(workingDirectory, Path.Combine(home, ".local", "share", "caddy"));
    }

    private static string ConfigurationFolder(string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        if (Read(environment, "XDG_CONFIG_HOME") is { } configHome)
        {
            return Resolve(workingDirectory, Path.Combine(configHome, "caddy"));
        }

        // Go's os.UserConfigDir: an error (and Caddy's ./caddy fallback) when the variable it
        // reads is empty, or, on Unix, when $XDG_CONFIG_HOME is relative (handled above: Caddy
        // reads that variable itself first).
        if (OperatingSystem.IsWindows())
        {
            return Read(environment, "AppData") is { } appData
                ? Resolve(workingDirectory, Path.Combine(appData, "Caddy"))
                : Path.Combine(workingDirectory, "caddy");
        }

        var home = Read(environment, "HOME");

        return home is null
            ? Path.Combine(workingDirectory, "caddy")
            : OperatingSystem.IsMacOS()
                ? Resolve(workingDirectory, Path.Combine(home, "Library", "Application Support", "Caddy"))
                : Resolve(workingDirectory, Path.Combine(home, ".config", "caddy"));
    }

    // Path.Combine keeps an absolute second part as it is, so this resolves only relative text
    // against the proxy's working folder.
    private static string Resolve(string workingDirectory, string path) =>
        Path.GetFullPath(Path.Combine(workingDirectory, path));

    // Go's os.Getenv: an empty value reads as unset. Variable names are case-insensitive on Windows
    // only, as Go reads them.
    private static string? Read(IReadOnlyDictionary<string, string> environment, string name)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var (key, value) in environment)
        {
            if (string.Equals(key, name, comparison) && !string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return null;
    }
}
