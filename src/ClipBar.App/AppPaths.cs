using System.IO;
using ClipBar.App.Localization;
namespace ClipBar.App;

public static class AppPaths
{
    /// <summary>
    /// The data directory used by the pre-rename build. The layout is identical, so the first
    /// run of ClipBar moves it wholesale — the user keeps their history, settings, images
    /// and log (rename round, docs/RENAME-PLAN.md).
    /// </summary>
    private static string LegacyDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Clipboard11");

    private const string DefaultFolderName = "ClipBar";

    private static string DefaultDataDirectory { get; } = Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        DefaultFolderName));

    /// <summary>
    /// Data location. Defaults to %LOCALAPPDATA%\ClipBar; <see cref="Initialize"/> redirects it
    /// for --data-dir and portable copies (C3). Not readonly so the redirect is possible, but it
    /// must be set before any other member is used — OnStartup does that first.
    /// </summary>
    public static string DataDirectory { get; private set; } = DefaultDataDirectory;
    internal static string? StartupDataDirectory { get; private set; }

    /// <summary>True while the default location is used, i.e. the legacy-directory migration applies.</summary>
    public static bool IsDefaultLocation { get; private set; } = true;

    /// <summary>
    /// Suffix for the single-instance mutex and show-event names: empty for the default location
    /// (external launchers rely on the plain names), a short stable hash for custom directories
    /// so two portable copies can run side by side.
    /// </summary>
    public static string InstanceSuffix { get; private set; } = string.Empty;

    private static Func<string>? _initializationWarning;

    /// <summary>Formatted after settings have selected the startup language.</summary>
    public static string? InitializationWarning
    {
        get => _initializationWarning?.Invoke();
        private set => _initializationWarning = value is null ? null : () => value;
    }

    /// <summary>
    /// Chooses the data directory: an explicit --data-dir wins, then an exe-adjacent
    /// portable.marker (data goes to .\data), then the default location. Call once, first thing.
    /// </summary>
    public static void Initialize(string? dataDirectory, string? executableDirectory = null)
    {
        DataDirectory = SelectDataDirectory(
            dataDirectory, executableDirectory, DefaultDataDirectory, out _initializationWarning, out var requested);
        StartupDataDirectory = requested;
        IsDefaultLocation = IsDefaultDataDirectory(DataDirectory);
        InstanceSuffix = IsDefaultLocation ? string.Empty : InstanceSuffixFor(DataDirectory);
    }

    internal static string SelectDataDirectory(
        string? dataDirectory,
        string? executableDirectory,
        string defaultDirectory,
        out Func<string>? warning,
        out string? requestedDirectory)
    {
        warning = null;
        requestedDirectory = null;
        var target = dataDirectory;
        if (string.IsNullOrWhiteSpace(target)
            && !string.IsNullOrWhiteSpace(executableDirectory)
            && File.Exists(Path.Combine(executableDirectory, "portable.marker")))
        {
            target = Path.Combine(executableDirectory, "data");
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return defaultDirectory;
        }

        string fullPath;
        try
        {
            fullPath = NormalizeDataDirectory(target);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var details = ex.Message;
            warning = () => L.Format("Data.InvalidPath", target, details);
            return defaultDirectory;
        }
        requestedDirectory = fullPath;

        // The default profile is prepared by EnsureCreated, even when explicitly requested.
        // A probe here would create it before migration or fail before startup can report the error.
        if (string.Equals(fullPath, NormalizeDataDirectory(defaultDirectory), StringComparison.OrdinalIgnoreCase))
        {
            return defaultDirectory;
        }

        if (!TryPrepare(fullPath, out var error))
        {
            warning = () => L.Format("Data.Unavailable", fullPath, error);
            return defaultDirectory;
        }

        return fullPath;
    }

    /// <summary>Creates the directory and proves it is writable with a probe file.</summary>
    private static bool TryPrepare(string directory, out string error)
    {
        string? probe = null;
        var probeCreated = false;
        try
        {
            Directory.CreateDirectory(directory);
            probe = Path.Combine(directory, ".write-probe-" + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                probeCreated = true;
                stream.WriteByte(0);
                stream.Flush(flushToDisk: true);
            }

            File.Delete(probe);
            probeCreated = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (probeCreated && probe is not null)
            {
                try
                {
                    File.Delete(probe);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>Stable 8-hex suffix so two copies with different folders never collide.</summary>
    public static string InstanceSuffixFor(string directory)
    {
        var normalized = NormalizeDataDirectory(directory);
        if (string.Equals(normalized, NormalizeDataDirectory(DefaultDataDirectory), StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalized.ToLowerInvariant()));
        return "." + Convert.ToHexString(bytes)[..8];
    }

    private static bool IsDefaultDataDirectory(string directory)
        => string.Equals(
            NormalizeDataDirectory(directory),
            NormalizeDataDirectory(DefaultDataDirectory),
            StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeDataDirectory(string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    public static string DatabasePath => Path.Combine(DataDirectory, "history.db");

    public static string ImagesDirectory => Path.Combine(DataDirectory, "images");

    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static string LogPath => Path.Combine(DataDirectory, "app.log");

    public static void EnsureCreated()
        => EnsureCreated(DataDirectory, LegacyDataDirectory, IsDefaultLocation);

    internal static void EnsureCreated(string dataDirectory, string legacyDataDirectory, bool isDefaultLocation)
    {
        MigrateLegacyDataDirectory(dataDirectory, legacyDataDirectory, isDefaultLocation);
        Directory.CreateDirectory(Path.Combine(dataDirectory, "images"));
    }

    private static void MigrateLegacyDataDirectory(
        string dataDirectory,
        string legacyDataDirectory,
        bool isDefaultLocation)
    {
        // Only the default location inherits the pre-rename folder; a custom/portable directory
        // must start empty rather than silently stealing %LOCALAPPDATA%\Clipboard11.
        if (!isDefaultLocation || ProfileDirectoryExists(dataDirectory) || !ProfileDirectoryExists(legacyDataDirectory))
        {
            return;
        }

        try
        {
            // Same volume: the move is instant and keeps every file (db, settings, images,
            // log, plus any leftovers from an older build).
            Directory.Move(legacyDataDirectory, dataDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ProfileDirectoryExists(dataDirectory))
            {
                return;
            }

            // Copy into a staging sibling and only then claim the final name: a mid-copy
            // failure must not leave a half-written target that a retry would skip forever (F-009).
            var staging = dataDirectory + ".migrating-" + Guid.NewGuid().ToString("N");
            try
            {
                CopyDirectory(legacyDataDirectory, staging);
                Directory.Move(staging, dataDirectory);
            }
            catch (Exception copyError) when ((copyError is IOException or UnauthorizedAccessException)
                                              && ProfileDirectoryExists(dataDirectory))
            {
                // A parallel launch has already published the migrated target.
            }
            finally
            {
                TryDeleteDirectory(staging);
            }
        }
    }

    private static bool ProfileDirectoryExists(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("The profile path is occupied by a file.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked leftover must not turn the migration into a failure; the next launch
            // retries the whole move because the final name never appeared.
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }
}
