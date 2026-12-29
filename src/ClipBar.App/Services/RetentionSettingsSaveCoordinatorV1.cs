using System.Text.Json;
using ClipBar.Core.Models;
using ClipBar.Core.Settings;

namespace ClipBar.App.Services;

internal sealed record RetentionSettingsSaveRequestV1(
    RetentionOperationIdV1 OperationId, AppSettings Settings, RetentionDraftV1 Retention);

internal enum RetentionSaveStatusV1
{
    NotCommitted,
    Unknown,
    DraftConflict,
    CapacityCommittedOtherSettingsFailed,
    CapacityCommittedMirrorFailed,
    CapacityCommittedRefreshFailed,
    Succeeded,
}

internal sealed record RetentionSettingsSaveResultV1(
    RetentionOperationIdV1 OperationId,
    RetentionSaveStatusV1 Status,
    RetentionCommitReceiptV1? Receipt = null,
    string? Error = null,
    bool CanReviseOtherSettings = false);

// A receipt proves only the capacity transaction; later settings stages cannot roll it back.
internal sealed class RetentionSettingsSaveCoordinatorV1(
    IRetentionCommitStoreV1 store,
    Func<AppSettings, string?> validate,
    Func<RetentionPreviewV1, CancellationToken, Task<bool>> confirm,
    Func<AppSettings, Task> applyOtherSettings,
    Func<RetentionCommitReceiptV1, AppSettings, Task> mirror,
    Func<Task> refresh,
    TimeSpan verificationTimeout)
{
    private readonly object _gate = new();
    private Operation? _operation;
    private (RetentionSettingsSaveRequestV1? InitialCaller, Task<RetentionSettingsSaveResultV1> Task)? _flight;

    internal bool TryReviseOtherSettings(RetentionSettingsSaveRequestV1 request)
    {
        lock (_gate)
        {
            if (_flight is not null || _operation is not { NextStage: 0, Receipt: not null } operation
                || operation.Result is not { CanReviseOtherSettings: true } failure)
                return false;

            var revised = request with { Settings = request.Settings.Clone() };
            if (!SameCapacity(operation.Request, revised)
                || revised.Settings.MaxItems != revised.Retention.LastFiniteLimit
                || revised.Settings.UnlimitedHistory != revised.Retention.Unlimited
                || operation.Request.Settings.ContentEquals(revised.Settings))
                return false;

            operation.Request = revised;
            operation.Result = failure with { CanReviseOtherSettings = false };
            return true;
        }
    }

    private static bool SameCapacity(RetentionSettingsSaveRequestV1 frozen, RetentionSettingsSaveRequestV1 request)
        => frozen.OperationId == request.OperationId && frozen.Retention == request.Retention
            && frozen.Settings.MaxItems == request.Settings.MaxItems
            && frozen.Settings.UnlimitedHistory == request.Settings.UnlimitedHistory;

    private static bool SameSettings(AppSettings frozen, AppSettings settings)
        => JsonSerializer.Serialize(frozen) == JsonSerializer.Serialize(settings);

    public Task<RetentionSettingsSaveResultV1> SaveAsync(
        RetentionSettingsSaveRequestV1 request, CancellationToken cancellationToken = default,
        Action? onCommitStarted = null)
    {
        TaskCompletionSource<RetentionSettingsSaveResultV1> completion;
        Operation operation;
        lock (_gate)
        {
            if (_flight is { } flight)
            {
                var active = _operation!.Request;
                if (!SameCapacity(active, request)
                    || (!ReferenceEquals(flight.InitialCaller, request) && !SameSettings(active.Settings, request.Settings)))
                    return Task.FromResult(new RetentionSettingsSaveResultV1(request.OperationId,
                        RetentionSaveStatusV1.DraftConflict, Error: "A different capacity operation or draft is already in flight."));
                return flight.Task;
            }
            if (_operation is { } previous)
            {
                if (previous.Request.OperationId == request.OperationId)
                {
                    if (previous.Request.Retention != request.Retention || !SameSettings(previous.Request.Settings, request.Settings))
                        return Task.FromResult(Result(previous, RetentionSaveStatusV1.DraftConflict,
                            "The draft changed; the earlier operation does not apply these edits."));
                    if (previous.Finished) return Task.FromResult(previous.Result!);
                    operation = previous;
                }
                else if (!previous.Finished)
                {
                    return Task.FromResult(previous.Result! with
                    {
                        Error = "The previous capacity operation must be resolved before another save.",
                        CanReviseOtherSettings = false,
                    });
                }
                else
                {
                    operation = new(request with { Settings = request.Settings.Clone() });
                }
            }
            else
            {
                operation = new(request with { Settings = request.Settings.Clone() });
            }
            _operation = operation;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _flight = (operation.Result is null ? request : null, completion.Task);
        }
        _ = CompleteAsync(operation, completion, cancellationToken, onCommitStarted);
        return completion.Task;
    }

    private async Task CompleteAsync(Operation operation,
        TaskCompletionSource<RetentionSettingsSaveResultV1> completion, CancellationToken token,
        Action? onCommitStarted)
    {
        RetentionSettingsSaveResultV1 result;
        try
        {
            result = await RunAsync(operation, token, onCommitStarted);
        }
        catch (Exception exception)
        {
            result = Result(operation, operation.CommitInvoked
                ? RetentionSaveStatusV1.Unknown : RetentionSaveStatusV1.NotCommitted, exception.Message);
        }
        lock (_gate)
        {
            operation.Result = result;
            operation.Finished = result.Status is RetentionSaveStatusV1.Succeeded or RetentionSaveStatusV1.NotCommitted;
            _flight = null;
            completion.TrySetResult(result);
        }
    }

    private async Task<RetentionSettingsSaveResultV1> RunAsync(
        Operation operation, CancellationToken token, Action? onCommitStarted)
    {
        var request = operation.Request;
        if (operation.CommitInvoked) onCommitStarted?.Invoke();

        string? validationError = null;
        if (operation.NextStage == 0)
        {
            try
            {
                validationError = validate(request.Settings.Clone());
            }
            catch (Exception exception)
            {
                validationError = exception.Message;
            }
        }

        if (!operation.Started)
        {
            // Validation can fail because a later non-capacity setting is no longer applicable,
            // but that cannot prove that this operation's capacity transaction did not commit.
            // Resolve the original identity before exposing NotCommitted or opening another opId.
            operation.Started = true;
            if (validationError is not null)
                return await ResolveValidationFailureAsync(operation, validationError, onCommitStarted);

            // Even an already-cancelled caller must discover an existing operation first.
            // Ready checks cancellation before any new commit; recovery verifies independently.
            RetentionPrepareResultV1 preparation;
            try
            {
                preparation = await store.PrepareAsync(new(request.OperationId, request.Retention), token);
            }
            catch (Exception)
            {
                // A recovery read can fail for an operation that already committed. Resolve
                // its original identity independently; an I/O error is not proof of no deletion.
                preparation = new RetentionPrepareResultV1.RecoveryRequired(
                    request.OperationId, request.Retention.DraftDigest);
            }
            var preparationMismatch = preparation.OperationId != request.OperationId
                || preparation.DraftDigest != request.Retention.DraftDigest
                || (preparation is RetentionPrepareResultV1.Ready supplied
                    && (supplied.Preview.OperationId != request.OperationId
                        || supplied.Preview.Draft != request.Retention));
            if (preparationMismatch)
            {
                // An unexpected preparation identity or draft cannot prove this operation did not commit.
                MarkCommitInvoked(operation, onCommitStarted);
            }
            else if (preparation is RetentionPrepareResultV1.Rejected rejected)
                return Result(operation, RetentionSaveStatusV1.NotCommitted, rejected.Reason.ToString());
            else if (preparation is RetentionPrepareResultV1.RecoveryRequired)
            {
                MarkCommitInvoked(operation, onCommitStarted);
            }
            else if (preparation is RetentionPrepareResultV1.Ready ready)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (ready.Preview.ConfirmationRequired
                        && !await confirm(ready.Preview, token).WaitAsync(token))
                    {
                        await AbandonAsync(operation);
                        return Result(operation, RetentionSaveStatusV1.NotCommitted);
                    }
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception exception)
                {
                    await AbandonAsync(operation);
                    return Result(operation, RetentionSaveStatusV1.NotCommitted, exception.Message);
                }
                MarkCommitInvoked(operation, onCommitStarted);
                RetentionCommitResultV1? committed = null;
                try
                {
                    committed = await store.CommitAsync(new(request.OperationId,
                        request.Retention.DraftDigest, ready.Preview.ConfirmationToken), token);
                }
                catch (Exception)
                {
                    // Once invoked, an acknowledgement failure is not proof of rollback.
                }
                if (Matches(operation, committed))
                {
                    if (committed is RetentionCommitResultV1.NotCommitted notCommitted)
                        return Result(operation, RetentionSaveStatusV1.NotCommitted, notCommitted.Reason.ToString());
                    if (committed is RetentionCommitResultV1.Committed receipt)
                        operation.Receipt = receipt.Receipt;
                }
            }
            else
            {
                return Result(operation, RetentionSaveStatusV1.NotCommitted, "Unrecognized preparation result.");
            }
        }
        else if (validationError is not null)
        {
            if (operation.Receipt is not null)
                return Result(operation, RetentionSaveStatusV1.CapacityCommittedOtherSettingsFailed,
                    validationError);
            return await ResolveValidationFailureAsync(operation, validationError, onCommitStarted);
        }

        if (operation.Receipt is null)
        {
            var resolution = await ResolveAsync(operation);
            if (!Matches(operation, resolution)) return Result(operation, RetentionSaveStatusV1.Unknown);
            if (resolution is RetentionCommitResultV1.NotCommitted notCommitted)
                return Result(operation, RetentionSaveStatusV1.NotCommitted, notCommitted.Reason.ToString());
            if (resolution is not RetentionCommitResultV1.Committed committed)
                return Result(operation, RetentionSaveStatusV1.Unknown);
            operation.Receipt = committed.Receipt;
            MarkCommitInvoked(operation, onCommitStarted);
        }

        if (operation.NextStage == 0)
        {
            var settings = request.Settings.Clone();
            try
            {
                await applyOtherSettings(settings);
                operation.NextStage = 1;
            }
            catch (Exception exception)
            {
                return Result(operation, RetentionSaveStatusV1.CapacityCommittedOtherSettingsFailed,
                    exception.Message, canReviseOtherSettings: true);
            }
        }
        try
        {
            if (operation.NextStage == 1)
            {
                await mirror(operation.Receipt, request.Settings.Clone());
                operation.NextStage = 2;
            }
        }
        catch (Exception exception)
        {
            return Result(operation, RetentionSaveStatusV1.CapacityCommittedMirrorFailed, exception.Message);
        }
        try
        {
            if (operation.NextStage == 2)
            {
                await refresh();
                operation.NextStage = 3;
            }
        }
        catch (Exception exception)
        {
            return Result(operation, RetentionSaveStatusV1.CapacityCommittedRefreshFailed, exception.Message);
        }
        return Result(operation, RetentionSaveStatusV1.Succeeded);
    }

    private async Task<RetentionSettingsSaveResultV1> ResolveValidationFailureAsync(
        Operation operation, string validationError, Action? onCommitStarted)
    {
        if (operation.Receipt is not null)
            return Result(operation, RetentionSaveStatusV1.CapacityCommittedOtherSettingsFailed, validationError);

        var resolution = await ResolveAsync(operation);
        if (!Matches(operation, resolution))
            return Result(operation, RetentionSaveStatusV1.Unknown, validationError);
        if (resolution is RetentionCommitResultV1.NotCommitted notCommitted)
            return Result(operation, RetentionSaveStatusV1.NotCommitted, notCommitted.Reason.ToString());
        if (resolution is not RetentionCommitResultV1.Committed committed)
            return Result(operation, RetentionSaveStatusV1.Unknown, validationError);

        operation.Receipt = committed.Receipt;
        MarkCommitInvoked(operation, onCommitStarted);
        return Result(operation, RetentionSaveStatusV1.CapacityCommittedOtherSettingsFailed, validationError);
    }

    private static void MarkCommitInvoked(Operation operation, Action? onCommitStarted)
    {
        if (operation.CommitInvoked) return;
        operation.CommitInvoked = true;
        onCommitStarted?.Invoke();
    }

    private async Task<RetentionCommitResultV1?> ResolveAsync(Operation operation)
    {
        try
        {
            // Reuse an ignoring resolver until it really ends, and consume its eventual
            // receipt before opening another lookup. A timed-out outer wait owns no new opId.
            using var verification = new CancellationTokenSource(verificationTimeout);
            if (operation.Resolution is null)
            {
                operation.Resolution = store.ResolveAsync(operation.Request.OperationId,
                    operation.Request.Retention.DraftDigest, verification.Token);
                _ = ObserveAsync(operation.Resolution);
            }
            var result = await operation.Resolution.WaitAsync(verification.Token);
            if (result is not RetentionCommitResultV1.Committed || !Matches(operation, result))
                operation.Resolution = null;
            return result;
        }
        catch (Exception)
        {
            // Success can arrive after the timeout wins but before this continuation resumes.
            // Keep that result for the next attempt instead of dropping an available receipt.
            if (operation.Resolution is { IsFaulted: true } or { IsCanceled: true })
                operation.Resolution = null;
            return null;
        }
    }

    private async Task AbandonAsync(Operation operation)
    {
        try
        {
            using var cancellation = new CancellationTokenSource(verificationTimeout);
            var abandoned = store.AbandonAsync(operation.Request.OperationId,
                operation.Request.Retention.DraftDigest, cancellation.Token);
            try { await abandoned.WaitAsync(cancellation.Token); }
            finally { if (!abandoned.IsCompleted) _ = ObserveAsync(abandoned); }
        }
        catch (Exception)
        {
            // No commit was invoked. Persistent candidate cleanup belongs to the store.
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task; }
        catch (Exception) { }
    }

    private static bool Matches(Operation operation, RetentionCommitResultV1? result)
        => result is not null && result.OperationId == operation.Request.OperationId
            && result.DraftDigest == operation.Request.Retention.DraftDigest;

    private static RetentionSettingsSaveResultV1 Result(Operation operation, RetentionSaveStatusV1 status,
        string? error = null, bool canReviseOtherSettings = false)
        => new(operation.Request.OperationId, status, operation.Receipt, error, canReviseOtherSettings);

    private sealed class Operation(RetentionSettingsSaveRequestV1 request)
    {
        public RetentionSettingsSaveRequestV1 Request { get; set; } = request;
        public bool Started { get; set; }
        public bool CommitInvoked { get; set; }
        public bool Finished { get; set; }
        public int NextStage { get; set; }
        public RetentionCommitReceiptV1? Receipt { get; set; }
        public Task<RetentionCommitResultV1>? Resolution { get; set; }
        public RetentionSettingsSaveResultV1? Result { get; set; }
    }
}
