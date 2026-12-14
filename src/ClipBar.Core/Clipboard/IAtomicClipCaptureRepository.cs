using ClipBar.Core.Models;

namespace ClipBar.Core.Clipboard;

/// <summary>
/// Returned only after capture and applicable ordinary-row eviction commit together. Image paths
/// are removal candidates, not permission to delete files that still have references or undo leases.
/// </summary>
public sealed record ClipCaptureResult(ClipItem Item, IReadOnlyList<string> RemovedImagePaths);

/// <summary>An optional atomic capability; legacy AddOrTouch and Restore never implicitly trim.</summary>
public interface IAtomicClipCaptureRepository : IClipRepository
{
    /// <summary>
    /// Applies the finite Int64 budget to ordinary rows, where zero removes every ordinary row.
    /// Does not publish cleanup candidates before commit. An exception, especially during COMMIT,
    /// is not evidence that replaying the capture or falling back to separate writes is safe.
    /// </summary>
    Task<ClipCaptureResult> AddOrTouchAndTrimAsync(
        ClipItem item, long maxNonPinned, CancellationToken cancellationToken = default);
}
