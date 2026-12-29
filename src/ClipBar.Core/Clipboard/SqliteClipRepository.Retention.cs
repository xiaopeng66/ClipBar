using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipBar.Core.Settings;
using Microsoft.Data.Sqlite;

namespace ClipBar.Core.Clipboard;

public sealed partial class SqliteClipRepository
{
    private static readonly TimeSpan RetentionPreviewLifetime = TimeSpan.FromMinutes(10);

    private enum RetentionOperationStatus
    {
        Prepared = 0,
        Committed = 1,
        Abandoned = 2,
    }

    private sealed record RetentionOperationRow(
        string DraftDigest,
        bool Unlimited,
        long LastFiniteLimit,
        long BasisPolicyVersion,
        long BasisHistoryRevision,
        RetentionCountsV1 Counts,
        long DeleteCount,
        string CandidateDigest,
        string ConfirmationToken,
        long ExpiresAtUnixMilliseconds,
        RetentionConfirmationRequirementV1 Requirements,
        RetentionOperationStatus Status,
        long? DeletedCount,
        long? CommittedAtUnixMilliseconds,
        string? ResultStoreIdentity,
        long? ResultPolicyVersion,
        long? ResultHistoryRevision,
        string? ImageCandidatesJson);

    private readonly record struct CandidateSnapshot(long Count, string Digest);

    public async Task<RetentionPolicySnapshotV1> GetRetentionPolicyV1Async(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadRetentionPolicyAsync(connection, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Installs a finite policy only when the legacy JSON provenance is unambiguous and existing
    /// eligible history already fits it. This bootstrap never removes rows.
    /// </summary>
    public async Task<RetentionPolicyBootstrapResultV1> BootstrapRetentionPolicyV1Async(
        RetentionSettingsLoadSnapshotV1 provenance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var policy = await ReadRetentionPolicyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var counts = await ReadRetentionCountsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var seed = new RetentionSeed(RetentionSeedState.Unresolved, null, RetentionSeedReason.None);

        if (!policy.IsActive)
        {
            seed = RetentionSeed.FromLegacySettings(provenance.SourceMetadata, counts.Eligible);
            if (seed.State == RetentionSeedState.LegacyFinite && seed.FiniteLimit is { } finiteLimit)
            {
                await using var activate = connection.CreateCommand();
                activate.Transaction = transaction;
                activate.CommandText = """
                    UPDATE retention_state
                    SET policy_active=1, unlimited=0, last_finite_limit=$limit,
                        policy_version=policy_version+1
                    WHERE singleton=1 AND policy_active=0 AND policy_version < 9223372036854775807;
                    """;
                activate.Parameters.AddWithValue("$limit", finiteLimit);
                if (await activate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    throw new InvalidOperationException("The retention policy could not be seeded safely.");
                policy = await ReadRetentionPolicyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionPolicyBootstrapResultV1(policy, counts, seed);
    }

    public async Task<RetentionPrepareResultV1> PrepareAsync(
        RetentionPrepareRequestV1 request,
        CancellationToken preparationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OperationId.Value == Guid.Empty || request.Draft is null
            || request.Draft.LastFiniteLimit < 0 || !request.Draft.HasValidDigest())
        {
            return new RetentionPrepareResultV1.Rejected(
                request.OperationId, request.Draft?.DraftDigest ?? string.Empty,
                RetentionPreparationFailureV1.InvalidDraft);
        }

        var establishedNewOperation = false;
        try
        {
            preparationToken.ThrowIfCancellationRequested();
            await EnsureInitializedAsync(preparationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(preparationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);

            var existing = await ReadRetentionOperationAsync(
                connection, transaction, request.OperationId, preparationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!MatchesDraft(existing, request.Draft))
                    return new RetentionPrepareResultV1.RecoveryRequired(request.OperationId, request.Draft.DraftDigest);

                var current = await ReadRetentionPolicyAsync(connection, transaction, preparationToken).ConfigureAwait(false);
                if (existing.Status == RetentionOperationStatus.Prepared
                    && existing.ExpiresAtUnixMilliseconds > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    && existing.BasisPolicyVersion == current.PolicyVersion
                    && existing.BasisHistoryRevision == current.HistoryRevision)
                {
                    return new RetentionPrepareResultV1.Ready(BuildPreview(request.OperationId, existing, current));
                }

                return new RetentionPrepareResultV1.RecoveryRequired(request.OperationId, request.Draft.DraftDigest);
            }
            establishedNewOperation = true;

            var policy = await ReadRetentionPolicyAsync(connection, transaction, preparationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using (var expire = connection.CreateCommand())
            {
                expire.Transaction = transaction;
                expire.CommandText = """
                    UPDATE retention_operations SET status=2
                    WHERE status=0 AND (expires_at_ms<=$now OR basis_policy_version<>$policyVersion
                        OR basis_history_revision<>$historyRevision);
                    """;
                expire.Parameters.AddWithValue("$now", now);
                expire.Parameters.AddWithValue("$policyVersion", policy.PolicyVersion);
                expire.Parameters.AddWithValue("$historyRevision", policy.HistoryRevision);
                await expire.ExecuteNonQueryAsync(preparationToken).ConfigureAwait(false);
            }
            var counts = await ReadRetentionCountsAsync(connection, transaction, preparationToken).ConfigureAwait(false);
            var deleteCount = request.Draft.Unlimited
                ? 0
                : Math.Max(0, counts.Eligible - request.Draft.LastFiniteLimit);
            var candidateLimit = request.Draft.Unlimited ? long.MaxValue : request.Draft.LastFiniteLimit;
            var candidates = await ComputeCandidateSnapshotAsync(
                connection, transaction, candidateLimit, preparationToken).ConfigureAwait(false);
            if (candidates.Count != deleteCount)
                return new RetentionPrepareResultV1.Rejected(
                    request.OperationId, request.Draft.DraftDigest,
                    RetentionPreparationFailureV1.CandidatePreparationFailed);

            var requirements = RetentionConfirmationRequirementV1.None;
            if (deleteCount > 0) requirements |= RetentionConfirmationRequirementV1.DeleteExcess;
            if (!request.Draft.Unlimited && request.Draft.LastFiniteLimit == 0
                && (!policy.IsActive || policy.Unlimited || policy.LastFiniteLimit != 0))
                requirements |= RetentionConfirmationRequirementV1.ZeroRetentionFutureCaptures;

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var expiresAt = DateTimeOffset.UtcNow.Add(RetentionPreviewLifetime);
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO retention_operations(
                    operation_id,draft_digest,unlimited,last_finite_limit,
                    basis_policy_version,basis_history_revision,total_count,protected_count,eligible_count,
                    delete_count,candidate_digest,confirmation_token,expires_at_ms,requirements,status)
                VALUES($operation,$digest,$unlimited,$limit,$policyVersion,$historyRevision,
                    $total,$protected,$eligible,$deleteCount,$candidateDigest,$token,$expires,$requirements,0);
                """;
            insert.Parameters.AddWithValue("$operation", FormatOperationId(request.OperationId));
            insert.Parameters.AddWithValue("$digest", request.Draft.DraftDigest);
            insert.Parameters.AddWithValue("$unlimited", request.Draft.Unlimited ? 1 : 0);
            insert.Parameters.AddWithValue("$limit", request.Draft.LastFiniteLimit);
            insert.Parameters.AddWithValue("$policyVersion", policy.PolicyVersion);
            insert.Parameters.AddWithValue("$historyRevision", policy.HistoryRevision);
            insert.Parameters.AddWithValue("$total", counts.Total);
            insert.Parameters.AddWithValue("$protected", counts.Protected);
            insert.Parameters.AddWithValue("$eligible", counts.Eligible);
            insert.Parameters.AddWithValue("$deleteCount", deleteCount);
            insert.Parameters.AddWithValue("$candidateDigest", candidates.Digest);
            insert.Parameters.AddWithValue("$token", token);
            insert.Parameters.AddWithValue("$expires", expiresAt.ToUnixTimeMilliseconds());
            insert.Parameters.AddWithValue("$requirements", (int)requirements);
            await insert.ExecuteNonQueryAsync(preparationToken).ConfigureAwait(false);
            await transaction.CommitAsync(preparationToken).ConfigureAwait(false);

            var prepared = new RetentionOperationRow(
                request.Draft.DraftDigest, request.Draft.Unlimited, request.Draft.LastFiniteLimit,
                policy.PolicyVersion, policy.HistoryRevision, counts, deleteCount, candidates.Digest,
                token, expiresAt.ToUnixTimeMilliseconds(), requirements, RetentionOperationStatus.Prepared,
                null, null, null, null, null, null);
            return new RetentionPrepareResultV1.Ready(BuildPreview(request.OperationId, prepared, policy));
        }
        catch (OperationCanceledException) when (preparationToken.IsCancellationRequested && establishedNewOperation)
        {
            return new RetentionPrepareResultV1.Rejected(
                request.OperationId, request.Draft.DraftDigest,
                RetentionPreparationFailureV1.CancelledBeforeCommit);
        }
        catch (Exception) when (establishedNewOperation)
        {
            return new RetentionPrepareResultV1.Rejected(
                request.OperationId, request.Draft.DraftDigest,
                RetentionPreparationFailureV1.CandidatePreparationFailed);
        }
        catch (Exception)
        {
            return new RetentionPrepareResultV1.RecoveryRequired(request.OperationId, request.Draft.DraftDigest);
        }
    }

    public async Task<RetentionCommitResultV1> CommitAsync(
        RetentionCommitRequestV1 request,
        CancellationToken callerToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OperationId.Value == Guid.Empty || string.IsNullOrWhiteSpace(request.DraftDigest))
            return NotCommitted(request, RetentionNotCommittedReasonV1.InvalidRequest);
        var commitAttempted = false;
        var uncommittedRecordObserved = false;
        try
        {
            callerToken.ThrowIfCancellationRequested();
            await EnsureInitializedAsync(callerToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(callerToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var operation = await ReadRetentionOperationAsync(
                connection, transaction, request.OperationId, callerToken).ConfigureAwait(false);
            if (operation is null) return NotCommitted(request, RetentionNotCommittedReasonV1.InvalidRequest);
            if (!string.Equals(operation.DraftDigest, request.DraftDigest, StringComparison.Ordinal))
                return new RetentionCommitResultV1.Unknown(
                    request.OperationId, request.DraftDigest, RetentionUnknownReasonV1.OperationConflict);
            if (operation.Status == RetentionOperationStatus.Committed)
            {
                return new RetentionCommitResultV1.Committed(BuildReceipt(request.OperationId, operation));
            }
            uncommittedRecordObserved = true;
            if (operation.Status == RetentionOperationStatus.Abandoned)
                return NotCommitted(request, RetentionNotCommittedReasonV1.PreviewAbandoned);
            if (!string.Equals(operation.ConfirmationToken, request.ConfirmationToken, StringComparison.Ordinal))
                return NotCommitted(request, RetentionNotCommittedReasonV1.ConfirmationRequired);
            if (operation.ExpiresAtUnixMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                return NotCommitted(request, RetentionNotCommittedReasonV1.PreviewExpired);

            var current = await ReadRetentionPolicyAsync(connection, transaction, callerToken).ConfigureAwait(false);
            if (current.PolicyVersion != operation.BasisPolicyVersion)
                return NotCommitted(request, RetentionNotCommittedReasonV1.PolicyChanged);
            if (current.HistoryRevision != operation.BasisHistoryRevision)
                return NotCommitted(request, RetentionNotCommittedReasonV1.HistoryChanged);

            var counts = await ReadRetentionCountsAsync(connection, transaction, callerToken).ConfigureAwait(false);
            var deleteCount = operation.Unlimited ? 0 : Math.Max(0, counts.Eligible - operation.LastFiniteLimit);
            var candidateLimit = operation.Unlimited ? long.MaxValue : operation.LastFiniteLimit;
            var candidates = await ComputeCandidateSnapshotAsync(
                connection, transaction, candidateLimit, callerToken).ConfigureAwait(false);
            if (counts != operation.Counts || deleteCount != operation.DeleteCount
                || candidates.Count != operation.DeleteCount
                || !string.Equals(candidates.Digest, operation.CandidateDigest, StringComparison.Ordinal))
            {
                return NotCommitted(request, RetentionNotCommittedReasonV1.HistoryChanged);
            }
            if (current.PolicyVersion == long.MaxValue)
                return NotCommitted(request, RetentionNotCommittedReasonV1.StorageFailure);

            callerToken.ThrowIfCancellationRequested();
            var imageCandidates = await DeleteRetentionCandidatesAsync(
                connection, transaction, candidateLimit).ConfigureAwait(false);
            if (imageCandidates.DeletedCount != operation.DeleteCount)
                throw new InvalidDataException("The retention candidate set changed inside its write transaction.");

            await using (var updatePolicy = connection.CreateCommand())
            {
                updatePolicy.Transaction = transaction;
                updatePolicy.CommandText = """
                    UPDATE retention_state
                    SET policy_active=1, unlimited=$unlimited, last_finite_limit=$limit,
                        policy_version=policy_version+1
                    WHERE singleton=1 AND policy_version=$basis AND policy_version < 9223372036854775807;
                    """;
                updatePolicy.Parameters.AddWithValue("$unlimited", operation.Unlimited ? 1 : 0);
                updatePolicy.Parameters.AddWithValue("$limit", operation.LastFiniteLimit);
                updatePolicy.Parameters.AddWithValue("$basis", operation.BasisPolicyVersion);
                if (await updatePolicy.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) != 1)
                    throw new InvalidOperationException("The retention policy changed before commit.");
            }

            current = await ReadRetentionPolicyAsync(connection, transaction, CancellationToken.None).ConfigureAwait(false);
            var committedAt = DateTimeOffset.UtcNow;
            var imageJson = JsonSerializer.Serialize(imageCandidates.Paths);
            await using (var finish = connection.CreateCommand())
            {
                finish.Transaction = transaction;
                finish.CommandText = """
                    UPDATE retention_operations
                    SET status=1,deleted_count=$deletedCount,committed_at_ms=$committedAt,
                        result_store_identity=$storeIdentity,result_policy_version=$policyVersion,
                        result_history_revision=$historyRevision,image_candidates_json=$images
                    WHERE operation_id=$operation AND status=0;
                    """;
                finish.Parameters.AddWithValue("$deletedCount", imageCandidates.DeletedCount);
                finish.Parameters.AddWithValue("$committedAt", committedAt.ToUnixTimeMilliseconds());
                finish.Parameters.AddWithValue("$storeIdentity", current.StoreIdentity);
                finish.Parameters.AddWithValue("$policyVersion", current.PolicyVersion);
                finish.Parameters.AddWithValue("$historyRevision", current.HistoryRevision);
                finish.Parameters.AddWithValue("$images", imageJson);
                finish.Parameters.AddWithValue("$operation", FormatOperationId(request.OperationId));
                if (await finish.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) != 1)
                    throw new InvalidOperationException("The retention operation journal could not be committed.");
            }

            commitAttempted = true;
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            var receipt = new RetentionCommitReceiptV1(
                request.OperationId, operation.DraftDigest, current.StateVersion,
                imageCandidates.DeletedCount, committedAt)
            {
                ImageCandidates = imageCandidates.Paths,
            };
            return new RetentionCommitResultV1.Committed(receipt);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested && uncommittedRecordObserved && !commitAttempted)
        {
            return NotCommitted(request, RetentionNotCommittedReasonV1.CancelledBeforeCommit);
        }
        catch (Exception)
        {
            return commitAttempted || !uncommittedRecordObserved
                ? new RetentionCommitResultV1.Unknown(
                    request.OperationId, request.DraftDigest, commitAttempted ? RetentionUnknownReasonV1.CommitAcknowledgementLost
                        : RetentionUnknownReasonV1.VerificationUnavailable)
                : NotCommitted(request, RetentionNotCommittedReasonV1.StorageFailure);
        }
    }

    public async Task<RetentionCommitResultV1> ResolveAsync(
        RetentionOperationIdV1 operationId,
        string draftDigest,
        CancellationToken verificationToken = default)
    {
        var request = new RetentionCommitRequestV1(operationId, draftDigest, string.Empty);
        if (operationId.Value == Guid.Empty || string.IsNullOrWhiteSpace(draftDigest))
            return NotCommitted(request, RetentionNotCommittedReasonV1.InvalidRequest);

        try
        {
            await EnsureInitializedAsync(verificationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(verificationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var operation = await ReadRetentionOperationAsync(
                connection, transaction, operationId, verificationToken).ConfigureAwait(false);
            if (operation is null) return NotCommitted(request, RetentionNotCommittedReasonV1.InvalidRequest);
            if (!string.Equals(operation.DraftDigest, draftDigest, StringComparison.Ordinal))
                return new RetentionCommitResultV1.Unknown(
                    operationId, draftDigest, RetentionUnknownReasonV1.OperationConflict);
            if (operation.Status == RetentionOperationStatus.Committed)
                return new RetentionCommitResultV1.Committed(BuildReceipt(operationId, operation));

            var reason = operation.Status == RetentionOperationStatus.Abandoned
                ? RetentionNotCommittedReasonV1.PreviewAbandoned
                : operation.ExpiresAtUnixMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    ? RetentionNotCommittedReasonV1.PreviewExpired
                    : await ResolvePreparedReasonAsync(connection, transaction, operation, verificationToken).ConfigureAwait(false);

            if (operation.Status == RetentionOperationStatus.Prepared)
            {
                await using var abandon = connection.CreateCommand();
                abandon.Transaction = transaction;
                abandon.CommandText = "UPDATE retention_operations SET status=2 WHERE operation_id=$operation AND status=0;";
                abandon.Parameters.AddWithValue("$operation", FormatOperationId(operationId));
                await abandon.ExecuteNonQueryAsync(verificationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(verificationToken).ConfigureAwait(false);
            return NotCommitted(request, reason);
        }
        catch (OperationCanceledException) when (verificationToken.IsCancellationRequested)
        {
            return new RetentionCommitResultV1.Unknown(
                operationId, draftDigest, RetentionUnknownReasonV1.VerificationUnavailable);
        }
        catch (Exception)
        {
            return new RetentionCommitResultV1.Unknown(
                operationId, draftDigest, RetentionUnknownReasonV1.VerificationUnavailable);
        }
    }

    public async Task<RetentionCommitResultV1> AbandonAsync(
        RetentionOperationIdV1 operationId,
        string draftDigest,
        CancellationToken cancellationToken = default)
    {
        var request = new RetentionCommitRequestV1(operationId, draftDigest, string.Empty);
        if (operationId.Value == Guid.Empty || string.IsNullOrWhiteSpace(draftDigest))
            return NotCommitted(request, RetentionNotCommittedReasonV1.InvalidRequest);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var operation = await ReadRetentionOperationAsync(
                connection, transaction, operationId, cancellationToken).ConfigureAwait(false);
            if (operation is null) return NotCommitted(request, RetentionNotCommittedReasonV1.InvalidRequest);
            if (!string.Equals(operation.DraftDigest, draftDigest, StringComparison.Ordinal))
                return new RetentionCommitResultV1.Unknown(
                    operationId, draftDigest, RetentionUnknownReasonV1.OperationConflict);
            if (operation.Status == RetentionOperationStatus.Committed)
                return new RetentionCommitResultV1.Committed(BuildReceipt(operationId, operation));
            if (operation.Status == RetentionOperationStatus.Prepared)
            {
                await using var abandon = connection.CreateCommand();
                abandon.Transaction = transaction;
                abandon.CommandText = "UPDATE retention_operations SET status=2 WHERE operation_id=$operation AND status=0;";
                abandon.Parameters.AddWithValue("$operation", FormatOperationId(operationId));
                await abandon.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return NotCommitted(request, RetentionNotCommittedReasonV1.PreviewAbandoned);
        }
        catch (Exception)
        {
            return new RetentionCommitResultV1.Unknown(
                operationId, draftDigest, RetentionUnknownReasonV1.VerificationUnavailable);
        }
    }

    private static async Task<RetentionPolicySnapshotV1> ReadRetentionPolicyAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT store_identity,policy_version,history_revision,policy_active,unlimited,last_finite_limit
            FROM retention_state WHERE singleton=1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("The history database has no retention state row.");
        return new RetentionPolicySnapshotV1(
            reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt32(3) != 0, reader.GetInt32(4) != 0, reader.GetInt64(5));
    }

    private static async Task<RetentionCountsV1> ReadRetentionCountsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*),
                   COUNT(*) FILTER (WHERE is_pinned <> 0 OR collection_id IS NOT NULL),
                   COUNT(*) FILTER (WHERE is_pinned = 0 AND collection_id IS NULL)
            FROM clips;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("History statistics did not return a result.");
        return new RetentionCountsV1(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static async Task<RetentionOperationRow?> ReadRetentionOperationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RetentionOperationIdV1 operationId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT draft_digest,unlimited,last_finite_limit,basis_policy_version,basis_history_revision,
                total_count,protected_count,eligible_count,delete_count,candidate_digest,confirmation_token,
                expires_at_ms,requirements,status,deleted_count,committed_at_ms,result_store_identity,
                result_policy_version,result_history_revision,image_candidates_json
            FROM retention_operations WHERE operation_id=$operation;
            """;
        command.Parameters.AddWithValue("$operation", FormatOperationId(operationId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new RetentionOperationRow(
            reader.GetString(0), reader.GetInt32(1) != 0, reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4),
            new RetentionCountsV1(reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7)),
            reader.GetInt64(8), reader.GetString(9), reader.GetString(10), reader.GetInt64(11),
            (RetentionConfirmationRequirementV1)reader.GetInt32(12),
            (RetentionOperationStatus)reader.GetInt32(13),
            reader.IsDBNull(14) ? null : reader.GetInt64(14),
            reader.IsDBNull(15) ? null : reader.GetInt64(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetInt64(17),
            reader.IsDBNull(18) ? null : reader.GetInt64(18),
            reader.IsDBNull(19) ? null : reader.GetString(19));
    }

    private async Task<CandidateSnapshot> ComputeCandidateSnapshotAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long keepLimit,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id FROM clips
            WHERE is_pinned=0 AND collection_id IS NULL
            ORDER BY updated_at DESC,id ASC LIMIT -1 OFFSET $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Max(0, keepLimit));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var lengthBuffer = new byte[sizeof(int)];
        long count = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = Encoding.UTF8.GetBytes(reader.GetString(0));
            BinaryPrimitives.WriteInt32BigEndian(lengthBuffer, bytes.Length);
            hash.AppendData(lengthBuffer);
            hash.AppendData(bytes);
            count++;
        }
        return new CandidateSnapshot(count, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private async Task<(long DeletedCount, IReadOnlyList<string> Paths)> DeleteRetentionCandidatesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long keepLimit)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM clips WHERE id IN (
                SELECT id FROM clips WHERE is_pinned=0 AND collection_id IS NULL
                ORDER BY updated_at DESC,id ASC LIMIT -1 OFFSET $limit
            ) RETURNING image_path;
            """;
        command.Parameters.AddWithValue("$limit", Math.Max(0, keepLimit));
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long deletedCount = 0;
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            deletedCount++;
            if (!reader.IsDBNull(0) && NormalizeImagePath(reader.GetString(0)) is { } path)
                paths.Add(path);
        }
        return (deletedCount, paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private async Task<RetentionNotCommittedReasonV1> ResolvePreparedReasonAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RetentionOperationRow operation,
        CancellationToken cancellationToken)
    {
        var policy = await ReadRetentionPolicyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (policy.PolicyVersion != operation.BasisPolicyVersion)
            return RetentionNotCommittedReasonV1.PolicyChanged;
        if (policy.HistoryRevision != operation.BasisHistoryRevision)
            return RetentionNotCommittedReasonV1.HistoryChanged;
        return RetentionNotCommittedReasonV1.PreviewAbandoned;
    }

    private RetentionCommitReceiptV1 BuildReceipt(
        RetentionOperationIdV1 operationId,
        RetentionOperationRow operation)
    {
        if (operation.DeletedCount is null || operation.CommittedAtUnixMilliseconds is null
            || operation.ResultStoreIdentity is null || operation.ResultPolicyVersion is null
            || operation.ResultHistoryRevision is null)
            throw new InvalidDataException("A committed retention operation has an incomplete receipt.");
        var imageCandidates = DeserializeImageCandidates(operation.ImageCandidatesJson)
            .Select(NormalizeImagePath)
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new RetentionCommitReceiptV1(
            operationId,
            operation.DraftDigest,
            new RetentionStateVersionV1(
                operation.ResultStoreIdentity,
                operation.ResultPolicyVersion.Value,
                operation.ResultHistoryRevision.Value),
            operation.DeletedCount.Value,
            DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtUnixMilliseconds.Value))
        {
            ImageCandidates = imageCandidates,
        };
    }


    private IReadOnlyList<string?> DeserializeImageCandidates(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string?>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static RetentionPreviewV1 BuildPreview(
        RetentionOperationIdV1 operationId,
        RetentionOperationRow operation,
        RetentionPolicySnapshotV1 policy)
        => new(
            operationId,
            new RetentionDraftV1(operation.Unlimited, operation.LastFiniteLimit, operation.DraftDigest),
            new RetentionStateVersionV1(policy.StoreIdentity, operation.BasisPolicyVersion, operation.BasisHistoryRevision),
            operation.Counts,
            operation.DeleteCount,
            operation.ConfirmationToken,
            DateTimeOffset.FromUnixTimeMilliseconds(operation.ExpiresAtUnixMilliseconds),
            operation.Requirements);

    private static bool MatchesDraft(RetentionOperationRow operation, RetentionDraftV1 draft)
        => operation.Unlimited == draft.Unlimited
            && operation.LastFiniteLimit == draft.LastFiniteLimit
            && string.Equals(operation.DraftDigest, draft.DraftDigest, StringComparison.Ordinal);

    private static string FormatOperationId(RetentionOperationIdV1 operationId)
        => operationId.Value.ToString("N");

    private static RetentionCommitResultV1.NotCommitted NotCommitted(
        RetentionCommitRequestV1 request,
        RetentionNotCommittedReasonV1 reason)
        => new(request.OperationId, request.DraftDigest, reason);
}
