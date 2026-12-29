using System.Windows.Interop;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using ClipBar.Core.Models;

namespace ClipBar.App;

public partial class MainWindow
{
    private readonly SemaphoreSlim _pasteGate = new(1, 1);
    private CancellationTokenSource? _activePasteCancellation;
    private ShowFocus _showFocus;
    private long _clipMenuRequestVersion;
    private PinnedRowPress? _mouseActivationCandidate;
    private PinnedRowPress? _pinnedRowPress;

    internal Func<PasteWindowSnapshot> ReadPasteForeground { get; init; } = NativePasteEnvironment.SnapshotForeground;
    internal Func<IntPtr, object?> ReadPasteMouseSource { get; init; } = PointerInside.HistoryPressSource;
    internal Action<PasteOutcome, bool, PasteFailure>? PasteFeedback { get; init; }
    private const long MouseActivationTicketMilliseconds = 250;

    private readonly record struct ShowFocus(PasteTargetIdentity Target, long TargetRevision, uint ClipboardSequence,
        FocusedPasteResult Result);
    private sealed record PasteSource(PasteWindowSnapshot Origin, PasteTargetIdentity Target, long TargetRevision,
        uint ClipboardSequence, bool Automatic, bool ShowProofSelected, FocusedPasteResult Proof);
    private sealed record PinnedRowPress(PointerSelectionTarget Row, long IssuedAt, PasteTargetIdentity Target,
        long Generation, long ShowRequest, long TargetRevision, long HistoryEpoch, long PinRevision, uint ClipboardSequence,
        bool BoundToRoutedDown = false, Task<FocusedPasteResult>? FieldCapture = null);

    private bool HasCurrentPressPolicy(PinnedRowPress press)
        => press.PinRevision == _panelSession.PinRevision && CanFencePanelActivation;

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
        if (!PasteTarget.ShouldProbeFocusedField(target)) { Skipped(MainPasteTraceReason.Bypassed); return; }
        if (!_settings().PasteOnClick) { Skipped(MainPasteTraceReason.CopyOnly); return; }
        if (!IsCurrentPanelShow(generation, showRequest)) { Skipped(MainPasteTraceReason.ShowChanged); return; }

        var revision = _pasteTargets.Revision;
        var token = _panelSession.CancellationToken;
        var sequence = proof.ClipboardSequence;
        PasteFailure CheckRequest() => !IsCurrentPanelShow(generation, showRequest) || revision != _pasteTargets.Revision
            ? PasteFailure.SessionCancelled
            : sequence == 0 || sequence != proof.ClipboardSequence ? PasteFailure.ClipboardChanged : PasteFailure.None;
        var result = await proof.CaptureAsync(target, SelfProcessId, CheckRequest, token).ConfigureAwait(true);
        result = FocusedPasteProof.WithNativeFallback(target, result);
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
                generation, showRequest, revision, historyEpoch, _panelSession.PinRevision, ClipboardSequence: 0);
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
            || !IsCurrentPanelShow(press.Generation, press.ShowRequest) || !HasCurrentPressPolicy(press)
            || !ViewModel.CanInteractWithHistory
            || press.TargetRevision != _pasteTargets.Revision || press.HistoryEpoch != _historyEpoch
            || HistoryList.PointerInput.EligiblePressTarget(press.Row.Element) != press.Row
            || _pasteService.MainFocusedPaste is not { } proof
            || proof.ClipboardSequence != press.ClipboardSequence || proof.ForegroundWindow != press.Target.Window) return false;
        var origin = ReadPasteForeground();
        // MA_NOACTIVATE kept this exact external window foreground. A zero or unrelated
        // WM_ACTIVATE lParam cannot erase its gesture-bound evidence. Actual activation,
        // changed window identity or any request/session/clipboard change is NOT exempt.
        return origin.IsForeground && PasteTarget.IsSameWindow(press.Target, origin, SelfProcessId)
            && PasteTarget.IsSameWindow(press.Target, proof.SnapshotWindow(press.Target), SelfProcessId)
            && proof.ForegroundWindow == press.Target.Window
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
                || !IsCurrentPanelShow(candidate.Generation, candidate.ShowRequest) || !HasCurrentPressPolicy(candidate)
                || _pasteService.MainFocusedPaste is not { } proof) return;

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
            _pinnedRowPress = BindPinnedRowPress(candidate with { Target = target });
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
            revision, historyEpoch, _panelSession.PinRevision, ClipboardSequence: 0);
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
            || !IsCurrentPanelShow(generation, showRequest) || !HasCurrentPressPolicy(press)
            || revision != _pasteTargets.Revision || historyEpoch != _historyEpoch
            || !ReferenceEquals(HistoryList.PointerInput.PressedElement, row.Element)
            || HistoryList.PointerInput.EligiblePressTarget(row.Element) != row) return press;

        // This snapshot belongs only to the current press, including if its release cancels.
        _showFocus = default;
        return BindPinnedRowPress(press);
    }

    private PinnedRowPress BindPinnedRowPress(PinnedRowPress press)
    {
        var bound = press with { BoundToRoutedDown = true };
        if (press.Target == default || !PasteTarget.ShouldProbeFocusedField(press.Target)
            || _pasteService.MainFocusedPaste is not { } proof) return bound;
        PasteFailure Guard() => !IsCurrentPanelShow(press.Generation, press.ShowRequest) || !HasCurrentPressPolicy(press)
            || !ViewModel.CanInteractWithHistory || press.HistoryEpoch != _historyEpoch
            || press.Row.PublicationVersion != HistoryList.Display.PublicationVersion || press.TargetRevision != _pasteTargets.Revision
            ? PasteFailure.SessionCancelled
            : press.ClipboardSequence != proof.ClipboardSequence ? PasteFailure.ClipboardChanged : PasteFailure.None;
        return bound with { FieldCapture = proof.CaptureAsync(press.Target, SelfProcessId, Guard, _panelSession.CancellationToken) };
    }

    private PasteSource FreezePasteSource(bool automatic, PinnedRowPress? press = null, bool forMenu = false)
    {
        if (!automatic) return new(default, default, _pasteTargets.Revision, 0, false, false, default);
        var sequence = press?.ClipboardSequence ?? _pasteService.ClipboardSequence;
        var origin = ReadPasteForeground();
        var onPanel = origin.IsForeground && origin.Window == new WindowInteropHelper(this).Handle
            && origin.ProcessId == SelfProcessId;
        var target = press?.Target ?? (forMenu && !onPanel
            ? origin.IsForeground ? PasteTarget.Capture(origin, SelfProcessId) : default
            : _pasteTargets.FreezeForRequest(_panelSession, () => origin));
        var revision = _pasteTargets.Revision;
        var useShow = press is null && onPanel && target != default
            && _showFocus.Target == target && _showFocus.TargetRevision == revision;
        return new(origin, target, revision, useShow ? _showFocus.ClipboardSequence : sequence,
            true, useShow, useShow ? _showFocus.Result : default);
    }

    private static bool CancelsPasteWrite(PasteFailure failure) => failure is PasteFailure.ClipboardChanged
        or PasteFailure.SessionCancelled or PasteFailure.ForegroundChanged or PasteFailure.TargetChanged;

    private PasteFailure CheckPasteSource(PasteSource source, IntPtr expectedForeground, bool verifyNativeFocus)
    {
        if (!source.Automatic) return PasteFailure.None;
        if (CancelsPasteWrite(source.Proof.Failure)) return source.Proof.Failure;
        if (source.ClipboardSequence == 0 || source.ClipboardSequence != _pasteService.ClipboardSequence)
            return PasteFailure.ClipboardChanged;
        if (_pasteService.MainFocusedPaste is not { } proof) return PasteFailure.EnvironmentUnavailable;
        if (proof.ForegroundWindow != expectedForeground) return PasteFailure.ForegroundChanged;
        var target = source.Target;
        var current = target == default ? default : proof.SnapshotWindow(target);
        if (target != default && !PasteTarget.IsSameWindow(target, current, SelfProcessId)) return PasteFailure.TargetChanged;
        if (proof.ForegroundWindow != expectedForeground) return PasteFailure.ForegroundChanged;
        if (proof.ClipboardSequence != source.ClipboardSequence) return PasteFailure.ClipboardChanged;
        return verifyNativeFocus && target != default && target.Window == expectedForeground
            ? CheckNativeFocus(target, current) : PasteFailure.None;
    }

    private static PasteFailure CheckNativeFocus(PasteTargetIdentity target, PasteWindowSnapshot current)
    {
        if (!current.IsForeground) return PasteFailure.ForegroundChanged;
        if (target.Focus == current.Focus) return PasteFailure.None;
        return PasteTarget.HasVerifiedFocus(target with { Focus = current.Focus })
            ? PasteFailure.FocusChanged : PasteFailure.FocusUnavailable;
    }

    private (Action Dispatch, Func<Action> Prepare) BindPlainTextPaste(
        ClipItem model, bool automatic, bool fromKeyboard, Func<bool> isCurrent)
    {
        var publication = HistoryList.Display.PublicationVersion;
        var source = FreezePasteSource(automatic, forMenu: true);
        bool Current() => isCurrent() && publication == HistoryList.Display.PublicationVersion
            && source.TargetRevision == _pasteTargets.Revision && automatic == _settings().PasteOnClick;
        PasteFailure Guard(bool verifyNativeFocus) => Current()
            ? CheckPasteSource(source, source.Origin.Window, verifyNativeFocus) : PasteFailure.SessionCancelled;
        Task<FocusedPasteResult>? capture = null;
        if (!fromKeyboard && source.Target != default && source.Target.Window == source.Origin.Window
            && PasteTarget.ShouldProbeFocusedField(source.Target) && _pasteService.MainFocusedPaste is { } proof)
            capture = proof.CaptureAsync(source.Target, SelfProcessId, () => Guard(true), _panelSession.CancellationToken);

        PasteSource? clicked = null;
        void Dispatch()
        {
            if (clicked is not { } frozen) return;
            clicked = null;
            if (Current()) _ = PasteItemCore(model, plainTextOnly: true, menuSource: frozen);
        }

        Action Prepare()
        {
            var result = source.Proof;
            if (capture is not null)
            {
                result = capture.IsCompletedSuccessfully
                    ? FocusedPasteProof.WithNativeFallback(source.Target, capture.Result)
                    : FocusedPasteResult.Refused(PasteFailure.FocusProbeUnavailable);
            }
            var failure = fromKeyboard ? PasteFailure.None : Guard(result.Failure == PasteFailure.None);
            if (failure != PasteFailure.None) result = FocusedPasteResult.Refused(failure);
            clicked = source with { Proof = result };
            return Dispatch;
        }
        return (Dispatch, Prepare);
    }

    private async void PasteItem(ClipItem item) => await PasteItemCore(item, plainTextOnly: false);

    private async Task PasteItemCore(ClipItem item, bool plainTextOnly, PinnedRowPress? press = null, PasteSource? menuSource = null)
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
        var traceTargetBefore = _pasteTargets.Freeze().Window != IntPtr.Zero;
        var traceRevisionBefore = _pasteTargets.Revision;
        var source = menuSource ?? FreezePasteSource(_settings().PasteOnClick, press);
        var origin = source.Origin;
        var target = source.Target;
        var targetRevision = source.TargetRevision;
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
        var automaticPaste = source.Automatic;
        var proof = _pasteService.MainFocusedPaste;
        var showProofSelected = source.ShowProofSelected;
        var showProof = source.Proof;
        var hasPressTarget = press is not null && target != default;
        var expectedForeground = hasPressTarget ? target.Window : origin.Window;
        var menuVersion = _clipMenuRequestVersion;
        bool IsRequestCurrent() => !_isClosed && !_allowClose && _panelSession.IsOpen
            && generation == _panelSession.Generation && showRequest == _panelShowRequestVersion
            && targetRevision == _pasteTargets.Revision && !cancellationToken.IsCancellationRequested
            && (press is null || HasCurrentPressPolicy(press))
            && (menuSource is null || menuVersion == _clipMenuRequestVersion)
            && historyEpoch == _historyEpoch && publication == HistoryList.Display.PublicationVersion
            && ViewModel.CanInteractWithHistory && ReferenceEquals(ViewModel.FindCurrentItem(item.Id), row)
            && ReferenceEquals(row.Model, item);
        if (!IsRequestCurrent()) return;
        if (press is not null && (proof is null || !automaticPaste
            || (hasPressTarget && (!origin.IsForeground || !PasteTarget.IsSameWindow(target, origin, SelfProcessId)))
            || press.Generation != generation || press.ShowRequest != showRequest || press.Target != target
            || !ReferenceEquals(press.Row.Row, row) || press.Row.PublicationVersion != publication
            || press.TargetRevision != targetRevision || press.HistoryEpoch != historyEpoch)) return;

        var recheckPressField = hasPressTarget && PasteTarget.ShouldProbeFocusedField(target);
        if (recheckPressField)
            showProof = press!.FieldCapture is { IsCompletedSuccessfully: true } capture
                ? FocusedPasteProof.WithNativeFallback(target, capture.Result)
                : FocusedPasteResult.Refused(PasteFailure.FocusProbeUnavailable);
        var sendRefusal = showProof.Failure;
        if (hasPressTarget && sendRefusal == PasteFailure.None)
            sendRefusal = CheckNativeFocus(target, origin);

        PasteFailure CheckRequest() => IsRequestCurrent()
            ? CheckPasteSource(source, expectedForeground, verifyNativeFocus: !showProofSelected && sendRefusal == PasteFailure.None)
            : PasteFailure.SessionCancelled;
        PasteFailure CheckWrite()
        {
            var failure = CheckRequest();
            if (failure is not (PasteFailure.FocusChanged or PasteFailure.FocusUnavailable)) return failure;
            sendRefusal = failure;
            return PasteFailure.None;
        }
        bool AbortBeforeWrite(PasteFailure failure)
        {
            if (failure == PasteFailure.None) return false;
            if ((press is null || failure == PasteFailure.ClipboardChanged) && IsRequestCurrent())
                ReportPasteOutcome(PasteOutcome.Cancelled, automaticPaste, failure);
            return true;
        }

        if (AbortBeforeWrite(CheckWrite())) return;

        using var scope = SuppressAutoHide(restoreOwnerFocus: false);
        CancellationTokenSource? requestCancellation = null;
        var entered = false;
        var refusal = PasteFailure.None;
        var traceCompletion = MainPasteTraceReason.Aborted;
        try
        {
            if (recheckPressField)
            {
                if (sendRefusal == PasteFailure.None)
                {
                    var pressed = target with { FocusedField = showProof.Field, NativeFallbackAuthorized = showProof.Field is null };
                    var released = await proof!.CaptureAsync(target, SelfProcessId, CheckRequest, cancellationToken).ConfigureAwait(true);
                    sendRefusal = PasteTarget.MatchFieldProof(pressed, released);
                }
                if (AbortBeforeWrite(CheckWrite())) return;
                if (CancelsPasteWrite(sendRefusal))
                {
                    AbortBeforeWrite(sendRefusal);
                    return;
                }
            }
            if (sendRefusal != showProof.Failure) showProof = FocusedPasteResult.Refused(sendRefusal);
            if (showProof.Field is { } field) target = target with { FocusedField = field };
            else if (showProof is { Failure: PasteFailure.None, Rejection: FocusedPasteRejection.FocusedElementUnavailable })
                target = target with { NativeFallbackAuthorized = true };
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
            if (AbortBeforeWrite(CheckWrite())) return;

            AppLog.Write($"Paste request: automatic={automaticPaste}, plainText={plainTextOnly}, "
                + $"pinned={IsPanelPinned}, session={generation}");

            // Hiding invalidates the visible history snapshot. Finish the guarded write
            // first, even for an intentional copy or an unverified paste target.
            requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activePasteCancellation = requestCancellation;
            var (outcome, writtenSequence) = await _pasteService.PasteMainAsync(
                item, target, automaticPaste, panel, SelfProcessId, plainTextOnly, requestCancellation.Token,
                generation, IsRequestCurrent, CheckWrite, () => sendRefusal,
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
                if (showProofSelected && IsPanelPinned && outcome is PasteOutcome.CopiedOnly or PasteOutcome.Pasted
                    && writtenSequence != 0 && _showFocus.Target == source.Target && _showFocus.TargetRevision == targetRevision
                    && _showFocus.ClipboardSequence == source.ClipboardSequence)
                    _showFocus = _showFocus with { ClipboardSequence = writtenSequence };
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

    private void ReportPasteOutcome(PasteOutcome outcome, bool automaticPaste, PasteFailure reason)
    {
        if (PasteFeedback is { } feedback)
        {
            feedback(outcome, automaticPaste, reason);
            return;
        }
        FluentMessageWindow.ToastPasteOutcome(outcome, automaticPaste, reason, owner: this);
    }
}
