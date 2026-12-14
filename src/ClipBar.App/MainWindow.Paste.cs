using System.Windows.Interop;
using ClipBar.App.Localization;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using ClipBar.Core.Models;
using Wpf.Ui.Controls;

namespace ClipBar.App;

public partial class MainWindow
{
    private readonly SemaphoreSlim _pasteGate = new(1, 1);
    private CancellationTokenSource? _activePasteCancellation;
    private ShowFocus _showFocus;
    private PinnedRowPress? _mouseActivationCandidate;
    private PinnedRowPress? _pinnedRowPress;

    internal Func<PasteWindowSnapshot> ReadPasteForeground { get; init; } = NativePasteEnvironment.SnapshotForeground;
    internal Func<IntPtr, object?> ReadPasteMouseSource { get; init; } = PointerInside.HistoryPressSource;
    internal Action<PasteOutcome, bool, PasteFailure>? PasteFeedback { get; init; }
    private const long MouseActivationTicketMilliseconds = 250;

    private readonly record struct ShowFocus(PasteTargetIdentity Target, long TargetRevision, uint ClipboardSequence,
        FocusedPasteResult Result);
    private sealed record PinnedRowPress(PointerSelectionTarget Row, long IssuedAt, PasteTargetIdentity Target,
        long Generation, long ShowRequest, long TargetRevision, long HistoryEpoch, uint ClipboardSequence,
        bool BoundToRoutedDown = false);

    internal async Task CapturePanelShowFocusAsync(PasteWindowSnapshot origin, long generation, long showRequest)
    {
        var proof = _pasteService.MainFocusedPaste;
        var target = PasteTarget.Capture(origin, SelfProcessId);
        void Skipped(MainPasteTraceReason reason) => TraceMainPaste(new()
        {
            Stage = MainPasteTraceStage.ShowFocusCapture, Reason = reason,
            Source = MainPasteTraceSource.ShowOrigin, ProofDisposition = MainPasteTraceProofDisposition.Skipped,
        }, showRequest);
        // Preserve the original short-circuit order; recording these exits performs no new reads.
        if (proof is null) { Skipped(MainPasteTraceReason.ProofUnavailable); return; }
        if (!origin.IsForeground) { Skipped(MainPasteTraceReason.OriginNotForeground); return; }
        if (target == default) { Skipped(MainPasteTraceReason.NoTarget); return; }
        if (PasteTarget.HasVerifiedFocus(target)) { Skipped(MainPasteTraceReason.Bypassed); return; }
        if (!_settings().PasteOnClick) { Skipped(MainPasteTraceReason.CopyOnly); return; }
        if (!IsCurrentPanelShow(generation, showRequest)) { Skipped(MainPasteTraceReason.ShowChanged); return; }

        var revision = _pasteTargets.Revision;
        var token = _panelSession.CancellationToken;
        var sequence = proof.ClipboardSequence;
        PasteFailure CheckRequest() => !IsCurrentPanelShow(generation, showRequest) || revision != _pasteTargets.Revision
            ? PasteFailure.SessionCancelled
            : sequence == 0 || sequence != proof.ClipboardSequence ? PasteFailure.ClipboardChanged : PasteFailure.None;
        var result = await proof.CaptureAsync(target, SelfProcessId, CheckRequest, token).ConfigureAwait(true);
        var accepted = IsCurrentPanelShow(generation, showRequest) && revision == _pasteTargets.Revision;
        if (accepted) _showFocus = new(target, revision, sequence, result);
        TraceMainPaste(new()
        {
            Stage = MainPasteTraceStage.ShowFocusCapture, Reason = MainPasteTraceReason.Observed,
            Source = MainPasteTraceSource.ShowOrigin, ProofFailure = result.Failure, FieldPresent = result.Field is not null,
            ProofDisposition = accepted ? MainPasteTraceProofDisposition.Accepted : MainPasteTraceProofDisposition.Discarded,
        }, showRequest);
    }

    private void FencePanelShowFocus()
    {
        if (_showFocus.Result.Field is not { } field || _pasteService.MainFocusedPaste is not { } proof)
        {
            TraceMainPaste(new()
            {
                Stage = MainPasteTraceStage.ShowFocusFence, Reason = MainPasteTraceReason.Observed,
                Source = MainPasteTraceSource.ShowOrigin, ProofDisposition = MainPasteTraceProofDisposition.Skipped,
                ProofFailure = _showFocus.Result.Failure, FieldPresent = _showFocus.Result.Field is not null,
            });
            return;
        }
        var failure = _showFocus.TargetRevision != _pasteTargets.Revision ? PasteFailure.TargetChanged
            : proof.ClipboardSequence != _showFocus.ClipboardSequence ? PasteFailure.ClipboardChanged
            : proof.CheckLiveField(_showFocus.Target, SelfProcessId, field);
        if (failure != PasteFailure.None) _showFocus = _showFocus with { Result = FocusedPasteResult.Refused(failure) };
        TraceMainPaste(new()
        {
            Stage = MainPasteTraceStage.ShowFocusFence, Reason = MainPasteTraceReason.Observed,
            Source = MainPasteTraceSource.ShowOrigin, ProofFailure = failure, FieldPresent = _showFocus.Result.Field is not null,
            ProofDisposition = failure == PasteFailure.None ? MainPasteTraceProofDisposition.Retained : MainPasteTraceProofDisposition.Invalidated,
        });
    }

    /// <summary>A client row-body left down may keep the pinned panel inactive, never submit paste.</summary>
    private bool ObservePanelMouseActivation(IntPtr hwnd, IntPtr topLevel, IntPtr nativeHit)
    {
        var showRequest = _panelShowRequestVersion;
        var trace = new MainPasteTraceEvent
        {
            Stage = MainPasteTraceStage.MouseActivate, Reason = MainPasteTraceReason.Observed,
            Input = ((nativeHit.ToInt64() >> 16) & 0xFFFF) switch
            {
                0x0201 => MainPasteTraceInput.LeftDown, 0x0204 => MainPasteTraceInput.RightDown, _ => MainPasteTraceInput.Other,
            },
            ClientHit = (nativeHit.ToInt64() & 0xFFFF) == 1,
            TopLevelMatches = hwnd != IntPtr.Zero && hwnd == topLevel,
            TargetBefore = _pasteTargets.Freeze().Window != IntPtr.Zero, RevisionBefore = _pasteTargets.Revision,
            ShowCompleted = _panelSession.HasCompletedShow, Pinned = IsPanelPinned,
        };
        var keepInactive = false;
        bool Refuse(MainPasteTraceReason reason)
        {
            trace = trace with { Reason = reason };
            return keepInactive;
        }
        try
        {
            _mouseActivationCandidate = null;
            var generation = _panelSession.Generation;
            var historyEpoch = _historyEpoch;
            if (!IsCurrentPanelSession(generation)) return Refuse(MainPasteTraceReason.SessionUnavailable);
            if (!_panelSession.HasCompletedShow) return Refuse(MainPasteTraceReason.ShowIncomplete);
            var origin = ReadPasteForeground();
            trace = trace with { Origin = ClassifyTraceOrigin(origin), Foreground = origin.IsForeground };
            _pasteTargets.ObserveBeforePanelActivation(_panelSession, () => origin);
            var revision = _pasteTargets.Revision;
            if (origin.ProcessId != SelfProcessId) _showFocus = default;

            const long ClientLeftDown = (0x0201L << 16) | 1; // WM_LBUTTONDOWN / HTCLIENT
            if (hwnd == IntPtr.Zero || hwnd != topLevel) return Refuse(MainPasteTraceReason.WrongTopLevel);
            if ((nativeHit.ToInt64() & 0xFFFFFFFFL) != ClientLeftDown) return Refuse(MainPasteTraceReason.NotClientLeftDown);
            if (!IsPanelPinned) return Refuse(MainPasteTraceReason.Unpinned);
            if (!ViewModel.CanInteractWithHistory) return Refuse(MainPasteTraceReason.HistoryUnavailable);
            if (!_settings().PasteOnClick) return Refuse(MainPasteTraceReason.CopyOnly);
            if (HistoryList.PointerInput.EligiblePressTarget(ReadPasteMouseSource(hwnd)) is not { } row)
                return Refuse(MainPasteTraceReason.RowIneligible);

            // Row hit determines activation. An unissued candidate (sequence zero) still
            // keeps this gesture from capturing a different target at routed Down or Up.
            keepInactive = true;
            var candidate = new PinnedRowPress(row, Environment.TickCount64, default,
                generation, showRequest, revision, historyEpoch, ClipboardSequence: 0);
            _mouseActivationCandidate = candidate;
            if (_pasteService.MainFocusedPaste is not { } proof) return Refuse(MainPasteTraceReason.ProofUnavailable);
            var foregroundMissing = origin.Window == IntPtr.Zero;
            if (!origin.IsForeground && !foregroundMissing) return Refuse(MainPasteTraceReason.OriginNotForeground);
            var target = PasteTarget.Capture(origin, SelfProcessId);
            trace = trace with { NativeFocus = PasteTarget.HasVerifiedFocus(target) };
            if (target == default && !foregroundMissing) return Refuse(MainPasteTraceReason.NoTarget);
            var sequence = proof.ClipboardSequence;
            if (sequence == 0) return Refuse(MainPasteTraceReason.SequenceUnavailable);
            if (!foregroundMissing && proof.ForegroundWindow != target.Window) return Refuse(MainPasteTraceReason.ForegroundChanged);
            if (!IsCurrentPanelShow(generation, showRequest)) return Refuse(MainPasteTraceReason.ShowChanged);
            if (!IsPanelPinned) return Refuse(MainPasteTraceReason.Unpinned);
            if (!_panelSession.HasCompletedShow) return Refuse(MainPasteTraceReason.ShowIncomplete);
            if (revision != _pasteTargets.Revision) return Refuse(MainPasteTraceReason.RevisionChanged);
            if (historyEpoch != _historyEpoch) return Refuse(MainPasteTraceReason.HistoryChanged);

            // Only cheap metadata in WndProc. Routed Down must claim the exact press, and only
            // its valid same-row routed Up can start bounded UIA and a clipboard transaction.
            _mouseActivationCandidate = candidate with { Target = target, ClipboardSequence = sequence };
            trace = trace with { Reason = MainPasteTraceReason.TicketIssued, Ticket = true };
            return true;
        }
        finally
        {
            if (trace.TopLevelMatches && showRequest == _panelShowRequestVersion)
                SetPanelNoActivate(keepInactive);
            TraceMainPaste(trace with
            {
                TargetAfter = _pasteTargets.Freeze().Window != IntPtr.Zero, RevisionAfter = _pasteTargets.Revision,
            }, showRequest);
        }
    }

    private bool HasLiveNonActivatingRowPress()
    {
        var press = _pinnedRowPress is { BoundToRoutedDown: true } bound ? bound : _mouseActivationCandidate;
        if (press is null || press.Target == default || (!press.BoundToRoutedDown
                && Environment.TickCount64 - press.IssuedAt > MouseActivationTicketMilliseconds)
            || !IsCurrentPanelShow(press.Generation, press.ShowRequest) || !_panelSession.HasCompletedShow
            || !IsPanelPinned || !_settings().PasteOnClick || !ViewModel.CanInteractWithHistory
            || press.TargetRevision != _pasteTargets.Revision || press.HistoryEpoch != _historyEpoch
            || HistoryList.PointerInput.EligiblePressTarget(press.Row.Element) != press.Row
            || _pasteService.MainFocusedPaste is not { } proof
            || proof.ClipboardSequence != press.ClipboardSequence || proof.ForegroundWindow != press.Target.Window) return false;
        var origin = ReadPasteForeground();
        // MA_NOACTIVATE kept this exact external window foreground. A zero or unrelated
        // WM_ACTIVATE lParam cannot erase its gesture-bound evidence. Actual activation,
        // changed window identity or any request/session/clipboard change is NOT exempt.
        return origin.IsForeground && PasteTarget.IsSameWindow(press.Target, origin, SelfProcessId)
            && proof.IsWindowCurrent(press.Target, SelfProcessId) && proof.ForegroundWindow == press.Target.Window
            && press.TargetRevision == _pasteTargets.Revision;
    }

    private void ObserveRoutedRowPress(PointerSelectionTarget row)
    {
        var candidate = _mouseActivationCandidate;
        _mouseActivationCandidate = null;
        // Keep a rejected ticket until release as well. This non-activating gesture must
        // never fall through to ordinary copy/paste if its target or clipboard changed.
        _pinnedRowPress = candidate;
        try
        {
            if (candidate is null)
            {
                _pinnedRowPress = CaptureRoutedRowPress(row);
                return;
            }

            // A sent WM_MOUSEACTIVATE does not share the queued WPF Down's timestamp.
            if (candidate.ClipboardSequence == 0 || candidate.Row != row || candidate.HistoryEpoch != _historyEpoch
                || Environment.TickCount64 - candidate.IssuedAt > MouseActivationTicketMilliseconds
                || !IsCurrentPanelShow(candidate.Generation, candidate.ShowRequest) || !IsPanelPinned
                || !_settings().PasteOnClick || _pasteService.MainFocusedPaste is not { } proof) return;

            var target = candidate.Target;
            if (target == default)
            {
                // With no native snapshot, the validated Down is the last chance to bind a target.
                var origin = ReadPasteForeground();
                if (origin.IsForeground) target = PasteTarget.Capture(origin, SelfProcessId);
            }
            if (candidate.TargetRevision != _pasteTargets.Revision
                || proof.ClipboardSequence != candidate.ClipboardSequence
                || (target != default && proof.ForegroundWindow != target.Window)) return;
            _pinnedRowPress = candidate with { Target = target, BoundToRoutedDown = true };
        }
        finally
        {
            var press = _pinnedRowPress;
            TraceMainPaste(new()
            {
                Stage = MainPasteTraceStage.RowPress,
                Reason = press is null ? MainPasteTraceReason.NoTicket
                    : press.BoundToRoutedDown ? MainPasteTraceReason.TicketBound : MainPasteTraceReason.TicketRejected,
                Ticket = press is not null, Bound = press?.BoundToRoutedDown == true,
                TargetAfter = _pasteTargets.Freeze().Window != IntPtr.Zero, RevisionAfter = _pasteTargets.Revision,
            });
        }
    }

    private PinnedRowPress? CaptureRoutedRowPress(PointerSelectionTarget row)
    {
        if (!CanFencePanelActivation || !ViewModel.CanInteractWithHistory) return null;
        var generation = _panelSession.Generation;
        var showRequest = _panelShowRequestVersion;
        var revision = _pasteTargets.Revision;
        var historyEpoch = _historyEpoch;
        var press = new PinnedRowPress(row, Environment.TickCount64, default, generation, showRequest,
            revision, historyEpoch, ClipboardSequence: 0);
        var protectedPress = IsHistoryFocusSuppressed;
        if (!IsCurrentPanelShow(generation, showRequest) || _pasteService.MainFocusedPaste is not { } proof)
            return protectedPress ? press : null;

        // Routed Down can arrive without WM_MOUSEACTIVATE. Freeze its exact editor, or
        // its lack of one when the background style already made the gesture non-activating.
        var origin = ReadPasteForeground();
        var target = origin.IsForeground ? PasteTarget.Capture(origin, SelfProcessId) : default;
        if (target == default && !protectedPress) return null;
        var sequence = proof.ClipboardSequence;
        press = press with { Target = target, ClipboardSequence = sequence };
        if (sequence == 0 || (target != default && proof.ForegroundWindow != target.Window)
            || !IsCurrentPanelShow(generation, showRequest) || !CanFencePanelActivation
            || revision != _pasteTargets.Revision || historyEpoch != _historyEpoch
            || !ReferenceEquals(HistoryList.PointerInput.PressedElement, row.Element)
            || HistoryList.PointerInput.EligiblePressTarget(row.Element) != row) return press;

        // This snapshot belongs only to the current press, including if its release cancels.
        _showFocus = default;
        return press with { BoundToRoutedDown = true };
    }

    private async void PasteItem(ClipItem item) => await PasteItemCore(item, plainTextOnly: false);

    private async Task PasteItemCore(ClipItem item, bool plainTextOnly, PinnedRowPress? press = null)
    {
        if (press is { BoundToRoutedDown: false } || !_panelSession.IsOpen || _allowClose || !ViewModel.CanInteractWithHistory
            || ViewModel.FindCurrentItem(item.Id) is not { } row || !ReferenceEquals(row.Model, item)) return;

        // Freeze the actual row, session, show and source before capture or either queue. A
        // queued or resumed request is never permitted to capture a different foreground.
        var generation = _panelSession.Generation;
        var showRequest = _panelShowRequestVersion;
        var historyEpoch = _historyEpoch;
        var publication = HistoryList.Display.PublicationVersion;
        var cancellationToken = _panelSession.CancellationToken;
        var panel = new WindowInteropHelper(this).Handle;
        var origin = ReadPasteForeground();
        // The non-activating gesture owns its original native focus snapshot. Recapturing
        // here could silently replace its field while the same top-level editor stayed live.
        var traceTargetBefore = _pasteTargets.Freeze().Window != IntPtr.Zero;
        var traceRevisionBefore = _pasteTargets.Revision;
        var target = press?.Target ?? _pasteTargets.FreezeForRequest(_panelSession, () => origin);
        var targetRevision = _pasteTargets.Revision;
        TraceMainPaste(new()
        {
            Stage = MainPasteTraceStage.RequestFreeze,
            Reason = target.Window == IntPtr.Zero ? MainPasteTraceReason.NoTarget : MainPasteTraceReason.Observed,
            Origin = ClassifyTraceOrigin(origin), Foreground = origin.IsForeground,
            TargetBefore = traceTargetBefore, TargetAfter = target.Window != IntPtr.Zero,
            NativeFocus = PasteTarget.HasVerifiedFocus(target), RevisionBefore = traceRevisionBefore, RevisionAfter = targetRevision,
            Source = press is null ? MainPasteTraceSource.Tracker : MainPasteTraceSource.RowTicket,
            Ticket = press is not null, Bound = press?.BoundToRoutedDown == true,
        }, showRequest);
        var automaticPaste = _settings().PasteOnClick;
        var proof = _pasteService.MainFocusedPaste;
        var showProofSelected = press is null && automaticPaste && origin.IsForeground && origin.Window == panel
            && _showFocus.Target == target && _showFocus.TargetRevision == targetRevision;
        var showProof = showProofSelected ? _showFocus.Result : default;
        var hasPressTarget = press is not null && target != default;
        var requiresForeground = hasPressTarget || showProof.Field is not null;
        var sequence = press?.ClipboardSequence ?? (requiresForeground ? proof!.ClipboardSequence : 0);
        var expectedForeground = press?.Target.Window ?? panel;
        bool IsRequestCurrent() => !_isClosed && !_allowClose && _panelSession.IsOpen
            && generation == _panelSession.Generation && showRequest == _panelShowRequestVersion
            && targetRevision == _pasteTargets.Revision && !cancellationToken.IsCancellationRequested
            && historyEpoch == _historyEpoch && publication == HistoryList.Display.PublicationVersion
            && ViewModel.CanInteractWithHistory && ReferenceEquals(ViewModel.FindCurrentItem(item.Id), row)
            && ReferenceEquals(row.Model, item);
        PasteFailure CheckWrite()
        {
            if (!IsRequestCurrent()) return PasteFailure.SessionCancelled;
            if (press is null && !requiresForeground) return PasteFailure.None;
            if (sequence == 0 || proof!.ClipboardSequence != sequence) return PasteFailure.ClipboardChanged;
            if (!requiresForeground) return PasteFailure.None;
            if (proof.ForegroundWindow != expectedForeground) return PasteFailure.ForegroundChanged;
            if (!proof.IsWindowCurrent(target, SelfProcessId)) return PasteFailure.TargetChanged;
            return proof.ForegroundWindow == expectedForeground ? PasteFailure.None : PasteFailure.ForegroundChanged;
        }

        if (!IsRequestCurrent()) return;
        if (press is not null && (proof is null || !automaticPaste || !IsPanelPinned
            || (hasPressTarget && !origin.IsForeground) || press.Generation != generation || press.ShowRequest != showRequest || press.Target != target
            || !ReferenceEquals(press.Row.Row, row) || press.Row.PublicationVersion != publication
            || press.TargetRevision != targetRevision || press.HistoryEpoch != historyEpoch
            || CheckWrite() != PasteFailure.None)) return;

        using var scope = SuppressAutoHide(restoreOwnerFocus: false);
        CancellationTokenSource? requestCancellation = null;
        var entered = false;
        var refusal = PasteFailure.None;
        var traceCompletion = MainPasteTraceReason.Aborted;
        try
        {
            // Native fields stay bound to their original snapshot. Virtual field proof runs
            // after routed release, before either queue, while the same root stays foreground.
            if (hasPressTarget && !PasteTarget.HasVerifiedFocus(target))
            {
                showProof = await proof!.CaptureAsync(target, SelfProcessId, CheckWrite, cancellationToken).ConfigureAwait(true);
                if (CheckWrite() != PasteFailure.None || showProof.Failure is PasteFailure.ClipboardChanged
                    or PasteFailure.ForegroundChanged or PasteFailure.SessionCancelled or PasteFailure.TargetChanged) return;
            }
            if (showProof.Field is { } field) target = target with { FocusedField = field };
            refusal = showProof.Failure;
            // The disposition describes what Main supplied, not which downstream guard failed.
            var proofDisposition = refusal != PasteFailure.None ? MainPasteTraceProofDisposition.InheritedRefusal
                : target.FocusedField is not null ? MainPasteTraceProofDisposition.AttachedField : MainPasteTraceProofDisposition.None;
            TraceMainPaste(new()
            {
                Stage = MainPasteTraceStage.RequestProof, Reason = MainPasteTraceReason.Observed,
                ProofDisposition = proofDisposition, ProofFailure = refusal, FieldPresent = showProof.Field is not null,
                FieldAttached = target.FocusedField is not null, ShowProofSelected = showProofSelected,
            }, showRequest);

            await _pasteGate.WaitAsync(cancellationToken).ConfigureAwait(true);
            entered = true;
            if (CheckWrite() != PasteFailure.None) return;

            AppLog.Write($"Paste request: automatic={automaticPaste}, plainText={plainTextOnly}, "
                + $"pinned={IsPanelPinned}, session={generation}");

            // Hiding invalidates the visible history snapshot. Finish the guarded write
            // first, even for an intentional copy or an unverified paste target.
            requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activePasteCancellation = requestCancellation;
            var outcome = await _pasteService.PasteMainAsync(
                item, target, automaticPaste, panel, SelfProcessId, plainTextOnly, requestCancellation.Token,
                generation, IsRequestCurrent, CheckWrite, refusal,
                entry =>
                {
                    refusal = entry.Reason;
                    AppLog.Write($"Paste stage: session={entry.SessionGeneration}, stage={entry.Stage}, "
                        + $"reason={entry.Reason}, elapsedMs={entry.ElapsedMilliseconds}, "
                        + $"inputs={entry.InsertedInputs}, nativeError={entry.NativeError}");
                }).ConfigureAwait(true);
            traceCompletion = outcome switch
            {
                PasteOutcome.Pasted => MainPasteTraceReason.Pasted,
                PasteOutcome.CopiedOnly => MainPasteTraceReason.CopiedOnly,
                PasteOutcome.CopyFailed => MainPasteTraceReason.CopyFailed,
                _ => MainPasteTraceReason.Cancelled,
            };
            TraceMainPaste(new()
            {
                Stage = MainPasteTraceStage.ServiceReturn, Reason = traceCompletion,
                ProofDisposition = proofDisposition, ProofFailure = refusal, FieldPresent = showProof.Field is not null,
                FieldAttached = target.FocusedField is not null, ShowProofSelected = showProofSelected,
            }, showRequest);
            AppLog.Write($"Paste result: {outcome}, session={generation}");
            if (IsRequestCurrent())
            {
                if (outcome != PasteOutcome.Cancelled) RequestPanelHide(PanelHideReason.Paste);
                ReportPasteOutcome(outcome, automaticPaste, refusal);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            || requestCancellation?.IsCancellationRequested == true)
        {
            // Esc/Close/Settings/Exit or a superseding show is an intentional cancellation.
            traceCompletion = MainPasteTraceReason.Cancelled;
        }
        catch (Exception ex)
        {
            traceCompletion = MainPasteTraceReason.Faulted;
            // Exception messages may embed clipboard paths or editor data; metadata only.
            AppLog.Write($"Paste exception: type={ex.GetType().Name}, session={generation}");
            if (IsRequestCurrent()) ReportPasteOutcome(PasteOutcome.CopyFailed, automaticPaste, PasteFailure.CopyFailed);
        }
        finally
        {
            if (requestCancellation is not null)
            {
                _activePasteCancellation = null;
                requestCancellation.Dispose();
            }
            if (IsRequestCurrent() && _panelSession.IsOpen && IsVisible) HistoryList.SelectedRow = null;
            if (entered) _pasteGate.Release();
            TraceMainPaste(new()
            {
                Stage = MainPasteTraceStage.PasteCompleted, Reason = traceCompletion,
                TargetAfter = target.Window != IntPtr.Zero, RevisionAfter = _pasteTargets.Revision,
            }, showRequest);
            FlushMainPasteTrace();
            // No delayed ForceForeground: finishing paste is not an invitation to steal focus.
        }
    }

    internal static string CopyOnlyMessageKey(PasteFailure reason) => reason switch
    {
        PasteFailure.FocusUnavailable or PasteFailure.FocusChanged => "Panel.CopiedOnly.Focus",
        PasteFailure.FocusProbeUnavailable or PasteFailure.EnvironmentUnavailable => "Panel.CopiedOnly.FocusProbe",
        PasteFailure.TargetChanged or PasteFailure.ForegroundChanged or PasteFailure.ForegroundDenied => "Panel.CopiedOnly.Window",
        PasteFailure.PermissionDenied or PasteFailure.PermissionUnknown => "Panel.CopiedOnly.Permission",
        PasteFailure.KeysTimeout => "Panel.CopiedOnly.Keys",
        PasteFailure.SendFailed or PasteFailure.SendPartial => "Panel.CopiedOnly.Input",
        _ => "Panel.CopiedOnlyMessage",
    };

    private void ReportPasteOutcome(PasteOutcome outcome, bool automaticPaste, PasteFailure reason)
    {
        if (PasteFeedback is { } feedback)
        {
            feedback(outcome, automaticPaste, reason);
            return;
        }
        switch (outcome)
        {
            case PasteOutcome.CopyFailed:
                FluentMessageWindow.Toast(L.Get("Panel.CopyFailedMessage"),
                    SymbolRegular.Warning24, L.Get("Panel.CopyFailedTitle"), owner: this);
                break;
            case PasteOutcome.Cancelled:
                FluentMessageWindow.Toast(L.Get("Panel.PasteCancelledMessage"),
                    SymbolRegular.Warning24, L.Get("Panel.PasteCancelledTitle"), owner: this);
                break;
            case PasteOutcome.CopiedOnly when automaticPaste:
                FluentMessageWindow.Toast(L.Get(CopyOnlyMessageKey(reason)),
                    SymbolRegular.Info24, L.Get("Panel.CopiedTitle"), owner: this);
                break;
        }
    }
}
