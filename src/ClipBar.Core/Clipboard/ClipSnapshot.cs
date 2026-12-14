using ClipBar.Core.Models;

namespace ClipBar.Core.Clipboard;

internal static class ClipSnapshot
{
    internal static ClipItem Copy(ClipItem item) => new()
    {
        Id = item.Id,
        Kind = item.Kind,
        Text = item.Text,
        Html = item.Html,
        Truncation = item.Truncation,
        ImagePath = item.ImagePath,
        FilePaths = [.. item.FilePaths],
        SourceApp = item.SourceApp,
        Hash = item.Hash,
        IsPinned = item.IsPinned,
        CollectionId = item.CollectionId,
        CreatedAt = item.CreatedAt,
        UpdatedAt = item.UpdatedAt,
        SizeBytes = item.SizeBytes,
        ImageWidth = item.ImageWidth,
        ImageHeight = item.ImageHeight,
    };

    internal static bool IsIdConflict(ClipItem resident, ClipItem snapshot)
        => resident.Kind != snapshot.Kind || (resident.Kind switch
        {
            // A structured row may have upgraded a legacy hash without changing its content.
            ClipKind.Text or ClipKind.Files => !ClipHash.HasSameContent(resident, snapshot),
            // Image identity is its byte hash, not a relocated or renamed managed file path.
            ClipKind.Image => !string.Equals(resident.Hash, snapshot.Hash, StringComparison.Ordinal),
            _ => !string.Equals(resident.Hash, snapshot.Hash, StringComparison.Ordinal),
        });
}
