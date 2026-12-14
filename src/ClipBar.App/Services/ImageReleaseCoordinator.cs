using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using ClipBar.Core.Clipboard;

namespace ClipBar.App.Services;

/// <summary>
/// Serializes post-database image cleanup with capture and undo. Every destructive operation
/// checks the entire repository and every live undo lease, not the visible/limited history.
/// Public entry points take the capture gate; callers already holding it use the internal API.
/// </summary>
public sealed class ImageReleaseCoordinator
{
    private static readonly ConditionalWeakTable<IClipRepository, ImageReleaseCoordinator> Instances = new();
    // The gate is process-wide, as are leases: separate repository wrappers must not hide an undo.
    private static readonly HashSet<ImageUndoLease> Leases = [];
    private readonly IClipRepository _repository;
    private readonly IImageTrashOperations _trash;

    public ImageReleaseCoordinator(IClipRepository repository, IImageTrashOperations? trash = null)
    {
        _repository = repository;
        _trash = trash ?? ImageTrashOperations.Instance;
    }

    public static ImageReleaseCoordinator For(IClipRepository repository)
        => Instances.GetValue(repository, static value => new ImageReleaseCoordinator(value));

    /// <summary>Call only after the repository removal committed. Referenced or leased paths stay put.</summary>
    public async Task ReleaseUnreferencedAsync(IEnumerable<string?> paths, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(paths);
        if (_repository is IBatchImageReferenceRepository batchRepository)
        {
            await ReleaseBatchesAsync(paths, batchRepository, cancellationToken).ConfigureAwait(false);
            return;
        }
        using var iterator = paths.GetEnumerator();
        var seen = new HashSet<string?>(StringComparer.OrdinalIgnoreCase);
        var budget = TimeSpan.FromMilliseconds(20);
        string? pending = null;
        var hasPending = false;
        while (true)
        {
            await ImageReferenceMutationGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var started = Stopwatch.GetTimestamp();
                // Count raw inputs, not only distinct paths: duplicates must also yield the gate.
                for (var inspected = 0; inspected < 64; inspected++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!hasPending)
                    {
                        if (!iterator.MoveNext()) return;
                        pending = iterator.Current;
                        hasPending = true;
                        // Enumeration consumes the same budget. Keep a fetched item for the next
                        // batch if its non-interruptible MoveNext/Current already used that budget.
                        if (Stopwatch.GetElapsedTime(started) >= budget) break;
                    }
                    var path = pending;
                    pending = null;
                    hasPending = false;
                    if (seen.Add(path))
                    {
                        // Each new path is checked under the current gate; no reference/lease
                        // clearance survives a batch handoff.
                        await ReleasePathUnderGateAsync(path, null, cancellationToken).ConfigureAwait(false);
                    }
                    // This is a cooperative budget, not a hard bound on one enumeration or I/O.
                    if (Stopwatch.GetElapsedTime(started) >= budget) break;
                }
            }
            finally { ImageReferenceMutationGate.Semaphore.Release(); }
        }
    }

    private async Task ReleaseBatchesAsync(IEnumerable<string?> paths,
        IBatchImageReferenceRepository repository, CancellationToken cancellationToken)
    {
        using var iterator = paths.GetEnumerator();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deferred = new Queue<string>();
        var budget = TimeSpan.FromMilliseconds(20);
        string? pending = null;
        var hasPending = false;
        var finished = false;
        while (!finished || deferred.Count != 0 || hasPending)
        {
            await ImageReferenceMutationGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var started = Stopwatch.GetTimestamp();
                var batch = new List<string>(IBatchImageReferenceRepository.MaxCandidates);
                // Deferred candidates have already been deduplicated, but never retain clearance.
                while (deferred.TryDequeue(out var path)) batch.Add(path);
                for (var inspected = batch.Count; !finished && inspected < IBatchImageReferenceRepository.MaxCandidates; inspected++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!hasPending)
                    {
                        if (!iterator.MoveNext()) { finished = true; break; }
                        pending = iterator.Current;
                        hasPending = true;
                        // A slow enumerator must yield before its fetched candidate is checked.
                        if (Stopwatch.GetElapsedTime(started) >= budget) break;
                    }
                    var candidate = pending;
                    pending = null;
                    hasPending = false;
                    if (NormalizeManagedPath(candidate, allowTrash: true) is { } normalized && seen.Add(normalized))
                        batch.Add(normalized);
                    if (Stopwatch.GetElapsedTime(started) >= budget) break;
                }
                if (batch.Count == 0) continue;
                var referenced = await repository.GetReferencedImagePathsAsync(batch, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                for (var index = 0; index < batch.Count; index++)
                {
                    if (!referenced.Contains(batch[index])) DeleteUnprotectedPathUnderGate(batch[index], null, cancellationToken);
                    // Make progress even if the single query exceeds the cooperative budget.
                    // Remaining candidates must be queried again after the gate handoff.
                    if (Stopwatch.GetElapsedTime(started) >= budget)
                    {
                        for (var rest = index + 1; rest < batch.Count; rest++) deferred.Enqueue(batch[rest]);
                        break;
                    }
                }
            }
            finally { ImageReferenceMutationGate.Semaphore.Release(); }
        }
    }

    public async Task<IReadOnlyList<string>> GetProtectedImagePathsAsync(CancellationToken cancellationToken = default)
    {
        await ImageReferenceMutationGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await GetProtectedImagePathsUnderGateAsync(cancellationToken).ConfigureAwait(false); }
        finally { ImageReferenceMutationGate.Semaphore.Release(); }
    }

    /// <summary>Startup/maintenance sweep that also protects pending undos.</summary>
    public async Task<int> SweepOrphansAsync(string imagesDirectory, CancellationToken cancellationToken = default)
    {
        await ImageReferenceMutationGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsSafeLocalDirectory(imagesDirectory)) return 0;
            var protectedPaths = await GetProtectedImagePathsUnderGateAsync(cancellationToken).ConfigureAwait(false);
            return ImageStore.SweepOrphans(imagesDirectory, protectedPaths);
        }
        finally { ImageReferenceMutationGate.Semaphore.Release(); }
    }

    public async Task<int> SweepTrashAsync(
        string imagesDirectory, TimeSpan maxAge, CancellationToken cancellationToken = default)
    {
        await ImageReferenceMutationGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Validate the images directory and every ancestor before even probing its child.
            // A normal-looking trash directory below a junction still points outside the profile.
            if (!IsSafeLocalDirectory(imagesDirectory)) return 0;
            var directory = Path.Combine(imagesDirectory, "trash");
            if (!IsSafeLocalDirectory(directory)) return 0;

            var cutoff = DateTime.UtcNow - maxAge;
            var removed = 0;
            var batchRepository = _repository as IBatchImageReferenceRepository;
            var batch = new List<string>(IBatchImageReferenceRepository.MaxCandidates);
            foreach (var candidate in Directory.EnumerateFiles(directory, "*.png"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.GetLastWriteTimeUtc(candidate) >= cutoff) continue;
                if (batchRepository is null)
                {
                    if (await ReleasePathUnderGateAsync(candidate, null, cancellationToken).ConfigureAwait(false)) removed++;
                    continue;
                }
                if (NormalizeManagedPath(candidate, allowTrash: true) is not { } path) continue;
                batch.Add(path);
                if (batch.Count < IBatchImageReferenceRepository.MaxCandidates) continue;
                removed += await ReleaseBatchUnderGateAsync(batchRepository, batch, cancellationToken).ConfigureAwait(false);
                batch.Clear();
            }
            if (batchRepository is not null && batch.Count != 0)
                removed += await ReleaseBatchUnderGateAsync(batchRepository, batch, cancellationToken).ConfigureAwait(false);
            return removed;
        }
        finally { ImageReferenceMutationGate.Semaphore.Release(); }
    }

    internal async Task ReleaseUnreferencedUnderGateAsync(
        IEnumerable<string?> paths, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_repository is IBatchImageReferenceRepository batchRepository)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var batch = new List<string>(IBatchImageReferenceRepository.MaxCandidates);
            foreach (var candidate in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (NormalizeManagedPath(candidate, allowTrash: true) is not { } path || !seen.Add(path)) continue;
                batch.Add(path);
                if (batch.Count < IBatchImageReferenceRepository.MaxCandidates) continue;
                await ReleaseBatchUnderGateAsync(batchRepository, batch, cancellationToken).ConfigureAwait(false);
                batch.Clear();
            }
            if (batch.Count != 0)
                await ReleaseBatchUnderGateAsync(batchRepository, batch, cancellationToken).ConfigureAwait(false);
            return;
        }
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            await ReleasePathUnderGateAsync(path, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ReleaseBatchUnderGateAsync(IBatchImageReferenceRepository repository,
        IReadOnlyList<string> batch, CancellationToken cancellationToken)
    {
        var referenced = await repository.GetReferencedImagePathsAsync(batch, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var removed = 0;
        foreach (var path in batch)
            if (!referenced.Contains(path) && DeleteUnprotectedPathUnderGate(path, null, cancellationToken)) removed++;
        return removed;
    }

    internal ImageUndoLease? AcquireUndoLeaseUnderGate(string? imagePath)
    {
        var path = NormalizeManagedPath(imagePath, allowTrash: false);
        if (path is null) return null;
        var lease = new ImageUndoLease(path);
        Leases.Add(lease);
        return lease;
    }

    internal async Task MoveToTrashUnderGateAsync(ImageUndoLease lease, CancellationToken cancellationToken = default)
    {
        if (!Leases.Contains(lease)
            || NormalizeManagedPath(lease.OriginalPath, allowTrash: false) is null
            || lease.TrashPath is not null
            || await IsProtectedUnderGateAsync(lease.OriginalPath, lease, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // ImageStore retains its path/reparse protections. No other path is moved by this helper.
        lease.TrashPath = _trash.MoveToTrash(lease.OriginalPath);
    }

    /// <returns>True only when this attempt moved the trash file back (used for compensation).</returns>
    internal bool RestoreImageUnderGate(ImageUndoLease lease)
    {
        if (NormalizeManagedPath(lease.OriginalPath, allowTrash: false) is null)
            throw new IOException("Image storage directories cannot be reparse points.");
        // Recapture can have recreated the same content-addressed path. Never overwrite it.
        if (File.Exists(lease.OriginalPath)) return false;
        if (lease.TrashPath is not { } trashPath
            || NormalizeManagedPath(trashPath, allowTrash: true) is null
            || !_trash.RestoreFromTrash(trashPath, Path.GetDirectoryName(lease.OriginalPath)!))
        {
            throw new IOException("The deleted image could not be restored from trash.");
        }

        lease.TrashPath = null;
        if (!File.Exists(lease.OriginalPath))
        {
            throw new IOException("The image file is unavailable; the history row was not restored.");
        }
        return true;
    }

    internal async Task ReleaseUndoLeaseUnderGateAsync(ImageUndoLease? lease, CancellationToken cancellationToken = default)
    {
        if (lease is null || !Leases.Remove(lease)) return;
        // A shared original may have been kept in place, then lost its final row during the undo
        // window. Recheck it on expiry too, rather than leak it or delete it during a live lease.
        if (lease.TrashPath is { } trashPath)
        {
            await ReleasePathUnderGateAsync(trashPath, null, cancellationToken).ConfigureAwait(false);
        }
        await ReleasePathUnderGateAsync(lease.OriginalPath, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>> GetProtectedImagePathsUnderGateAsync(CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in await _repository.GetImagePathsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (NormalizeManagedPath(path, allowTrash: true) is { } normalized) paths.Add(normalized);
        }
        foreach (var lease in Leases)
        {
            paths.Add(lease.OriginalPath);
            if (lease.TrashPath is { } trashPath) paths.Add(trashPath);
        }
        return paths.ToArray();
    }

    private async Task<bool> IsProtectedUnderGateAsync(
        string path, ImageUndoLease? except, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (HasUndoLeaseUnderGate(path, except)) return true;
        return await _repository.IsImageReferencedAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ReleasePathUnderGateAsync(
        string? candidate, ImageUndoLease? except, CancellationToken cancellationToken)
    {
        var path = NormalizeManagedPath(candidate, allowTrash: true);
        if (path is null || await IsProtectedUnderGateAsync(path, except, cancellationToken).ConfigureAwait(false)) return false;
        return DeleteUnprotectedPathUnderGate(path, except, cancellationToken);
    }

    private static bool HasUndoLeaseUnderGate(string path, ImageUndoLease? except)
        => Leases.Any(lease => !ReferenceEquals(lease, except)
            && (string.Equals(lease.OriginalPath, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(lease.TrashPath, path, StringComparison.OrdinalIgnoreCase)));

    private bool DeleteUnprotectedPathUnderGate(string candidate, ImageUndoLease? except, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Revalidate directories and leases after the asynchronous reference query, before I/O.
        var path = NormalizeManagedPath(candidate, allowTrash: true);
        if (path is null || HasUndoLeaseUnderGate(path, except)) return false;
        var existed = File.Exists(path);
        if (string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "trash", StringComparison.OrdinalIgnoreCase))
        {
            _trash.DeleteTrashEntry(path);
        }
        else
        {
            ImageStore.TryDelete(path);
        }
        return existed && !File.Exists(path);
    }

    private static bool IsSafeLocalDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)
            || directory.StartsWith(@"\\", StringComparison.Ordinal) || directory.StartsWith("//", StringComparison.Ordinal)) return false;
        try
        {
            var full = Path.GetFullPath(directory);
            var ancestors = new Stack<string>();
            for (string? current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                ancestors.Push(current);
            }
            // Root-to-leaf order matters: do not stat a child through an unchecked ancestor.
            while (ancestors.TryPop(out var ancestor))
            {
                var attributes = File.GetAttributes(ancestor);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? NormalizeManagedPath(string? path, bool allowTrash)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            var name = Path.GetFileNameWithoutExtension(full);
            if (!string.Equals(Path.GetExtension(full), ".png", StringComparison.OrdinalIgnoreCase)
                || name.Length is not (32 or 64) || !name.All(Uri.IsHexDigit)) return null;
            var parent = Path.GetDirectoryName(full);
            if (allowTrash && string.Equals(Path.GetFileName(parent), "trash", StringComparison.OrdinalIgnoreCase))
            {
                parent = Path.GetDirectoryName(parent);
            }
            return string.Equals(Path.GetFileName(parent), "images", StringComparison.OrdinalIgnoreCase)
                && IsSafeLocalDirectory(Path.GetDirectoryName(full)!) ? full : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

internal sealed class ImageUndoLease(string originalPath)
{
    public string OriginalPath { get; } = originalPath;
    public string? TrashPath { get; set; }
}
