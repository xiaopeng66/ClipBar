namespace ClipBar.Core.Clipboard;

/// <summary>Optional bounded reference lookup; paths are compared after repository normalization.</summary>
public interface IBatchImageReferenceRepository : IClipRepository
{
    const int MaxCandidates = 64;

    /// <summary>
    /// Returns only referenced candidates, normalized and compared with OrdinalIgnoreCase.
    /// Rejects more than MaxCandidates raw inputs. Failure/cancellation is not an empty result.
    /// Callers must hold their image mutation gate until they finish using the result, and must
    /// query again after handing off that gate. This is not permission to bypass undo leases.
    /// </summary>
    Task<IReadOnlySet<string>> GetReferencedImagePathsAsync(
        IReadOnlyList<string> imagePaths, CancellationToken cancellationToken = default);
}
