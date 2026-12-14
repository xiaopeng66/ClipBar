using System.IO;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Settings;

namespace ClipBar.App.Services;

/// <summary>
/// Keeps a retention commit, its runtime policy publication, and image release atomic with
/// capture's shared image-reference mutation gate.
/// </summary>
internal sealed class RetentionCommitGateStoreV1(
    IRetentionCommitStoreV1 inner,
    SqliteClipRepository repository,
    ImageReleaseCoordinator images,
    Action<RetentionPolicySnapshotV1> publishPolicy,
    Action suspendPolicy,
    Action<Exception> cleanupFailed) : IRetentionCommitStoreV1
{
    public Task<RetentionPrepareResultV1> PrepareAsync(
        RetentionPrepareRequestV1 request, CancellationToken preparationToken = default)
        => inner.PrepareAsync(request, preparationToken);

    public async Task<RetentionCommitResultV1> CommitAsync(
        RetentionCommitRequestV1 request, CancellationToken callerToken = default)
    {
        await ImageReferenceMutationGate.Semaphore.WaitAsync(callerToken).ConfigureAwait(false);
        try
        {
            RetentionCommitResultV1 result;
            try
            {
                result = await inner.CommitAsync(request, callerToken).ConfigureAwait(false);
            }
            catch
            {
                await RefreshPolicyUnderGateAsync().ConfigureAwait(false);
                throw;
            }

            if (!Matches(result, request.OperationId, request.DraftDigest))
            {
                await RefreshPolicyUnderGateAsync().ConfigureAwait(false);
                return new RetentionCommitResultV1.Unknown(
                    request.OperationId, request.DraftDigest, RetentionUnknownReasonV1.OperationConflict);
            }

            if (result is RetentionCommitResultV1.Committed committed)
            {
                await CompleteCommittedAsync(committed.Receipt).ConfigureAwait(false);
                return committed;
            }

            if (result is RetentionCommitResultV1.Unknown unknown)
            {
                var resolved = await ResolveUnknownUnderGateAsync(unknown).ConfigureAwait(false);
                if (resolved is RetentionCommitResultV1.Committed recovered)
                {
                    await CompleteCommittedAsync(recovered.Receipt).ConfigureAwait(false);
                    return recovered;
                }

                await RefreshPolicyUnderGateAsync().ConfigureAwait(false);
                return resolved;
            }

            await RefreshPolicyUnderGateAsync().ConfigureAwait(false);
            return result;
        }
        finally
        {
            ImageReferenceMutationGate.Semaphore.Release();
        }
    }

    public async Task<RetentionCommitResultV1> ResolveAsync(
        RetentionOperationIdV1 operationId, string draftDigest, CancellationToken verificationToken = default)
    {
        RetentionCommitResultV1 result;
        try
        {
            result = await inner.ResolveAsync(operationId, draftDigest, verificationToken).ConfigureAwait(false);
        }
        catch
        {
            await RefreshPolicyWithGateAsync().ConfigureAwait(false);
            throw;
        }

        await ImageReferenceMutationGate.Semaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!Matches(result, operationId, draftDigest))
            {
                await RefreshPolicyUnderGateAsync().ConfigureAwait(false);
                return new RetentionCommitResultV1.Unknown(
                    operationId, draftDigest, RetentionUnknownReasonV1.OperationConflict);
            }

            if (result is RetentionCommitResultV1.Committed committed)
                await CompleteCommittedAsync(committed.Receipt).ConfigureAwait(false);
            else
                await RefreshPolicyUnderGateAsync().ConfigureAwait(false);
            return result;
        }
        finally
        {
            ImageReferenceMutationGate.Semaphore.Release();
        }
    }

    public Task<RetentionCommitResultV1> AbandonAsync(
        RetentionOperationIdV1 operationId, string draftDigest, CancellationToken cancellationToken = default)
        => inner.AbandonAsync(operationId, draftDigest, cancellationToken);

    private async Task<RetentionCommitResultV1> ResolveUnknownUnderGateAsync(
        RetentionCommitResultV1.Unknown unknown)
    {
        using var verification = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var result = await inner.ResolveAsync(
                unknown.OperationId, unknown.DraftDigest, verification.Token).ConfigureAwait(false);
            return Matches(result, unknown.OperationId, unknown.DraftDigest) ? result : unknown;
        }
        catch
        {
            return unknown;
        }
    }

    private async Task RefreshPolicyWithGateAsync()
    {
        await ImageReferenceMutationGate.Semaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { await RefreshPolicyUnderGateAsync().ConfigureAwait(false); }
        finally { ImageReferenceMutationGate.Semaphore.Release(); }
    }

    private async Task RefreshPolicyUnderGateAsync()
    {
        try
        {
            var policy = await repository.GetRetentionPolicyV1Async(CancellationToken.None).ConfigureAwait(false);
            publishPolicy(policy);
        }
        catch
        {
            SuspendRuntimePolicy();
        }
    }

    private async Task CompleteCommittedAsync(RetentionCommitReceiptV1 receipt)
    {
        RetentionPolicySnapshotV1 policy;
        try
        {
            policy = await repository.GetRetentionPolicyV1Async(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            SuspendRuntimePolicy();
            throw;
        }

        if (!policy.IsActive
            || !string.Equals(policy.StoreIdentity, receipt.StateVersion.StoreIdentity, StringComparison.Ordinal)
            || policy.PolicyVersion < receipt.StateVersion.PolicyVersion)
        {
            SuspendRuntimePolicy();
            throw new InvalidDataException("The committed retention policy could not be verified.");
        }

        try { publishPolicy(policy); }
        catch
        {
            SuspendRuntimePolicy();
            throw;
        }

        try
        {
            await images.ReleaseUnreferencedUnderGateAsync(
                receipt.ImageCandidates, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            try { cleanupFailed(exception); }
            catch { }
        }
    }

    private void SuspendRuntimePolicy()
    {
        try { suspendPolicy(); }
        catch { }
    }

    private static bool Matches(
        RetentionCommitResultV1 result, RetentionOperationIdV1 operationId, string draftDigest)
        => result.OperationId == operationId
            && string.Equals(result.DraftDigest, draftDigest, StringComparison.Ordinal);
}
