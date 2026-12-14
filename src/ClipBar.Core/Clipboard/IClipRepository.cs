using ClipBar.Core.Models;

namespace ClipBar.Core.Clipboard;

public interface IClipRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<ClipItem> AddOrTouchAsync(ClipItem item, CancellationToken cancellationToken = default);

    /// <summary>
    /// <paramref name="limit"/> budgets ordinary rows only. All matching pinned or collected
    /// rows are included in addition, ordered by pin, recency and stable ID.
    /// </summary>
    Task<IReadOnlyList<ClipItem>> QueryAsync(
        ClipFilter filter,
        string? search,
        int limit = 200,
        CancellationToken cancellationToken = default);

    /// <summary>Null means all history; a collection intersects the existing type/search filters.</summary>
    async Task<IReadOnlyList<ClipItem>> QueryAsync(
        ClipFilter filter,
        string? search,
        string? collectionId,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (collectionId is null)
            return await QueryAsync(filter, search, limit, cancellationToken).ConfigureAwait(false);

        var all = await QueryAsync(filter, search, int.MaxValue, cancellationToken).ConfigureAwait(false);
        var matches = all.Where(item => item.CollectionId == collectionId);
        return matches.Where(item => item.IsProtected)
            .Concat(matches.Where(item => !item.IsProtected)
                .OrderByDescending(item => item.UpdatedAt).ThenBy(item => item.Id, StringComparer.Ordinal)
                .Take(Math.Max(0, limit)))
            .OrderByDescending(item => item.IsPinned).ThenByDescending(item => item.UpdatedAt)
            .ThenBy(item => item.Id, StringComparer.Ordinal).ToList();
    }

    Task<ClipItem?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task SetPinnedAsync(string id, bool pinned, CancellationToken cancellationToken = default);

    Task<string?> DeleteAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compatibility fallback for in-memory repositories. Durable implementations must override
    /// with an atomic delete/RETURNING; SqliteClipRepository does so.
    /// </summary>
    async Task<ClipItem?> DeleteSnapshotAsync(string id, CancellationToken cancellationToken = default)
    {
        var item = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (item is null) return null;
        var snapshot = ClipSnapshot.Copy(item);
        await DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    /// <summary>
    /// Compatibility fallback for old in-memory implementations, not an atomic persistence
    /// primitive. Durable implementations must override and preserve the snapshot's exact times/hash.
    /// </summary>
    async Task<ClipRestoreResult> RestoreAsync(ClipItem snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var byId = await GetAsync(snapshot.Id, cancellationToken).ConfigureAwait(false);
        if (byId is not null)
            return new(ClipSnapshot.IsIdConflict(byId, snapshot) ? ClipRestoreStatus.IdConflict : ClipRestoreStatus.AlreadyExists,
                ClipSnapshot.Copy(byId));
        var all = await QueryAsync(ClipFilter.All, null, int.MaxValue, cancellationToken).ConfigureAwait(false);
        var byHash = all.FirstOrDefault(item => item.Hash == snapshot.Hash);
        if (byHash is not null) return new(ClipRestoreStatus.AlreadyExists, ClipSnapshot.Copy(byHash));
        var copy = ClipSnapshot.Copy(snapshot);
        if (copy.CollectionId is not null)
        {
            var collections = await GetCollectionsAsync(cancellationToken).ConfigureAwait(false);
            if (!collections.Any(collection => collection.Id == copy.CollectionId)) copy.CollectionId = null;
        }
        var restored = await AddOrTouchAsync(copy, cancellationToken).ConfigureAwait(false);
        return new(ClipRestoreStatus.Restored, ClipSnapshot.Copy(restored));
    }

    /// <summary>False clears only ordinary rows; true explicitly clears every row but keeps collections.</summary>
    Task<IReadOnlyList<string>> ClearAsync(bool includePinned = false, CancellationToken cancellationToken = default);

    Task<int> CountAsync(CancellationToken cancellationToken = default);

    /// <summary>Retains the given ordinary-row budget; both pin and collection protect independently.</summary>
    Task<IReadOnlyList<string>> TrimAsync(int maxNonPinned, CancellationToken cancellationToken = default);

    /// <summary>Every safe image path still referenced by a row, for the startup orphan sweep.</summary>
    Task<IReadOnlyList<string>> GetImagePathsAsync(CancellationToken cancellationToken = default);

    async Task<bool> IsImageReferencedAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !Path.IsPathRooted(imagePath)) return false;
        string normalized;
        try { normalized = Path.GetFullPath(imagePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        var paths = await GetImagePathsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) continue;
            try
            {
                if (string.Equals(Path.GetFullPath(path), normalized, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return false;
    }

    Task<IReadOnlyList<ClipCollection>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<ClipCollection>>([]);
    }

    Task<ClipCollection> CreateCollectionAsync(string name, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support collections.");

    Task<ClipCollection?> RenameCollectionAsync(string id, string name, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support collections.");

    Task<bool> DeleteCollectionAsync(string id, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support collections.");

    Task<bool> SetCollectionAsync(string clipId, string? collectionId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support collections.");
}
