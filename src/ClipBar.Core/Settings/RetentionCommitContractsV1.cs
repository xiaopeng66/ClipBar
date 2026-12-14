using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ClipBar.Core.Settings;

public readonly record struct RetentionOperationIdV1(Guid Value);

public sealed record RetentionStateVersionV1(string StoreIdentity, long PolicyVersion, long HistoryRevision);

/// <summary>The digest binds the frozen draft; the store must also compare its actual fields.</summary>
public sealed record RetentionDraftV1(bool Unlimited, long LastFiniteLimit, string DraftDigest)
{
    public static RetentionDraftV1 Create(bool unlimited, long lastFiniteLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lastFiniteLimit);
        var payload = string.Concat("retention-draft-v1\n", unlimited ? "1\n" : "0\n",
            lastFiniteLimit.ToString(CultureInfo.InvariantCulture));
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        return new RetentionDraftV1(unlimited, lastFiniteLimit, digest);
    }

    public bool HasValidDigest()
        => string.Equals(DraftDigest, Create(Unlimited, LastFiniteLimit).DraftDigest, StringComparison.Ordinal);
}

public sealed record RetentionCountsV1(long Total, long Protected, long Eligible);

public sealed record RetentionPrepareRequestV1(RetentionOperationIdV1 OperationId, RetentionDraftV1 Draft);

[Flags]
public enum RetentionConfirmationRequirementV1
{
    None = 0,
    DeleteExcess = 1,
    ProtectedOnlyExcess = 2,
    ZeroRetentionFutureCaptures = 4,
}

/// <summary>
/// Counts, policy version, history revision and the database-side candidate identity belong to
/// one preparation. The opaque token binds all of them; equal delete counts alone are not proof.
/// Even a preparation that needs no prompt returns a token for commit-time verification.
/// </summary>
public sealed record RetentionPreviewV1(
    RetentionOperationIdV1 OperationId,
    RetentionDraftV1 Draft,
    RetentionStateVersionV1 Basis,
    RetentionCountsV1 Counts,
    long DeleteCount,
    string ConfirmationToken,
    DateTimeOffset ExpiresAt,
    RetentionConfirmationRequirementV1 Requirements)
{
    public bool ConfirmationRequired => Requirements != RetentionConfirmationRequirementV1.None;
}

public enum RetentionPreparationFailureV1
{
    InvalidDraft,
    StatisticsUnavailable,
    CandidatePreparationFailed,
    Backpressure,
    ActivePreviewExists,
    CancelledBeforeCommit,
}

public abstract record RetentionPrepareResultV1(RetentionOperationIdV1 OperationId, string DraftDigest)
{
    public sealed record Ready(RetentionPreviewV1 Preview)
        : RetentionPrepareResultV1(Preview.OperationId, Preview.Draft.DraftDigest);

    public sealed record Rejected(
        RetentionOperationIdV1 OperationId, string DraftDigest, RetentionPreparationFailureV1 Reason)
        : RetentionPrepareResultV1(OperationId, DraftDigest);

    /// <summary>Resolve the existing operation before preparing or submitting another cleanup.</summary>
    public sealed record RecoveryRequired(RetentionOperationIdV1 OperationId, string DraftDigest)
        : RetentionPrepareResultV1(OperationId, DraftDigest);
}

public sealed record RetentionCommitRequestV1(
    RetentionOperationIdV1 OperationId, string DraftDigest, string ConfirmationToken);

/// <summary>
/// Evidence for the capacity SQLite transaction only. It does not report success for other
/// settings, JSON mirroring or view refresh, and is not permission to replay the deletion.
/// </summary>
public sealed record RetentionCommitReceiptV1(
    RetentionOperationIdV1 OperationId,
    string DraftDigest,
    RetentionStateVersionV1 StateVersion,
    long DeletedCount,
    DateTimeOffset CommittedAt)
{
    public IReadOnlyList<string> ImageCandidates { get; init; } = Array.Empty<string>();
}

public enum RetentionNotCommittedReasonV1
{
    InvalidRequest,
    CancelledBeforeCommit,
    PreviewAbandoned,
    ConfirmationRequired,
    PreviewExpired,
    HistoryChanged,
    PolicyChanged,
    Backpressure,
    StorageFailure,
}

public enum RetentionUnknownReasonV1
{
    CommitAcknowledgementLost,
    VerificationUnavailable,
    RecoveryPending,
    OperationConflict,
}

public abstract record RetentionCommitResultV1(RetentionOperationIdV1 OperationId, string DraftDigest)
{
    /// <summary>Use only after proving this operation did not commit; an I/O error is not proof.</summary>
    public sealed record NotCommitted(
        RetentionOperationIdV1 OperationId, string DraftDigest, RetentionNotCommittedReasonV1 Reason)
        : RetentionCommitResultV1(OperationId, DraftDigest);

    public sealed record Committed(RetentionCommitReceiptV1 Receipt)
        : RetentionCommitResultV1(Receipt.OperationId, Receipt.DraftDigest);

    /// <summary>
    /// Preserve this operation ID and block new cleanup submissions until resolved. A different
    /// digest for an existing ID is a conflict, not evidence that its prior request never committed.
    /// No deletion count is exposed while the outcome is unknown.
    /// </summary>
    public sealed record Unknown(
        RetentionOperationIdV1 OperationId, string DraftDigest, RetentionUnknownReasonV1 Reason)
        : RetentionCommitResultV1(OperationId, DraftDigest);
}

/// <summary>An independent capability; this does not change the legacy IClipRepository contract.</summary>
public interface IRetentionCommitStoreV1
{
    Task<RetentionPrepareResultV1> PrepareAsync(
        RetentionPrepareRequestV1 request, CancellationToken preparationToken = default);

    Task<RetentionCommitResultV1> CommitAsync(
        RetentionCommitRequestV1 request, CancellationToken callerToken = default);

    /// <summary>The caller supplies a bounded token independent of window-close/user cancellation.</summary>
    Task<RetentionCommitResultV1> ResolveAsync(
        RetentionOperationIdV1 operationId, string draftDigest, CancellationToken verificationToken = default);

    /// <summary>Abandon only unconfirmed work; never TTL-delete committed or UNKNOWN operations.</summary>
    Task<RetentionCommitResultV1> AbandonAsync(
        RetentionOperationIdV1 operationId, string draftDigest, CancellationToken cancellationToken = default);
}
