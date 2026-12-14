using System.Diagnostics;
using System.IO;

namespace ClipBar.App.Services;

/// <summary>
/// Explicit opt-in contract for the existing local data directory's image-resource protocol.
/// The intended lock order is data-directory resource gate, then database write transaction.
/// Callers must never wait for this gate while already holding a database write transaction.
/// </summary>
/// <remarks>
/// One fixed .clipbar-resource-v1.lock is held with OpenOrCreate, ReadWrite, FileShare.None
/// across the entire async callback. Ownership belongs to the handle, not the calling thread.
/// The lock file must never be deleted, rotated, replaced or used with DeleteOnClose.
/// Cross-Windows-session access, ACL compatibility and adversarial directory-rebinding safety
/// are not qualified. A successful acquisition never proves reference/Undo/recovery validity.
/// No existing capture, Undo, database, cleanup, settings or startup path is wired to this API.
/// </remarks>
internal sealed class DataDirectoryResourceGateV1
{
    private const string LockFileName = ".clipbar-resource-v1.lock";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(10);
    private readonly string _lockPath;
    internal string DataDirectory { get; }

    private DataDirectoryResourceGateV1(string directory)
    {
        DataDirectory = directory;
        _lockPath = Path.Combine(directory, LockFileName);
    }

    /// <summary>
    /// Binds an explicit existing local directory, without creating a profile or consulting
    /// AppPaths.DataDirectory. Rejects reparse directories and existing reparse lock files.
    /// Lexical normalization and these checks do not defeat adversarial concurrent renames.
    /// </summary>
    internal static DataDirectoryResourceGateV1 ForDirectory(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (!Path.IsPathFullyQualified(dataDirectory)
            || dataDirectory.StartsWith(@"\\", StringComparison.Ordinal)
            || dataDirectory.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("An explicit local absolute directory is required.", nameof(dataDirectory));
        }

        var directory = AppPaths.NormalizeDataDirectory(dataDirectory);
        ValidateDirectoryTree(directory);
        ValidateLockFile(Path.Combine(directory, LockFileName), allowMissing: true);
        return new DataDirectoryResourceGateV1(directory);
    }

    /// <summary>
    /// Waits for the resource, then awaits the callback to its actual terminal state before
    /// releasing. Cancellation is cooperative, not evidence that a future transaction rolled back.
    /// The finite timeout bounds acquisition only, not the callback or non-interruptible I/O.
    /// </summary>
    internal async Task RunAsync(
        Func<CancellationToken, Task> criticalSection,
        TimeSpan acquireTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(criticalSection);
        if (acquireTimeout < TimeSpan.Zero || acquireTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(acquireTimeout));

        using var resource = await AcquireAsync(acquireTimeout, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // Do not cancel the await itself: cancellation cannot release a still-running callback's handle.
        await criticalSection(cancellationToken).ConfigureAwait(false);
    }

    private async Task<FileStream> AcquireAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        IOException? contention = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contention is not null && Stopwatch.GetElapsedTime(started) >= timeout)
                throw new TimeoutException("The data-directory resource gate acquisition timed out.", contention);

            // Validate from root to leaf before probing anything through an unchecked ancestor.
            // These checks also run for an already-bound gate on every new acquisition attempt.
            ValidateDirectoryTree(DataDirectory);
            ValidateLockFile(_lockPath, allowMissing: true);
            FileStream resource;
            try
            {
                resource = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                // Only Windows sharing/lock violations mean contention. Permissions, missing
                // directories and all other storage failures propagate instead of being retried.
                contention = error;
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = timeout - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("The data-directory resource gate acquisition timed out.", error);
                await Task.Delay(remaining < RetryDelay ? remaining : RetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateDirectoryTree(DataDirectory);
                ValidateLockFile(_lockPath, allowMissing: false);
                // Zero means one immediate probe. Positive budgets include validation and retries;
                // non-interruptible filesystem calls are not promised a hard wall-clock deadline.
                if (timeout > TimeSpan.Zero && Stopwatch.GetElapsedTime(started) >= timeout)
                    throw new TimeoutException("The data-directory resource gate acquisition timed out.", contention);
                return resource;
            }
            catch
            {
                resource.Dispose();
                throw;
            }
        }
    }

    private static void ValidateDirectoryTree(string directory)
    {
        var ancestors = new Stack<string>();
        for (string? current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            ancestors.Push(current);
        while (ancestors.TryPop(out var ancestor))
        {
            var attributes = File.GetAttributes(ancestor);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Resource-gate directories and their ancestors must be existing non-reparse directories.");
        }
    }

    private static void ValidateLockFile(string path, bool allowMissing)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The resource lock must be a regular non-reparse file.");
        }
        catch (FileNotFoundException) when (allowMissing)
        {
            // Only the fixed lock file may be created, never its containing data directory.
        }
    }
}
