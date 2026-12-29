using ClipBar.Core.Models;

namespace ClipBar.Core.Clipboard;

internal static class ClipSnapshot
{
    internal static bool IsIdConflict(ClipItem resident, ClipItem snapshot)
        => resident.Kind != snapshot.Kind || (resident.Kind switch
        {
            // A structured row may have upgraded a legacy hash without changing its content.
            ClipKind.Text or ClipKind.Files => !ClipHash.HasSameContent(resident, snapshot),
            // Image identity is its byte hash, not a relocated or renamed managed file path.
            _ => !string.Equals(resident.Hash, snapshot.Hash, StringComparison.Ordinal),
        });
}
