using System.Windows;
using System.Windows.Input;
using ClipBar.App.Platform;
using ClipBar.App.Services;

namespace ClipBar.App;

internal enum MainPasteTraceStage
{
    ShowStarted, MouseActivate, Activate, RoutedDown, RoutedUp, RowPress, RowRelease,
    RowCancelled, RequestFreeze, PasteCompleted, Lifecycle,
    ShowFocusCapture, ShowFocusFence, RequestProof, ServiceReturn,
}

internal enum MainPasteTraceReason
{
    Observed, SessionUnavailable, ShowIncomplete, WrongTopLevel, NotClientLeftDown, Unpinned,
    HistoryUnavailable, CopyOnly, ProofUnavailable, OriginNotForeground, NoTarget, RowIneligible,
    SequenceUnavailable, ForegroundChanged, ShowChanged, RevisionChanged, TicketIssued, NoTicket,
    TicketRejected, TicketBound, OrdinaryRoute, TicketRoute, RowMismatch, HistoryChanged, Bypassed,
    Cancelled, Pasted, CopiedOnly, CopyFailed, Aborted, Faulted, Hide, Stop,
}

internal enum MainPasteTraceOrigin { NotRead, Absent, Self, Shell, Rejected, ExternalNative, ExternalNoNativeFocus }
internal enum MainPasteTraceInput { NotRead, LeftDown, RightDown, Other }
internal enum MainPasteTraceActivation { NotRead, Inactive, Active, ClickActive, Other }
internal enum MainPasteTraceSource { None, ShowOrigin, Tracker, RowTicket }
internal enum MainPasteTraceProofDisposition
{
    None, Skipped, Accepted, Discarded, Retained, Invalidated, InheritedRefusal, AttachedField,
}

// Closed metadata only: no HWND/PID/TID, native class, item identity, provider objects,
// clipboard sequence/value, arbitrary strings or wall-clock timestamps can be retained.
internal readonly record struct MainPasteTraceEvent
{
    public MainPasteTraceStage Stage { get; init; }
    public MainPasteTraceReason Reason { get; init; }
    public MainPasteTraceOrigin Origin { get; init; }
    public PasteTargetCaptureRejection CaptureRejection { get; init; }
    public MainPasteTraceInput Input { get; init; }
    public MainPasteTraceActivation Activation { get; init; }
    public MainPasteTraceSource Source { get; init; }
    public MainPasteTraceProofDisposition ProofDisposition { get; init; }
    public PasteFailure ProofFailure { get; init; }
    public bool FieldPresent { get; init; }
    public bool FieldAttached { get; init; }
    public bool ShowProofSelected { get; init; }
    public bool ClientHit { get; init; }
    public bool TopLevelMatches { get; init; }
    public bool Foreground { get; init; }
    public bool TargetBefore { get; init; }
    public bool TargetAfter { get; init; }
    public bool NativeFocus { get; init; }
    public bool Bypass { get; init; }
    public bool Ticket { get; init; }
    public bool Bound { get; init; }
    public bool Handled { get; init; }
    public bool ShowCompleted { get; init; }
    public bool Pinned { get; init; }
    public long RevisionBefore { get; init; }
    public long RevisionAfter { get; init; }
    public long ElapsedMilliseconds { get; init; }
}

/// <summary>UI-thread-only, fixed lifetime budget per explicit show, including across flushes.</summary>
internal sealed class MainPasteTrace
{
    private readonly MainPasteTraceEvent[] _events = new MainPasteTraceEvent[64];
    private long _show;
    private long _startedAt;
    private int _count;
    private int _flushed;
    private bool _truncated;
    private bool _reportedTruncation;

    internal void BeginShow(long show)
    {
        _show = show;
        _startedAt = Environment.TickCount64;
        _count = _flushed = 0;
        _truncated = _reportedTruncation = false;
        Array.Clear(_events);
    }

    internal void Append(long show, MainPasteTraceEvent entry)
    {
        if (_show == 0 || show != _show) return;
        if (_count == _events.Length) { _truncated = true; return; }
        _events[_count++] = entry with { ElapsedMilliseconds = Math.Max(0, Environment.TickCount64 - _startedAt) };
    }

    internal void Flush(Action<string> sink)
    {
        // Detach and consume before the sink. A fault or reentrant/new-show callback cannot
        // replay a batch, mix two shows, or renew the per-show native callback budget.
        try
        {
            if (_flushed == _count && (!_truncated || _reportedTruncation)) return;
            var show = _show;
            var first = _flushed;
            var batch = _events.AsSpan(first, _count - first).ToArray();
            var truncated = _truncated;
            _flushed = _count;
            _reportedTruncation = truncated;
            sink($"Main paste trace batch: show={show}, events={batch.Length}, truncated={truncated}");
            for (var index = 0; index < batch.Length; index++)
            {
                var e = batch[index];
                sink($"Main paste trace: show={show}, event={first + index + 1}, elapsedMs={e.ElapsedMilliseconds}, "
                    + $"stage={e.Stage}, reason={e.Reason}, origin={e.Origin}, captureRejection={e.CaptureRejection}, input={e.Input}, "
                    + $"client={e.ClientHit}, topLevel={e.TopLevelMatches}, foreground={e.Foreground}, "
                    + $"targetBefore={e.TargetBefore}, targetAfter={e.TargetAfter}, nativeFocus={e.NativeFocus}, "
                    + $"revisionBefore={e.RevisionBefore}, revisionAfter={e.RevisionAfter}, source={e.Source}, "
                    + $"activation={e.Activation}, bypass={e.Bypass}, ticket={e.Ticket}, bound={e.Bound}, "
                    + $"handled={e.Handled}, ready={e.ShowCompleted}, proofDisposition={e.ProofDisposition}, "
                    + $"proofFailure={e.ProofFailure}, fieldPresent={e.FieldPresent}, fieldAttached={e.FieldAttached}, "
                    + $"showProofSelected={e.ShowProofSelected}, pinned={e.Pinned}");
            }
        }
        catch { /* Diagnostics cannot change paste, lifecycle, or retry behavior. */ }
    }
}

public partial class MainWindow
{
    private readonly MainPasteTrace _mainPasteTrace = new();
    private int _mainPasteTraceNativeDepth;
    internal Action<string> MainPasteTraceSink { get; set; } = AppLog.Write;

    private void TraceMainPaste(MainPasteTraceEvent entry, long? show = null)
    {
        try { _mainPasteTrace.Append(show ?? _panelShowRequestVersion, entry); }
        catch { /* Even a diagnostic failure must not change native message handling. */ }
    }

    private void FlushMainPasteTrace()
    {
        // No formatting, sink calls, queued work or disk I/O from PanelWindowProc.
        if (_mainPasteTraceNativeDepth == 0) _mainPasteTrace.Flush(MainPasteTraceSink);
    }

    private static MainPasteTraceOrigin ClassifyTraceOrigin(PasteWindowSnapshot origin)
    {
        if (origin.Window == IntPtr.Zero) return MainPasteTraceOrigin.Absent;
        if (origin.ProcessId == SelfProcessId && origin.IsWindow) return MainPasteTraceOrigin.Self;
        if (origin.IsShellSurface) return MainPasteTraceOrigin.Shell;
        var target = PasteTarget.Capture(origin, SelfProcessId); // Pure metadata; never another native read.
        return target == default ? MainPasteTraceOrigin.Rejected
            : PasteTarget.HasVerifiedFocus(target) ? MainPasteTraceOrigin.ExternalNative : MainPasteTraceOrigin.ExternalNoNativeFocus;
    }

    private void TraceMainHistoryInput(object sender, MouseButtonEventArgs e)
    {
        try
        {
            // Window tunnel observes arrival before the controller can consume/reject the
            // gesture. No extra hit test, eligibility check, physical state read or capture.
            for (var node = e.OriginalSource as DependencyObject; node is not null; node = ElementTree.ParentOf(node))
            {
                if (!ReferenceEquals(node, HistoryList)) continue;
                TraceMainPaste(new()
                {
                    Stage = e.RoutedEvent == Mouse.PreviewMouseDownEvent ? MainPasteTraceStage.RoutedDown : MainPasteTraceStage.RoutedUp,
                    Reason = MainPasteTraceReason.Observed,
                    Input = e.ChangedButton == MouseButton.Left ? MainPasteTraceInput.LeftDown
                        : e.ChangedButton == MouseButton.Right ? MainPasteTraceInput.RightDown : MainPasteTraceInput.Other,
                    Handled = e.Handled, Ticket = _mouseActivationCandidate is not null || _pinnedRowPress is not null,
                    Bound = _pinnedRowPress?.BoundToRoutedDown == true,
                    TargetAfter = _pasteTargets.Freeze().Window != IntPtr.Zero,
                });
                break;
            }
        }
        catch { /* Read-only routed observation must not affect handling. */ }
    }

    private void TraceMainRowRelease(MainPasteTraceReason reason, PinnedRowPress? press)
    {
        TraceMainPaste(new()
        {
            Stage = MainPasteTraceStage.RowRelease, Reason = reason,
            Ticket = press is not null, Bound = press?.BoundToRoutedDown == true,
            Source = press is null ? MainPasteTraceSource.Tracker : MainPasteTraceSource.RowTicket,
            TargetAfter = _pasteTargets.Freeze().Window != IntPtr.Zero, RevisionAfter = _pasteTargets.Revision,
        });
    }

    private void TraceMainLifecycle(MainPasteTraceReason reason)
    {
        TraceMainPaste(new()
        {
            Stage = MainPasteTraceStage.Lifecycle, Reason = reason,
            TargetAfter = _pasteTargets.Freeze().Window != IntPtr.Zero, RevisionAfter = _pasteTargets.Revision,
        });
        FlushMainPasteTrace();
    }
}
