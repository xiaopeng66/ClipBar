using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using Wpf.Ui.Controls;

namespace ClipBar.App;

public partial class MainWindow
{
    private PanelSessionState _panelSession = new();
    private long _panelShowRequestVersion;
    private bool _panelNoActivate;
    private readonly PasteTargetTracker _pasteTargets = new(SelfProcessId);
    internal Func<IntPtr, PasteWindowSnapshot> ReadPasteActivationWindow { get; init; } = NativePasteEnvironment.SnapshotWindow;
    private readonly DispatcherTimer _focusWatchdog = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(100),
    };
    private OutsideClickHook? _outsideClickHook;
    private long _outsideClickHookGeneration;
    private bool _showCompleted;
    private readonly PanelShowTransitionState _showTransition = new();
    private bool _showTransitionActive => _showTransition.IsActive;
    private int _foreignFocusTicks;
    private readonly System.Diagnostics.Stopwatch _showStopwatch = new();
    private string _lastShowReason = "unknown";

    /// <summary>Per-show state, independent of clip pinning and of the saved opening preference.</summary>
    public bool IsPanelPinned => _panelSession.IsPinned;
    public long PanelSessionGeneration => _panelSession.Generation;

    private void InitializePanelSession()
    {
        _panelSession = new PanelSessionState(_holdOpen);
        IsVisibleChanged += OnPanelVisibilityChanged;
        _focusWatchdog.Tick += (_, _) => CheckFocusWhileVisible();
        SyncPanelPinToggle();
    }

    private void SyncPanelPinToggle() => PanelPinToggle.IsChecked = IsPanelPinned;

    /// <summary>True while a pinned background panel must not acquire native keyboard focus.</summary>
    internal bool IsHistoryFocusSuppressed => _panelNoActivate;

    private bool CanFencePanelActivation
        => _panelSession.IsOpen && _panelSession.HasCompletedShow && IsPanelPinned
            && _settings().PasteOnClick;

    /// <summary>
    /// Changes only WS_EX_NOACTIVATE and keeps every other extended style bit intact. The
    /// frame-change notification makes the new native activation policy visible to WPF's
    /// HwndKeyboardInputProvider without moving, resizing, reordering or activating the window.
    /// </summary>
    private void SetPanelNoActivate(bool noActivate)
    {
        _panelNoActivate = noActivate;
        if (noActivate) HistoryList.CancelPendingKeyboardNavigation();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        var hasStyle = (style & NativeMethods.WsExNoActivate) != 0;
        if (hasStyle != noActivate)
        {
            var updated = noActivate
                ? style | NativeMethods.WsExNoActivate
                : style & ~((long)NativeMethods.WsExNoActivate);
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, new IntPtr(updated));
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder
                | NativeMethods.SwpNoActivate | NativeMethods.SwpFrameChanged);
        }

        ShowActivated = !noActivate;
    }

    internal void RefreshPanelActivationStyle()
    {
        var shouldFence = CanFencePanelActivation
            && !IsActive
            && !InteractionEnvironment.ForegroundBelongsToSelf();
        SetPanelNoActivate(shouldFence);
    }

    private void PanelPin_Click(object sender, RoutedEventArgs e)
    {
        _panelSession.SetPinned(PanelPinToggle.IsChecked == true);
        _foreignFocusTicks = 0;
        SetPanelNoActivate(false);
        SyncPanelPinToggle();
    }

    private bool IsCurrentPanelSession(long generation)
        => !_isClosed && !_allowClose && _panelSession.MayAffectVisibleSession(generation)
           && !_panelSession.CancellationToken.IsCancellationRequested;

    private long BeginPanelSession(PasteWindowSnapshot requestOrigin)
    {
        // An explicit re-show can keep the session and pin, but ends older paste/dismiss intent.
        FlushMainPasteTrace();
        _panelShowRequestVersion++;
        _mainPasteTrace.BeginShow(_panelShowRequestVersion);
        _showFocus = default;
        // An unclaimed native press still needs to be rejected by its old show request.
        _pinnedRowPress = null;
        HistoryList.CancelPointerGesture();
        HistoryList.CancelPendingKeyboardNavigation();
        _deactivatedWhileSuppressed = false;
        _outsideClickDuringSuppression = false;
        _dismissCheckGeneration = 0;
        _preventOwnerActivationGeneration = 0;
        var wasOpen = _panelSession.IsOpen;
        var previousGeneration = _panelSession.Generation;
        // Read the saved preference only for a hidden -> show transition. A cancelled but still
        // visible settings transition renews its token/generation while preserving the live pin.
        var pinnedByDefault = !wasOpen && _settings().OpenPanelPinnedByDefault;
        var generation = _panelSession.Open(pinnedByDefault);
        SetPanelNoActivate(false);
        if (!wasOpen || generation != previousGeneration)
        {
            SyncOwnedFrame();
            _pasteTargets.StartSession(generation, requestOrigin);
            if (_openMenu is { IsClosingOrClosed: false } menu)
            {
                menu.CloseWithoutOwnerActivation();
            }

            _menuAnchorItem?.IsMenuAnchor = false;
            _menuAnchorItem = null;
            SyncPanelPinToggle();
        }
        else
        {
            // An explicit re-show has its own synchronous origin, but does not reset the pin.
            _pasteTargets.ObserveRequestSource(generation, requestOrigin);
        }

        _panelSession.BeginShowRequest(generation);
        _showCompleted = false;
        _foreignFocusTicks = 0;
        // The live session can survive a re-show. Its older clipboard retry must not.
        _activePasteCancellation?.Cancel();
        TraceMainPaste(new()
        {
            Stage = MainPasteTraceStage.ShowStarted, Reason = MainPasteTraceReason.Observed,
            Origin = ClassifyTraceOrigin(requestOrigin), Foreground = requestOrigin.IsForeground,
            CaptureRejection = PasteTarget.ClassifyCaptureRejection(requestOrigin, SelfProcessId),
            TargetAfter = _pasteTargets.Freeze().Window != IntPtr.Zero,
            RevisionAfter = _pasteTargets.Revision, Source = MainPasteTraceSource.ShowOrigin,
            Pinned = IsPanelPinned,
        });
        return generation;
    }

    public void ShowPanel(string reason = "unknown") => ShowPanel(reason, NativePasteEnvironment.SnapshotForeground());

    internal void ShowPanel(string reason, PasteWindowSnapshot requestOrigin, Action? beforeReveal = null)
    {
        if (_isClosed || _allowClose)
        {
            return;
        }

        _showStopwatch.Restart();
        _lastShowReason = reason;
        var generation = BeginPanelSession(requestOrigin);
        _ = ShowPanelCore(reason, generation, _panelShowRequestVersion, requestOrigin, beforeReveal);
    }

    private bool IsCurrentPanelShow(long generation, long showRequest)
        => IsCurrentPanelSession(generation) && showRequest == _panelShowRequestVersion;

    private async Task ShowPanelCore(string reason, long generation, long showRequest,
        PasteWindowSnapshot origin, Action? beforeReveal)
    {
        try
        {
            await CapturePanelShowFocusAsync(origin, generation, showRequest).ConfigureAwait(true);
            if (!IsCurrentPanelShow(generation, showRequest)) return;
            beforeReveal?.Invoke();
            if (!IsCurrentPanelShow(generation, showRequest)) return;
            await ShowPanelCoreInner(reason, generation, showRequest).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("Show panel", ex);
            if (IsCurrentPanelShow(generation, showRequest))
            {
                RequestPanelHide(PanelHideReason.Explicit);
            }
        }
    }

    private async Task ShowPanelCoreInner(string reason, long generation, long showRequest)
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            var primary = NativeMethods.MonitorFromPoint(
                new NativeMethods.Point(0, 0), NativeMethods.MonitorDefaultToNearest);
            var info = new NativeMethods.MonitorInfo
            {
                Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
            };
            cursor = primary != IntPtr.Zero && NativeMethods.GetMonitorInfo(primary, ref info)
                ? new NativeMethods.Point(
                    info.Work.Left + (info.Work.Right - info.Work.Left) / 2,
                    info.Work.Top + (info.Work.Bottom - info.Work.Top) / 2)
                : new NativeMethods.Point(0, 0);
        }

        await ViewModel.EnsureInitialLoadedAsync().ConfigureAwait(true);
        if (!IsCurrentPanelShow(generation, showRequest)) return;
        FencePanelShowFocus();

        if (!IsVisible)
        {
            var target = _pasteTargets.Freeze();
            AppLog.Write($"Panel open ({reason}): hwnd=0x{target.Window.ToInt64():X}, pid={target.ProcessId}, pinned={IsPanelPinned}");
            HistoryList.SelectedRow = null;
            ClearPointerOver();
            Interlocked.Increment(ref _geometryEpoch);
            RestorePlacement(cursor.X, cursor.Y);
            try
            {
                WindowBackdrop.ApplyBackdrop(this, WindowBackdropType.Acrylic);
            }
            catch (Exception ex)
            {
                AppLog.Error("Re-apply panel acrylic", ex);
            }

            if (!IsCurrentPanelShow(generation, showRequest)) return;
            FencePanelShowFocus();
            BeginShowTransition(generation);
            Show();
            _ = Dispatcher.BeginInvoke(new Action(() => CompleteShowTransition(generation, showRequest)),
                DispatcherPriority.ApplicationIdle);
        }
        else if (_showTransitionActive)
        {
            // A same-generation re-show also owns its own reveal; the old callback must not
            // activate or uncloak the panel before the replacement origin has been captured.
            _showTransition.TryTakeOver(generation);
            _ = Dispatcher.BeginInvoke(new Action(() => CompleteShowTransition(generation, showRequest)),
                DispatcherPriority.ApplicationIdle);
        }

        ViewModel.RefreshVisibleInBackground();
        Topmost = true;
        if (!_showTransitionActive && IsCurrentPanelShow(generation, showRequest))
        {
            // A hotkey/tray show is explicit user intent, unlike paste/menu/background completion.
            FencePanelShowFocus();
            CompleteShowTransition(generation, showRequest);
        }
    }

    private void BeginShowTransition(long generation)
    {
        _showTransition.Begin(generation);
        NativeMethods.SetWindowCloaked(new WindowInteropHelper(this).Handle, true);
    }

    private void CompleteShowTransition(long generation, long showRequest)
    {
        if (!IsCurrentPanelShow(generation, showRequest) || !IsVisible)
        {
            return;
        }

        if (!_showTransition.TryComplete(generation, out var wasTransitioning)) return;
        if (wasTransitioning)
        {
            NativeMethods.SetWindowCloaked(new WindowInteropHelper(this).Handle, false);
        }

        ForceForeground();
        SearchBox.Focus();
        SearchBox.SelectAll();
        _showCompleted = true;
        _panelSession.MarkShown(generation);
        SetPanelNoActivate(false);
        _foreignFocusTicks = 0;
        _focusWatchdog.Start();
        if (wasTransitioning)
        {
            AppLog.Write($"Panel shown in {_showStopwatch.ElapsedMilliseconds}ms ({_lastShowReason})");
        }

        if (_outsideClickHook is null || _outsideClickHookGeneration != generation)
        {
            _outsideClickHookGeneration = generation;
            _outsideClickHook?.Dispose();
            _outsideClickHook = OutsideClickHook.Start(
                () => IsCurrentPanelSession(generation) && IsVisible,
                () =>
                {
                    if (IsCurrentPanelSession(generation))
                    {
                        DismissFromOutsideClick();
                    }
                });
        }
    }

    /// <summary>Explicit user cancellation. A normal paste hide uses a separate reason.</summary>
    public void HidePanel() => RequestPanelHide(PanelHideReason.Explicit);

    /// <summary>Used by a deferred settings reveal; a previous reveal cannot hide a new session.</summary>
    public void HidePanel(long expectedSessionGeneration)
    {
        if (expectedSessionGeneration == _panelSession.Generation)
        {
            RequestPanelHide(PanelHideReason.Explicit);
        }
    }

    /// <summary>Cancel queued/in-flight paste before preparing settings, without activating anything.</summary>
    public void CancelPendingPanelOperations()
    {
        _panelSession.CancelPendingOperations();
        SyncOwnedFrame();
    }

    private bool RequestPanelHide(PanelHideReason reason)
    {
        if (!_panelSession.TryHide(reason))
        {
            return false;
        }

        TraceMainLifecycle(MainPasteTraceReason.Hide);
        SetPanelNoActivate(false);
        SyncOwnedFrame();
        ViewModel.CancelHistoryRefresh();
        _pasteTargets.StopSession(_panelSession.Generation);
        SyncPanelPinToggle();
        if (IsVisible)
        {
            Hide();
        }

        return true;
    }

    private void OnPanelVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            return;
        }

        TraceMainLifecycle(MainPasteTraceReason.Hide);
        // Covers callers that hide the WPF window directly. A normal-paste hide already ended
        // visibility and deliberately kept its cancellation token alive for the frozen request.
        if (_panelSession.IsOpen)
        {
            _panelSession.TryHide(PanelHideReason.Explicit);
        }

        SetPanelNoActivate(false);
        SyncOwnedFrame();
        ViewModel.CancelHistoryRefresh();
        _pasteTargets.StopSession(_panelSession.Generation);
        SyncPanelPinToggle();
        _outsideClickHook?.Dispose();
        _outsideClickHook = null;
        _focusWatchdog.Stop();
        _foreignFocusTicks = 0;
        _showCompleted = false;
        if (_openMenu is { IsClosingOrClosed: false } menu)
        {
            menu.CloseWithoutOwnerActivation();
        }

        _menuAnchorItem?.IsMenuAnchor = false;
        _menuAnchorItem = null;
        ResetShowTransition();

        var epoch = _geometryEpoch;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (epoch == _geometryEpoch)
            {
                SaveGeometry();
            }
        }), DispatcherPriority.ApplicationIdle);
    }

    private void ResetShowTransition()
    {
        var wasTransitioning = _showTransition.IsActive;
        _showTransition.Reset();
        // Handle reads only the existing HWND; never recreate one during Closed/exit cleanup.
        var handle = new WindowInteropHelper(this).Handle;
        if (wasTransitioning && handle != IntPtr.Zero)
            NativeMethods.SetWindowCloaked(handle, false);
    }

    private void StopPanelSession()
    {
        TraceMainLifecycle(MainPasteTraceReason.Stop);
        _panelSession.Stop();
        SetPanelNoActivate(false);
        SyncOwnedFrame();
        ViewModel.CancelHistoryRefresh();
        ResetShowTransition();
        _showCompleted = false;
        _pasteTargets.StopSession(_panelSession.Generation);
        _focusWatchdog.Stop();
        _outsideClickHook?.Dispose();
        _outsideClickHook = null;
        SyncPanelPinToggle();
    }

    public void PrepareForExit()
    {
        _allowClose = true;
        StopPanelSession();
    }

    private void CheckFocusWhileVisible()
    {
        if (!IsVisible || _allowClose || !_showCompleted)
        {
            _foreignFocusTicks = 0;
            return;
        }

        var foreground = NativePasteEnvironment.SnapshotForeground();
        // A child can lose focus again without another deactivation event on its parent.
        // Check the settled foreground here so a foreign window is never masked by a lease.
        if (_panelSession.HasOwnedInteraction)
        {
            SyncOwnedFrame(foreground.Window != IntPtr.Zero && foreground.ProcessId == SelfProcessId);
        }
        // Reuse the existing visible-only 100ms timer. No new global listener is installed.
        _pasteTargets.Observe(_panelSession.Generation, foreground, _panelSession.CanTrackTarget);
        if (AutoHideSuppressed || !PanelDismissPolicy.MayAutomaticallyHide(IsPanelPinned, _holdOpen))
        {
            _foreignFocusTicks = 0;
            return;
        }

        if (foreground.Window == IntPtr.Zero)
        {
            return;
        }

        if (foreground.ProcessId == SelfProcessId || CursorIsOverPanel())
        {
            _foreignFocusTicks = 0;
            return;
        }

        if (++_foreignFocusTicks >= 2)
        {
            _foreignFocusTicks = 0;
            RequestPanelHide(PanelHideReason.FocusWatchdog);
        }
    }

    /// <summary>WM_ACTIVATE confirms pre-activation identity; lParam alone cannot prove focus.</summary>
    private void ObservePanelActivation(IntPtr activationFlags, IntPtr previousWindow)
    {
        var show = _panelShowRequestVersion;
        var trace = new MainPasteTraceEvent
        {
            Stage = MainPasteTraceStage.Activate, Reason = MainPasteTraceReason.Observed,
            TargetBefore = _pasteTargets.Freeze().Window != IntPtr.Zero, RevisionBefore = _pasteTargets.Revision,
            ShowCompleted = _panelSession.HasCompletedShow, Pinned = IsPanelPinned, Source = MainPasteTraceSource.Tracker,
            Activation = (activationFlags.ToInt64() & 0xFFFF) switch
            {
                0 => MainPasteTraceActivation.Inactive, 1 => MainPasteTraceActivation.Active,
                2 => MainPasteTraceActivation.ClickActive, _ => MainPasteTraceActivation.Other,
            },
        };
        try
        {
            if (_allowClose || _isClosed)
            {
                trace = trace with { Reason = MainPasteTraceReason.SessionUnavailable };
                return;
            }

            if ((activationFlags.ToInt64() & 0xFFFF) is 1 or 2 && HasLiveNonActivatingRowPress())
            {
                trace = trace with { Reason = MainPasteTraceReason.Bypassed, Bypass = true };
                return;
            }

            _pasteTargets.ObservePanelActivation(_panelSession, activationFlags, previousWindow, window =>
            {
                var source = ReadPasteActivationWindow(window);
                trace = trace with { Origin = ClassifyTraceOrigin(source), Foreground = source.IsForeground };
                if (source.ProcessId != SelfProcessId) _showFocus = default;
                return source;
            });
        }
        finally
        {
            TraceMainPaste(trace with
            {
                TargetAfter = _pasteTargets.Freeze().Window != IntPtr.Zero, RevisionAfter = _pasteTargets.Revision,
            }, show);
        }
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        SetPanelNoActivate(false);
        NativeMethods.SetBorderColor(new WindowInteropHelper(this).Handle, FrameBorder.CurrentColor);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        NativeMethods.SetBorderColor(new WindowInteropHelper(this).Handle, FrameBorder.CurrentColor);
        if (_allowClose || !_showCompleted)
        {
            return;
        }

        if (CanFencePanelActivation)
        {
            // A pinned panel remains visible, but once the user has moved to an editor its HWND
            // must enter the native no-activate band. This blocks late WPF AcquireFocus calls
            // without changing the external foreground window or swallowing future row clicks.
            SetPanelNoActivate(true);
            return;
        }

        if (AutoHideSuppressed)
        {
            _deactivatedWhileSuppressed = true;
            return;
        }

        RequestPanelHide(PanelHideReason.Deactivated);
    }

    private static uint PidOf(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);
        return processId;
    }

    private static uint SelfProcessId => (uint)Environment.ProcessId;

    private void ForceForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        var foregroundThread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
        var currentThread = NativeMethods.GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != currentThread
            && NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            NativeMethods.BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
            {
                NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        Activate();
    }
}
