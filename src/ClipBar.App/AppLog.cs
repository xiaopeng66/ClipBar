using System.IO;
namespace ClipBar.App;

public static class AppLog
{
    /// <summary>Rotate once the log passes this size; the old file becomes app.log.1.</summary>
    private const long MaxBytes = 1L * 1024 * 1024;

    private static readonly object Gate = new();
    private static bool _directoryReady;

    public static void Write(string message)
    {
        try
        {
            if (!_directoryReady)
            {
                if (AppPaths.IsDefaultLocation)
                {
                    WriteFallback(message);
                    return;
                }
                AppPaths.EnsureCreated();
                _directoryReady = true;
            }

            lock (Gate)
            {
                RotateIfNeeded();
                File.AppendAllText(
                    AppPaths.LogPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down — but a data directory that cannot be written
            // (bad --data-dir, read-only volume) must not swallow the diagnostics either (F-05).
            WriteFallback(message);
        }
    }

    internal static void MarkDataDirectoryReady() => _directoryReady = true;

    internal static void WriteFallback(string message)
    {
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "ClipBar");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "app.log");
            lock (Gate)
            {
                RotateFallbackIfNeeded(path);
                File.AppendAllText(
                    path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// The fallback must not become an unbounded sink when the main log stays unwritable: it gets
    /// the same 1 MiB / one-predecessor rotation as the main path (F-086).
    /// </summary>
    private static void RotateFallbackIfNeeded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxBytes)
            {
                return;
            }

            var previous = path + ".1";
            if (File.Exists(previous))
            {
                File.Delete(previous);
            }

            File.Move(path, previous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Error(string context, Exception exception)
        => Write($"ERROR {context}: {DescribeError(exception)}");

    internal static string DescribeError(Exception exception)
    {
        var native = exception is System.ComponentModel.Win32Exception win32
            ? $", win32={win32.NativeErrorCode}" : string.Empty;
        return $"type={exception.GetType().Name}, hresult=0x{exception.HResult:X8}{native}";
    }

    /// <summary>Keeps one previous file so a long-running install cannot fill the disk.</summary>
    private static void RotateIfNeeded()
    {
        try
        {
            var info = new FileInfo(AppPaths.LogPath);
            if (!info.Exists || info.Length < MaxBytes)
            {
                return;
            }

            var previous = AppPaths.LogPath + ".1";
            if (File.Exists(previous))
            {
                File.Delete(previous);
            }

            File.Move(AppPaths.LogPath, previous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
