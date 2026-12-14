namespace ClipBar.Core.Settings;

public sealed record RetentionPolicySnapshotV1(
    string StoreIdentity,
    long PolicyVersion,
    long HistoryRevision,
    bool IsActive,
    bool Unlimited,
    long LastFiniteLimit)
{
    public RetentionStateVersionV1 StateVersion
        => new(StoreIdentity, PolicyVersion, HistoryRevision);

    public RetentionMirrorPolicyV1? ToMirrorPolicy()
        => IsActive
            ? new RetentionMirrorPolicyV1(StoreIdentity, PolicyVersion, Unlimited, LastFiniteLimit)
            : null;
}

public sealed record RetentionPolicyBootstrapResultV1(
    RetentionPolicySnapshotV1 Policy,
    RetentionCountsV1 Counts,
    RetentionSeed Seed);
