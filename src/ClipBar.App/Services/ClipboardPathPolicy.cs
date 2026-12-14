using System.IO;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>Rejects network-backed file paths before clipboard capture probes the filesystem.</summary>
internal static class ClipboardPathPolicy
{
    private const uint DriveFixed = 3;
    private const uint DriveRemote = 4;

    public static bool IsNetworkPath(string? path, Func<string, uint> getDriveType)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        // Windows accepts either slash as a path separator. Reject every pair of leading
        // separators (including mixed forms like \\/ and /\\) before asking the OS about a
        // root, so a crafted file-drop cannot trigger an SMB probe or credential negotiation.
        if (HasUncPrefix(path))
        {
            return true;
        }

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        if (root.Length == 2 && root[1] == Path.VolumeSeparatorChar)
        {
            root += Path.DirectorySeparatorChar;
        }

        return getDriveType(root) == DriveRemote;
    }

    internal static bool IsKnownLocalPath(string? path)
        => IsKnownLocalPath(path, NativeMethods.GetDriveType, File.GetAttributes);

    internal static bool IsKnownLocalPath(
        string? path,
        Func<string, uint> getDriveType,
        Func<string, FileAttributes> getAttributes)
    {
        if (string.IsNullOrWhiteSpace(path)
            || HasUncPrefix(path)
            || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        try
        {
            // Normalization is only for enumerating components; safety comes from the explicit
            // fixed-drive check and the attribute check on every existing component below.
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root) || getDriveType(root) != DriveFixed)
            {
                return false;
            }

            var chain = new Stack<string>();
            for (var current = fullPath; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                chain.Push(current);
            }

            foreach (var component in chain)
            {
                var attributes = getAttributes(component);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool HasUncPrefix(string path)
        => path.Length >= 2
            && IsSeparator(path[0])
            && IsSeparator(path[1]);

    private static bool IsSeparator(char value)
        => value is '\\' or '/';

    public static bool IsNetworkPath(string? path)
        => IsNetworkPath(path, NativeMethods.GetDriveType);
}
