using System.Text.Json;

namespace ClipBar.Core.Settings;

/// <summary>A strongly typed view of JSON fields only; it is not a policy or authority result.</summary>
public sealed record RetentionJsonMirrorV1(
    string StoreIdentity,
    long PolicyVersion,
    bool Unlimited,
    long LastFiniteLimit);

/// <summary>
/// A typed JSON mirror candidate plus the original loader source, warning, and raw field provenance.
/// ParsedMirror is never authority, and defaults are never used to populate raw fields.
/// </summary>
public sealed record RetentionSettingsLoadSnapshotV1(
    SettingsLoadSnapshot SourceMetadata,
    JsonElement? RawVersion,
    int VersionFieldCount,
    JsonElement? RawMaxItems,
    int MaxItemsFieldCount,
    JsonElement? RawUnlimitedHistory,
    int UnlimitedHistoryFieldCount,
    JsonElement? RawRetentionPolicyVersion,
    int RetentionPolicyVersionFieldCount,
    JsonElement? RawRetentionStoreIdentity,
    int RetentionStoreIdentityFieldCount,
    RetentionJsonMirrorV1? ParsedMirror)
{
    public SettingsFileState LoadSource => SourceMetadata.FileState;

    public SettingsLoadWarning? Warning => SourceMetadata.Warning;

    /// <summary>
    /// Returns a non-negative Int64 observation only for one unambiguous numeric MaxItems token.
    /// It remains JSON provenance, not an authority read or a confirmed quota.
    /// </summary>
    public long? UnambiguousMaxItemsInt64
    {
        get
        {
            if (MaxItemsFieldCount != 1
                || RawMaxItems is not { ValueKind: JsonValueKind.Number } raw
                || !raw.TryGetInt64(out var value)
                || value < 0)
                return null;
            return value;
        }
    }

    /// <summary>Returns only one unambiguous JSON Boolean; defaults never create a value.</summary>
    public bool? UnambiguousUnlimitedHistory
    {
        get
        {
            if (UnlimitedHistoryFieldCount != 1
                || RawUnlimitedHistory is not { ValueKind: JsonValueKind.True or JsonValueKind.False } raw)
                return null;
            return raw.GetBoolean();
        }
    }

    /// <summary>A JSON snapshot never establishes policy authority.</summary>
    public bool IsAuthoritative => false;
}
