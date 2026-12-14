using System.Text.Json;

namespace ClipBar.Core.Settings;

public enum RetentionSeedState
{
    Unresolved,
    LegacyFinite,
    Suspended,
}

public enum RetentionSeedReason
{
    None,
    UnverifiableProvenance,
    ExistingExcess,
}

/// <summary>
/// A pure bootstrap decision, not an effective policy or permission to delete history.
/// Persistence, confirmation and runtime authority remain separate concerns.
/// </summary>
public sealed record RetentionSeed(RetentionSeedState State, long? FiniteLimit, RetentionSeedReason Reason)
{
    public static RetentionSeed FromLegacySettings(SettingsLoadSnapshot provenance, long eligibleCount)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        ArgumentOutOfRangeException.ThrowIfNegative(eligibleCount);

        // Only an explicit, unambiguous legacy-v3 choice in its original supported range can
        // seed a finite value. AppSettings defaults/normalization and new unlimited fields are
        // not evidence of user consent. This is not the validator for a newly confirmed policy.
        if (provenance.FileState != SettingsFileState.Loaded
            || provenance.Warning?.Kind is SettingsLoadWarningKind.Corrupt or SettingsLoadWarningKind.Unreadable
            || provenance.VersionFieldCount != 1
            || provenance.RawVersion is not { ValueKind: JsonValueKind.Number } version
            || !version.TryGetInt32(out var versionValue) || versionValue != 3
            || provenance.MaxItemsFieldCount != 1
            || provenance.RawMaxItems is not { ValueKind: JsonValueKind.Number } rawLimit
            || !rawLimit.TryGetInt64(out var limit) || limit is < 10 or > 5000
            || provenance.UnlimitedHistoryFieldCount != 0 || provenance.RawUnlimitedHistory.HasValue)
        {
            return new(RetentionSeedState.Suspended, null, RetentionSeedReason.UnverifiableProvenance);
        }

        return eligibleCount > limit
            ? new(RetentionSeedState.Suspended, limit, RetentionSeedReason.ExistingExcess)
            : new(RetentionSeedState.LegacyFinite, limit, RetentionSeedReason.None);
    }
}
