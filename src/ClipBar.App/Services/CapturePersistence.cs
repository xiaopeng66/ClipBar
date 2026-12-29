using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using ClipBar.Core.Settings;

namespace ClipBar.App.Services;

/// <summary>Persists an already-built clip. The caller holds ImageReferenceMutationGate.</summary>
internal static class CapturePersistence
{
    internal static async Task PersistUnderGateAsync(IClipRepository repository, ClipItem item, long maxItems,
        Action<ClipItem> onCaptured, Action<Exception> cleanupFailed, bool unlimitedHistory = false,
        RetentionPolicySnapshotV1? retentionPolicy = null)
    {
        var policyActive = retentionPolicy?.IsActive ?? true;
        var effectiveUnlimited = retentionPolicy?.Unlimited ?? unlimitedHistory;
        var effectiveLimit = retentionPolicy?.LastFiniteLimit ?? maxItems;
        ClipCaptureResult? committed = null;
        ClipItem stored;
        if (!policyActive || effectiveUnlimited)
        {
            stored = await repository.AddOrTouchAsync(item).ConfigureAwait(true);
        }
        else if (repository is IAtomicClipCaptureRepository atomic)
        {
            // Never retry or fall back after this call: a thrown COMMIT acknowledgement is not
            // evidence that the transaction rolled back. Production SQLite uses this path.
            committed = await atomic.AddOrTouchAndTrimAsync(item, effectiveLimit).ConfigureAwait(true);
            stored = committed.Item;
        }
        else
        {
            // Compatibility for legacy in-memory implementations and wrappers without this capability.
            stored = await repository.AddOrTouchAsync(item).ConfigureAwait(true);
        }

        if (policyActive && !effectiveUnlimited)
        {
            // Content-addressed images may be shared by duplicate clips; release only removed references.
            try
            {
                var fallbackLimit = (int)Math.Min(int.MaxValue, Math.Max(0L, effectiveLimit));
                var removed = committed is null
                    ? await repository.TrimAsync(fallbackLimit).ConfigureAwait(true) : committed.RemovedImagePaths;
                if (removed.Count != 0)
                    await ImageReleaseCoordinator.For(repository).ReleaseUnreferencedUnderGateAsync(removed).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                // Capture already committed. Unknown references retain images; neither cleanup nor
                // its diagnostics may suppress notification or invite repeating the committed write.
                try { cleanupFailed(exception); }
                catch { }
            }
        }
        onCaptured(stored);
    }
}
