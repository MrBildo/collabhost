using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

using Microsoft.Win32.SafeHandles;

namespace Collabhost.Api.StaticSite;

// Turns a full path into the path the filesystem really opens: every link, junction and
// substituted drive on the way resolved, and the on-disk spelling of each folder. The static-site
// folder guard compares two paths only after both have been through here, because the proxy
// follows links when it serves a folder, and two spellings of one folder must compare equal.
//
// The deepest part of the path that exists is resolved by the operating system (Windows:
// GetFinalPathNameByHandleW on a handle opened with backup semantics; Linux and macOS: realpath).
// .NET's ResolveLinkTarget resolves only the last component, so it can't do this alone. The part
// that doesn't exist yet is appended as written: if it later appears as a link, the next check
// resolves it.
//
// Throws when an existing component can't be opened or resolved (permission denied, an I/O
// error); the caller decides what that means for its path.
internal static partial class PathCanonicalizer
{
    public static string Canonicalize(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        var existing = Path.GetFullPath(fullPath);
        var missing = new Stack<string>();

        while (!Exists(existing))
        {
            var parent = Path.GetDirectoryName(existing);

            if (parent is null)
            {
                // Not even the root exists (a drive that isn't there). Nothing to resolve.
                return Path.GetFullPath(fullPath);
            }

            missing.Push(Path.GetFileName(existing));
            existing = parent;
        }

        var resolved = ResolveExisting(existing);

        foreach (var segment in missing)
        {
            resolved = Path.Combine(resolved, segment);
        }

        return resolved;
    }

    // The deepest ancestor of fullPath that canonicalizes, with the rest appended as written,
    // for a folder whose own resolution threw. Returns the plain full path when no ancestor
    // resolves either.
    public static string CanonicalizeThroughAncestor(string fullPath)
    {
        var current = Path.GetFullPath(fullPath);
        var tail = new Stack<string>();

        while (Path.GetDirectoryName(current) is { } parent)
        {
            tail.Push(Path.GetFileName(current));
            current = parent;

            try
            {
                var resolved = Canonicalize(current);

                foreach (var segment in tail)
                {
                    resolved = Path.Combine(resolved, segment);
                }

                return resolved;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Try the next ancestor up.
            }
        }

        return Path.GetFullPath(fullPath);
    }

    // Exists, telling "not there" from "can't look". File.Exists and Directory.Exists both
    // answer false when an ancestor denies access, which would quietly turn an unreadable
    // folder into a missing one and skip resolving it; GetAttributes throws instead.
    private static bool Exists(string path)
    {
        try
        {
            File.GetAttributes(path);

            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string ResolveExisting(string path) =>
        OperatingSystem.IsWindows()
            ? ResolveOnWindows(path)
            : ResolveOnUnix(path);

    [SupportedOSPlatform("windows")]
    private static string ResolveOnWindows(string path)
    {
        using var handle = CreateFile
        (
            path,
            0,
            _fileShareAll,
            IntPtr.Zero,
            _openExisting,
            _fileFlagBackupSemantics,
            IntPtr.Zero
        );

        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Couldn't open '{path}'.");
        }

        var buffer = new char[512];

        while (true)
        {
            var length = GetFinalPathName(handle, buffer);

            if (length == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Couldn't resolve '{path}'.");
            }

            if (length < buffer.Length)
            {
                return StripDevicePrefix(new string(buffer, 0, (int)length));
            }

            // Too small: the answer is the length needed, terminator included.
            buffer = new char[length];
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe uint GetFinalPathName(SafeFileHandle handle, char[] buffer)
    {
        fixed (char* pointer = buffer)
        {
            return GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, _fileNameNormalized);
        }
    }

    // GetFinalPathNameByHandleW answers in the device namespace: \\?\C:\x or \\?\UNC\server\share.
    private static string StripDevicePrefix(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string devicePrefix = @"\\?\";

        return path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase)
            ? @"\\" + path[uncPrefix.Length..]
            : path.StartsWith(devicePrefix, StringComparison.Ordinal)
                ? path[devicePrefix.Length..]
                : path;
    }

    [UnsupportedOSPlatform("windows")]
    private static string ResolveOnUnix(string path)
    {
        var resolved = RealPath(path, IntPtr.Zero);

        if (resolved == IntPtr.Zero)
        {
            throw new IOException($"Couldn't resolve '{path}' (errno {Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture)}).");
        }

        try
        {
            return Marshal.PtrToStringUTF8(resolved)
                ?? throw new IOException($"Couldn't resolve '{path}'.");
        }
        finally
        {
            Free(resolved);
        }
    }

    private const uint _fileShareAll = 0x00000001 | 0x00000002 | 0x00000004;

    private const uint _openExisting = 3;

    private const uint _fileFlagBackupSemantics = 0x02000000;

    // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS (both values are zero-based flags; NORMALIZED is 0).
    private const uint _fileNameNormalized = 0;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile
    (
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile
    );

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle
    (
        SafeFileHandle file,
        char* filePath,
        uint filePathLength,
        uint flags
    );

    [LibraryImport("libc", EntryPoint = "realpath", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr RealPath(string path, IntPtr resolvedPath);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(IntPtr pointer);
}

// Folding for comparison: Unicode NFC, then case-insensitive on every OS. On Linux and macOS this
// can only cause a false refusal between two folders that differ only in case, never a false pass.
internal static class PathComparison
{
    public static string[] Segments(string canonicalPath) =>
        canonicalPath
            .Normalize(NormalizationForm.FormC)
            .Split(_separators, StringSplitOptions.RemoveEmptyEntries);

    // Equal, ancestor or descendant, compared by whole segments, never by string prefix:
    // /var/lib/collabhost-stage is not inside /var/lib/collabhost.
    public static PathRelation Relate(string[] candidate, string[] protectedFolder)
    {
        var shared = Math.Min(candidate.Length, protectedFolder.Length);

        for (var index = 0; index < shared; index++)
        {
            if (!string.Equals(candidate[index], protectedFolder[index], StringComparison.OrdinalIgnoreCase))
            {
                return PathRelation.Unrelated;
            }
        }

        return candidate.Length == protectedFolder.Length
            ? PathRelation.Is
            : candidate.Length < protectedFolder.Length
                ? PathRelation.Contains
                : PathRelation.SitsInside;
    }

    // The platform's own separators: '/' and '\' on Windows, '/' alone elsewhere, where a
    // backslash is an ordinary character in a folder name.
    private static readonly char[] _separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
}

internal enum PathRelation
{
    Unrelated,
    Is,
    Contains,
    SitsInside
}
