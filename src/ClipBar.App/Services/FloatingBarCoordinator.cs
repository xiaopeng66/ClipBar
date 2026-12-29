using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ClipBar.App.Platform;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;

namespace ClipBar.App.Services;

/// <summary>
/// Drives the native floating clipboard bar: raw-input gestures show a small bar, and hovering
/// or clicking its clipboard button opens the compact list. Both windows belong to ClipBar.
/// <para>
/// Everything expensive happens off the input path: the raw-input callback only records a
/// timestamp and a point, the decision runs on a dispatcher timer, and the UIA query runs in
/// <see cref="SelectionProbe"/> with its own timeout.
/// </para>
/// </summary>
public sealed class FloatingBarCoordinator : IDisposable
{
    private readonly IClipRepository _repository;
    private readonly PasteService _pasteService;
    private readonly Func<AppSettings> _settings;
    private readonly Func<IntPtr> _mainWindowHandle;
    private readonly Func<IFloatingCompactListPresentation> _createListPresentation;
    private readonly PrefetchScheduler _prefetchScheduler;

    /// <summary>
    /// Set by the app: true when the pointer is over the main panel's own search box. The panel is
    /// this process's WPF window, so the UIA gate is not the right judge for it.
    /// </summary>
    private readonly Func<bool>? _isPointerOverOwnTextInput;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _gestureTimer;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly SelectionProbe _probe = new();
    private readonly Func<IntPtr, CancellationToken, Task<SelectionProbeResult>> _selectionProbe;
    private readonly Action<ScreenPoint, IntPtr, bool> _showSelectionBar;
    private readonly Action<FloatingActionBarWindow, ScreenPoint> _showBar;
    private readonly TextTargetGate _textGate = new();

    private RawMouseInputService? _rawInput;
    private readonly FloatingGestureStateMachine _machine = new(600, 15);
    private FloatingActionBarWindow? _bar;
    private IFloatingCompactListPresentation? _list;

    /// <summary>
    /// The list built while the bar was on screen but before the pointer reached it. Constructing
    /// the window and its first rows here keeps that cost off the hover path.
    /// </summary>
    private IFloatingCompactListPresentation? _preparedList;
    private OutsideClickHook? _outsideClick;
    private IntPtr _target;
    private Task<PasteOriginEvidence>? _gestureOrigin;

    /// <summary>Where the current bar was anchored, so the warm render can pick its monitor.</summary>
    private ScreenPoint? _lastAnchor;

    private long _pointerLeftAtMs;
    private bool _buttonHoverConsumed;
    private const long HoverClickMergeMs = 250;
    private readonly Func<long> _inputMilliseconds;
    private long? _hoverOpenedAtMs;

    /// <summary>
    /// True while the press in flight started on an editable surface. Resolved asynchronously
    /// right after the press; the hold and drag paths read it before producing a popup.
    /// </summary>
    private bool _pressIsTextTarget;

    /// <summary>True once the gate answered for the current press (either verdict).</summary>
    private bool _pressGateResolved;

    /// <summary>Press timestamp, used to start the list warm-up while the user is still holding.</summary>
    private long _pressAtMs;

    /// <summary>True once the list warm-up was started for the current press.</summary>
    private bool _prepareKicked;

    /// <summary>Invalidates delayed gate, selection and list work when a gesture or bar closes.</summary>
    private int _pressEpoch;
    // Unlike the presentation epoch, this also advances on an ordinary Up that keeps the pair.
    private long _buttonVersion;
    private CancellationTokenSource _gestureCancellation = new();
    // Hold-only warm-up can be canceled without discarding the independent drag/UIA verdict.
    private CancellationTokenSource? _warmUpCancellation;
    private readonly CancellationTokenSource _lifetimeCancellation = new();

    /// <summary>
    /// True while the bar/list belong to a gesture that started in ClipBar's own search box.
    /// A row click then inserts text instead of sending Ctrl+V to our own process.
    /// </summary>
    private bool _targetIsOwnTextInput;

    /// <summary>Set by the app: inserts a clip into the panel's search box.</summary>
    private readonly Func<ClipItem, bool>? _insertIntoOwnTextInput;

    /// <summary>Set by the app: stops the main panel auto-hiding while the floating pair is up.</summary>
    private readonly Func<IDisposable>? _suppressPanelHide;

    /// <summary>Active suppression for the panel, disposed when the pair closes.</summary>
    private IDisposable? _panelHold;

    /// <summary>
    /// Rows fetched while the bar is on screen, so the hover expand is a render instead of a
    /// query. Cancelled with the bar.
    /// </summary>
    private Task<IReadOnlyList<ClipItem>>? _prefetch;
    private Task<IFloatingCompactListPresentation?>? _preparation;
    private CancellationTokenSource? _expandCancellation;

    /// <summary>
    /// A bar built at startup, waiting for the first gesture. It holds no data, so keeping it is
    /// safe: the first ShowBar only parks and shows it instead of constructing one from cold.
    /// </summary>
    private FloatingActionBarWindow? _preparedBar;

    private bool _disposed;

    public FloatingBarCoordinator(
        IClipRepository repository,
        PasteService pasteService,
        Func<AppSettings> settings,
        Func<IntPtr> mainWindowHandle,
        Func<bool>? isPointerOverOwnTextInput = null,
        Func<ClipItem, bool>? insertIntoOwnTextInput = null,
        Func<IDisposable>? suppressPanelHide = null)
        : this(repository, pasteService, settings, mainWindowHandle, isPointerOverOwnTextInput,
            insertIntoOwnTextInput, suppressPanelHide, selectionProbe: null, selectionBarShown: null)
    {
    }

    internal FloatingBarCoordinator(
        IClipRepository repository,
        PasteService pasteService,
        Func<AppSettings> settings,
        Func<IntPtr> mainWindowHandle,
        Func<bool>? isPointerOverOwnTextInput,
        Func<ClipItem, bool>? insertIntoOwnTextInput,
        Func<IDisposable>? suppressPanelHide,
        Func<IntPtr, CancellationToken, Task<SelectionProbeResult>>? selectionProbe,
        Action<ScreenPoint, IntPtr, bool>? selectionBarShown)
        : this(repository, pasteService, settings, mainWindowHandle, isPointerOverOwnTextInput,
            insertIntoOwnTextInput, suppressPanelHide, selectionProbe, selectionBarShown, createListPresentation: null)
    {
    }

    internal FloatingBarCoordinator(
        IClipRepository repository,
        PasteService pasteService,
        Func<AppSettings> settings,
        Func<IntPtr> mainWindowHandle,
        Func<bool>? isPointerOverOwnTextInput,
        Func<ClipItem, bool>? insertIntoOwnTextInput,
        Func<IDisposable>? suppressPanelHide,
        Func<IntPtr, CancellationToken, Task<SelectionProbeResult>>? selectionProbe,
        Action<ScreenPoint, IntPtr, bool>? selectionBarShown,
        Func<IFloatingCompactListPresentation>? createListPresentation,
        Action<FloatingActionBarWindow, ScreenPoint>? showBar = null,
        Func<long>? inputMilliseconds = null)
    {
        _repository = repository;
        _inputMilliseconds = inputMilliseconds ?? (() => _clock.ElapsedMilliseconds);
        _prefetchScheduler = new PrefetchScheduler(repository);
        _pasteService = pasteService;
        _settings = settings;
        _mainWindowHandle = mainWindowHandle;
        _createListPresentation = createListPresentation
            ?? (() => new WpfFloatingCompactListPresentation(_repository, _pasteService, _settings));
        _isPointerOverOwnTextInput = isPointerOverOwnTextInput;
        _insertIntoOwnTextInput = insertIntoOwnTextInput;
        _suppressPanelHide = suppressPanelHide;
        _selectionProbe = selectionProbe ?? _probe.TryGetAutomaticSelectionAsync;
        _showSelectionBar = selectionBarShown ?? ((point, target, ownTarget) =>
            ShowBar(point, fromHold: false, target, ownTarget));
        _showBar = showBar ?? ((bar, point) => bar.ShowAt(point));

        // One frame at 60 Hz: the hold fires on the first tick after its threshold, so the tick
        // interval used to add up to 40 ms to every long-press. Runs only while a button is held
        // (see OnLeftButtonDown), so the tighter interval costs nothing at idle.
        _gestureTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _gestureTimer.Tick += (_, _) => OnGestureTick();

        // ~one frame at 60 Hz. The hover dwell is short, so a coarse poll was the dominant delay
        // in "hovering the logo takes a moment to open the list". The tick only reads
        // GetCursorPos and two window rects, so frame rate is affordable.
        _autoHideTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _autoHideTimer.Tick += (_, _) => OnAutoHideTick();
    }

    /// <summary>Starts listening. Returns false when Raw Input is unavailable.</summary>
    public bool Start()
    {
        var hwnd = _mainWindowHandle();
        if (hwnd == IntPtr.Zero)
        {
            AppLog.Write("Floating bar: main window handle not ready");
            return false;
        }

        ApplySettings();
        _rawInput = RawMouseInputService.TryAttach(hwnd);
        if (_rawInput is null)
        {
            return false;
        }

        _rawInput.LeftButtonDown += OnLeftButtonDown;
        _rawInput.LeftButtonUp += OnLeftButtonUp;
        _rawInput.HeldMovementObserved += OnHeldMovementObserved;
        _rawInput.PointerMoved += OnPointerMoved;
        AppLog.Write("Floating bar: listening");

        // Loading the UIA client costs ~600 ms the first time it is used in a process. Paying it
        // at startup keeps the first press-and-hold from stalling on it: the gate runs on the
        // press path, and a cold verdict would otherwise arrive after the hold had fired.
        _ = TextTargetGate.WarmUpAsync();

        // Same idea for everything else the first gesture needs. Measured before this existed:
        // the first bar of a session appeared 60 ms later after the press than every later one.
        _ = PrewarmAsync();
        return true;
    }

    /// <summary>
    /// Pays the first gesture's one-time costs at startup: the database's first query, the bar's
    /// handle/template/layout, and one full build of the compact list. Delayed and at background
    /// priority so the app's own startup is not held up by it.
    /// <para>
    /// The rows fetched here are thrown away and the list is closed again: a list kept from startup
    /// would show a stale history. What is kept is the finished bar, which carries no data.
    /// </para>
    /// </summary>
    private async Task PrewarmAsync()
    {
        try
        {
            var cancellationToken = _lifetimeCancellation.Token;
            // The trivially reachable case first: startup itself must not get slower.
            await Task.Delay(800, cancellationToken).ConfigureAwait(true);

            // Let the tray and the panel finish whatever startup work they have queued.
            await Dispatcher.Yield(DispatcherPriority.Background);

            if (_disposed || !_settings().NativeFloatingEnabled)
            {
                return;
            }

            // Startup uses the same actual running slot as gestures, not a separate warm-up lane.
            var epoch = _pressEpoch;
            var rows = await PrefetchRowsAsync(cancellationToken).ConfigureAwait(true);
            if (_disposed || cancellationToken.IsCancellationRequested || epoch != _pressEpoch
                || _bar is not null || _list is not null)
            {
                return;
            }

            // 2. A finished bar for the first gesture to take over.
            if (_preparedBar is null)
            {
                var bar = new FloatingActionBarWindow();
                bar.Prewarm();
                if (_disposed || _bar is not null)
                {
                    // A gesture beat us to it and made its own bar.
                    bar.Close();
                    return;
                }

                _preparedBar = bar;
            }

            // 3. One full build of the list, closed again: parsing its XAML, compiling the row
            //    template, building the rows and laying the window out are the costs, not the
            //    instance.
            var anchor = PointerAnchor();
            var list = CreateListWindow();
            try
            {
                await list.PrepareAsync(IntPtr.Zero, rows).ConfigureAwait(true);
                if (_disposed || cancellationToken.IsCancellationRequested || epoch != _pressEpoch
                    || _bar is not null || _list is not null) return;
                list.WarmRender(anchor);
            }
            finally { list.Close(); }

            AppLog.Write("Floating bar: prewarmed");
        }
        catch (OperationCanceledException)
        {
            // A superseded startup subscription or application shutdown is not a UI failure.
        }
        catch (Exception ex)
        {
            AppLog.Error("Prewarm floating bar", ex);
        }
    }

    /// <summary>
    /// Where to warm-render: the pointer, i.e. the monitor the user is working on, so the warm-up
    /// resolves that monitor's DPI instead of the primary's.
    /// </summary>
    private static ScreenPoint PointerAnchor()
    {
        if (NativeMethods.GetCursorPos(out var point))
        {
            return new ScreenPoint(point.X, point.Y);
        }

        return new ScreenPoint(0, 0);
    }

    /// <summary>Re-reads the gesture timings after the settings window saved.</summary>
    public void ApplySettings()
    {
        var settings = _settings();
        _machine.SetThresholds(settings.HoldDurationMs, settings.DragThresholdPx);
        _gestureTimer.Stop();
        if (!_machine.IsActive || _machine.IsHoldFired && _bar is not null) return;
        _machine.Reset();
        if (_bar is null) CloseBar();
    }

    private void OnLeftButtonDown(ScreenPoint? eventPoint)
    {
        if (_disposed) return;
        var buttonVersion = ++_buttonVersion;
        if (eventPoint is not { } point)
        {
            // No anchor or reliable hit test. End any pending press without guessing which
            // window was clicked; an existing pair can still follow its normal close policy.
            _machine.Reset();
            _pressGateResolved = false;
            _gestureTimer.Stop();
            if (_bar is null) CloseBar();
            return;
        }

        // A press inside the floating pair belongs to those windows (clicking a row to paste).
        if (IsInside(_bar, point.X, point.Y) || IsInside(_list?.NativeWindow, point.X, point.Y)) return;

        var foreground = NativeMethods.GetForegroundWindow();
        var inOwnTextInput = _isPointerOverOwnTextInput?.Invoke() == true;
        var usable = inOwnTextInput || IsUsableTarget(foreground);
        if (_disposed || buttonVersion != _buttonVersion) return;

        // Even a rejected press invalidates the previous probe. Close can reenter: a newer edge
        // or presentation epoch must not be overwritten when this older Down resumes.
        _machine.Reset();
        var epoch = unchecked(_pressEpoch + 1);
        CloseBar();
        if (!usable || _disposed || buttonVersion != _buttonVersion || epoch != _pressEpoch) return;

        // Pasted into by direct insertion, not Ctrl+V: PasteService refuses self-paste.
        _targetIsOwnTextInput = inOwnTextInput;
        _target = foreground;

        // Two-stage gate. The pointer's shape is read right here and is cheap: a standard
        // non-text cursor ends the gesture with no cross-process call at all. Only an I-beam or
        // an unrecognised custom cursor escalates to UI Automation, which runs in the background
        // while the user is still holding the button down.
        var cursor = CursorShape.Read();
        _pressIsTextTarget = false;
        _pressGateResolved = false;
        _pressAtMs = _clock.ElapsedMilliseconds;
        _prepareKicked = false;

        if (cursor == CursorShapeKind.KnownNonText)
        {
            _pressGateResolved = true;
            return;
        }

        _machine.Down(point.X, point.Y, _clock.ElapsedMilliseconds);
        // The timer advances the deadline; queued input supplies movement and ends the press.
        _gestureTimer.Start();

        var x = point.X;
        var y = point.Y;
        var gate = ResolveTextTargetAsync(cursor, x, y, epoch, inOwnTextInput);
        _gestureOrigin = CaptureGestureOriginAsync(epoch, foreground, inOwnTextInput, gate, _gestureCancellation.Token);
    }

    private async Task<PasteOriginEvidence> CaptureGestureOriginAsync(int epoch, IntPtr target,
        bool ownTextInput, Task<bool> textGate, CancellationToken token)
    {
        bool Current() => !token.IsCancellationRequested && IsCurrentGesture(epoch, target, ownTextInput);
        // Raw input only supplied the locally observed root. Native field observations and the
        // bounded virtual worker start outside WndProc, never during an input callback/prewarm.
        await Dispatcher.Yield(DispatcherPriority.Input);
        if (!Current() || (textGate.IsCompletedSuccessfully && !textGate.Result))
            return PasteOriginEvidence.Refused(PasteFailure.SessionCancelled, Current);
        if (ownTextInput) return PasteOriginEvidence.Refused(PasteFailure.NoTarget, Current);
        uint sequence = 0;
        try
        {
            sequence = _pasteService.ClipboardSequence;
            var origin = _pasteService.SnapshotForeground();
            if (origin.Window != target) return PasteOriginEvidence.Refused(PasteFailure.ForegroundChanged, Current, sequence);
            if (PasteTarget.ShouldProbeFocusedField(PasteTarget.Capture(origin, (uint)Environment.ProcessId)))
            {
                // The point gate and proof share one bounded provider slot. Do not race our own
                // gate/selection worker or recapture a different field later when expanding.
                var accepted = await textGate.WaitAsync(token).ConfigureAwait(true);
                if (!Current() || !accepted) return PasteOriginEvidence.Refused(PasteFailure.SessionCancelled, Current, sequence);
            }
            return await _pasteService.CaptureGestureOriginAsync(origin, Current, token, sequence).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { return PasteOriginEvidence.Refused(PasteFailure.SessionCancelled, Current, sequence); }
        catch { return PasteOriginEvidence.Refused(PasteFailure.EnvironmentUnavailable, Current, sequence); }
    }

    private Task<PasteOriginEvidence> GestureOrigin(int epoch, IntPtr target, bool ownTextInput)
        => _gestureOrigin ?? Task.FromResult(PasteOriginEvidence.Refused(PasteFailure.NoTarget,
            () => IsCurrentGesture(epoch, target, ownTextInput)));

    /// <summary>
    /// Resolves whether the current press started on an editable surface. Our own panel answers
    /// for itself (the UIA gate cannot classify a WPF window from a screen point reliably); every
    /// other app goes through the gate. A result that arrives after the press ended or after a
    /// newer press began is discarded.
    /// </summary>
    private async Task<bool> ResolveTextTargetAsync(CursorShapeKind cursor, int x, int y, int epoch, bool ownTextInput)
    {
        bool isTextTarget;
        if (ownTextInput)
        {
            isTextTarget = true;
        }
        else
        {
            try
            {
                var cancellationToken = _gestureCancellation.Token;
                isTextTarget = await _textGate.IsTextTargetAsync(cursor, x, y, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLog.Error("Text target gate", ex);
                isTextTarget = false;
            }
        }

        if (_disposed || epoch != _pressEpoch)
        {
            // A new press superseded this one; its own check owns the verdict.
            return false;
        }

        _pressIsTextTarget = isTextTarget;
        _pressGateResolved = true;
        if (!isTextTarget)
        {
            // Drop the in-flight gesture now: no hold timer, no drag probe.
            _gestureTimer.Stop();
            _machine.Reset();
        }
        return isTextTarget;
    }

    /// <summary>
    /// A pointer move with no button held. The only thing that needs it is the hover-expand: the
    /// 16 ms poll used to be the largest remaining delay before the list appeared, and this event
    /// arrives with the packet itself.
    /// </summary>
    private void OnPointerMoved(ScreenPoint point)
    {
        if (_disposed || _bar is not { } bar)
        {
            return;
        }

        OnButtonHoverObserved(bar, bar.IsPointerOverButton);
    }

    // Both raw pointer packets and the stationary-pointer poll report the same native hit test.
    // Failure does not create another hover intent: only leaving/re-entering or an explicit
    // clipboard request may retry, even when the failed expand resets IsExpanded.
    private void OnButtonHoverObserved(FloatingActionBarWindow bar, bool isPointerOverButton)
    {
        if (_disposed || !ReferenceEquals(_bar, bar)) return;
        if (!isPointerOverButton)
        {
            _buttonHoverConsumed = false;
            _hoverOpenedAtMs = null;
            return;
        }
        if (_buttonHoverConsumed) return;
        _buttonHoverConsumed = true;
        if (!bar.IsExpanded)
        {
            _hoverOpenedAtMs = _inputMilliseconds();
            ExpandList(bar);
        }
    }

    private void OnHeldMovementObserved(ScreenPoint? point, bool movementObserved)
    {
        if (_disposed) return;
        var couldHold = _machine.CanHold;
        var firedHold = _machine.IsHoldFired;
        _machine.Move(point, _clock.ElapsedMilliseconds, movementObserved);
        if (firedHold && !_machine.IsHoldFired)
        {
            // Revoke state first, then synchronously close this hold's pair. CloseBar advances
            // its epoch and cancels pending Show/list/gate work before a continuation can run.
            CloseBar();
        }
        else if (couldHold && !_machine.CanHold)
        {
            CancelHoldPreparation();
        }
    }

    private void CancelHoldPreparation()
    {
        _gestureTimer.Stop();
        var bar = _bar;
        var lists = DetachList(keepPrepared: false);
        CancelAndDispose(DetachWarmUp());
        CloseDetachedList(lists, bar);
    }

    private void OnLeftButtonUp(ScreenPoint? eventPoint)
    {
        if (_disposed)
        {
            return;
        }

        var buttonVersion = ++_buttonVersion;
        _gestureTimer.Stop();
        var action = _machine.Up(_clock.ElapsedMilliseconds, out _, out _);
        var canProbe = _pressGateResolved && _pressIsTextTarget;
        _pressGateResolved = false;
        var epoch = _pressEpoch;
        var target = _target;
        var ownTextInput = _targetIsOwnTextInput;

        if (action == GestureAction.ProbeSelection && canProbe && eventPoint is { } point
            && _settings().InvokeOnDrag)
        {
            if (buttonVersion == _buttonVersion)
                _ = ProbeAndShowAsync(target, point.X, point.Y, epoch, ownTextInput);
            return;
        }

        // An ordinary hold release leaves the bar and its warm rows available on hover.
        // An unmatched Up still ends the press, but cannot provide a selection anchor.
        if (buttonVersion == _buttonVersion && IsCurrentGesture(epoch, target, ownTextInput) && _bar is null)
            CloseBar();
    }

    /// <summary>
    /// How long a press must last before the list warm-up starts. Below the 600 ms hold so the
    /// list is ready before the bar appears, above a normal click so a click builds nothing.
    /// </summary>
    private const long PrepareLeadMs = 220;

    private void OnGestureTick()
        => AdvanceGestureTick(static () => NativeMethods.GetCursorPos(out var point)
            ? new ScreenPoint(point.X, point.Y) : null);

    private void AdvanceGestureTick(Func<ScreenPoint?> readPendingHoldPoint)
    {
        if (_disposed) return;
        var epoch = _pressEpoch;
        var target = _target;
        var ownTextInput = _targetIsOwnTextInput;

        // Input priority waits behind pending native input in WPF. A live observation may
        // veto a not-yet-fired hold (e.g. a cursor warp), but is never a held/drag sample.
        if (_machine.CanHold)
        {
            // Skip this tick without canceling the press; a later valid observation can fire it.
            if (readPendingHoldPoint() is not { } current) return;
            if (_machine.VetoPendingHoldAt(current.X, current.Y)) CancelHoldPreparation();
        }
        if (!IsCurrentGesture(epoch, target, ownTextInput) || !_pressGateResolved || !_pressIsTextTarget) return;

        // Start building the list before the hold deadline, off the show/hover path.
        if (!_prepareKicked && (_machine.CanHold || _bar is not null)
            && _clock.ElapsedMilliseconds - _pressAtMs >= PrepareLeadMs)
        {
            _prepareKicked = true;
            _ = PrepareListAsync(epoch, target, ownTextInput);
        }

        if (IsCurrentGesture(epoch, target, ownTextInput)
            && _machine.Tick(_clock.ElapsedMilliseconds, out var anchor) == GestureAction.ShowBarFromHold)
        {
            _gestureTimer.Stop();
            ShowBar(anchor, fromHold: true);
        }
    }

    private async Task ProbeAndShowAsync(IntPtr target, int x, int y, int epoch, bool ownTextInput)
    {
        if (!IsCurrentGesture(epoch, target, ownTextInput)) return;
        var cancellationToken = _gestureCancellation.Token;
        SelectionProbeResult result;
        try
        {
            // Finish the gesture's proof before starting another bounded UIA operation.
            if (!ownTextInput)
            {
                if (_gestureOrigin is not { } origin) return;
                var evidence = await origin.WaitAsync(cancellationToken).ConfigureAwait(true);
                if (evidence.Failure != PasteFailure.None || evidence.Target.Window != target
                    || !evidence.IsCurrent() || !_pasteService.CanProbeForeground(target)) return;
            }
            if (!IsCurrentGesture(epoch, target, ownTextInput) || cancellationToken.IsCancellationRequested) return;
            result = await _selectionProbe(target, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLog.Error("Selection probe", ex);
            return;
        }

        if (cancellationToken.IsCancellationRequested || !result.HasText || !IsCurrentGesture(epoch, target, ownTextInput))
        {
            return;
        }

        _showSelectionBar(new ScreenPoint(x, y), target, ownTextInput);
    }

    private bool IsCurrentGesture(int epoch, IntPtr target, bool ownTextInput)
        => !_disposed
            && epoch == _pressEpoch
            && target == _target
            && ownTextInput == _targetIsOwnTextInput;

    private void ShowBar(ScreenPoint point, bool fromHold)
        => ShowBar(point, fromHold, _target, _targetIsOwnTextInput);

    private void ShowBar(ScreenPoint point, bool fromHold, IntPtr target, bool ownTextInput)
    {
        var epoch = _pressEpoch;
        bool MayPublish() => IsCurrentGesture(epoch, target, ownTextInput)
            && (!fromHold || _machine.IsHoldFired);

        // Own search-box gestures insert directly, so only other targets need the paste gate.
        if (_disposed || (!ownTextInput && !IsUsableTarget(target)) || !MayPublish()) return;

        // This preserves the epoch and the list already building for this press. Close, settings,
        // construction and panel suppression can all reenter before the native show boundary.
        CloseBar(keepWarmUp: true);
        if (!MayPublish()) return;
        if (!_settings().NativeFloatingEnabled || !MayPublish()) return;

        var bar = _preparedBar;
        _preparedBar = null;
        bar ??= new FloatingActionBarWindow();
        if (!MayPublish())
        {
            bar.Close();
            return;
        }

        TrackBar(bar);
        _lastAnchor = point;
        _pointerLeftAtMs = 0;
        // Once tracked, a normal Up can happen during Show without revoking this pair.
        bool OwnsBar() => IsCurrentGesture(epoch, target, ownTextInput) && ReferenceEquals(_bar, bar);
        _ = GetGestureRowsAsync(epoch, target, ownTextInput, WarmUpToken);
        if (!OwnsBar()) return;

        if (ownTextInput)
        {
            var panelHold = _suppressPanelHide?.Invoke();
            if (!OwnsBar())
            {
                panelHold?.Dispose();
                return;
            }
            _panelHold = panelHold;
        }

        _showBar(bar, point);
        // A crossing during Show already invalidated this pair. Never restart its work.
        if (!OwnsBar()) return;
        InstallOutsideClickHook();
        _autoHideTimer.Start();

        // The press-to-visible span is the number worth watching: the first gesture of a session
        // pays for both windows' XAML/template/JIT work and for the first query, and this line is
        // how much of that landed on the user's hold.
        AppLog.Write(
            $"Floating bar shown ({(fromHold ? "hold" : "drag")}) at +{_clock.ElapsedMilliseconds - _pressAtMs} ms after press");

        // Build the list window now if the hold was too short to have started it. The hover expand
        // is then a position + Show — that is what makes it feel instant instead of a window
        // construction on the hover path.
        if (!_prepareKicked)
        {
            _prepareKicked = true;
            _ = PrepareListAsync(_pressEpoch, _target, _targetIsOwnTextInput);
        }
        else if (_preparedList is { } prepared)
        {
            // Already prepared during the hold: render it once now, while the pointer is travelling
            // to the bar. Doing this during the hold delayed the button-up and killed the gesture
            // (measured), so it is deferred to here. The point matters: it puts the window on the
            // monitor that will show it, so WPF resolves that monitor's DPI.
            prepared.WarmRender(point);
        }
    }

    private void TrackBar(FloatingActionBarWindow bar)
    {
        _bar = bar;
        _buttonHoverConsumed = false;
        _hoverOpenedAtMs = null;

        bar.InputMilliseconds = _inputMilliseconds;
        bar.ClipboardRequested += sender =>
        {
            if (ReferenceEquals(_bar, sender) && sender.IsExpanded && sender.RequestMouseDownAtMs is { } pressed
                && _hoverOpenedAtMs is { } opened && pressed - opened <= HoverClickMergeMs)
            {
                // A poll can also observe entry during the press. In either order the first
                // click confirms that opening. The next one toggles even while rows are pending.
                _hoverOpenedAtMs = null;
                return;
            }
            OnClipboardRequested(sender);
        };
        bar.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_bar, bar))
            {
                return;
            }

            _bar = null;
            CloseBar();
        };
    }

    /// <summary>
    /// Warms the compact list off the hover path: resolves the prefetch, constructs the window and
    /// lets it build its first rows. Failures are logged and ignored — a hover without a prepared
    /// window still works, it just pays the construction cost.
    /// </summary>
    private Task PrepareListAsync()
        => PrepareListAsync(_pressEpoch, _target, _targetIsOwnTextInput);

    private Task PrepareListAsync(int epoch, IntPtr target, bool ownTextInput)
        => GetPreparedListAsync(epoch, target, ownTextInput);

    private Task<IFloatingCompactListPresentation?> GetPreparedListAsync(int epoch, IntPtr target, bool ownTextInput)
    {
        if (!IsCurrentGesture(epoch, target, ownTextInput))
            return Task.FromResult<IFloatingCompactListPresentation?>(null);
        if (_preparation is { } existing) return existing;
        // Publish the shared preparation before any possibly reentrant repository/window code.
        var completion = new TaskCompletionSource<IFloatingCompactListPresentation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _preparation = completion.Task;
        _ = CompletePreparationAsync(completion, epoch, target, ownTextInput, WarmUpToken);
        return completion.Task;
    }

    private async Task CompletePreparationAsync(TaskCompletionSource<IFloatingCompactListPresentation?> completion,
        int epoch, IntPtr target, bool ownTextInput, CancellationToken cancellationToken)
    {
        try
        {
            completion.SetResult(await PrepareListCoreAsync(epoch, target, ownTextInput, cancellationToken).ConfigureAwait(true));
        }
        catch (Exception ex)
        {
            completion.SetException(ex);
        }
    }

    private async Task<IFloatingCompactListPresentation?> PrepareListCoreAsync(
        int epoch, IntPtr target, bool ownTextInput, CancellationToken cancellationToken)
    {
        IFloatingCompactListPresentation? list = null;
        var listClosed = false;
        try
        {
            var prefetch = GetGestureRowsAsync(epoch, target, ownTextInput, cancellationToken);
            var rows = await prefetch.WaitAsync(cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested || !IsCurrentGesture(epoch, target, ownTextInput))
                return null;
            if (_list is not null) return _list;
            if (_preparedList is not null) return _preparedList;

            list = CreateListWindow();
            list.Closed += (_, _) => listClosed = true;
            if (cancellationToken.IsCancellationRequested || !IsCurrentGesture(epoch, target, ownTextInput))
            {
                list.Close();
                return null;
            }
            _preparedList = list;
            list.SetPasteContext(GestureOrigin(epoch, target, ownTextInput), sender: null);
            // Always pass resolved rows. Compact's legacy null-payload query is not used here.
            await list.PrepareAsync(target, rows).ConfigureAwait(true);
            var stillOwned = ReferenceEquals(_preparedList, list) || ReferenceEquals(_list, list);
            if (cancellationToken.IsCancellationRequested || !IsCurrentGesture(epoch, target, ownTextInput) || !stillOwned)
            {
                if (ReferenceEquals(_preparedList, list)) _preparedList = null;
                if (!listClosed) list.Close();
                return null;
            }

            if (ReferenceEquals(_preparedList, list) && _bar is not null && _lastAnchor is { } anchor)
                list.WarmRender(anchor);
            return list;
        }
        catch (OperationCanceledException)
        {
            // Closing a gesture cancels its subscription; an uncancelable query keeps its actual slot.
        }
        catch (Exception ex)
        {
            AppLog.Error("Prepare floating list", ex);
        }

        if (list is not null && !listClosed)
        {
            if (ReferenceEquals(_preparedList, list)) _preparedList = null;
            if (ReferenceEquals(_list, list))
            {
                _list = null;
                if (_bar is not null) _bar.IsExpanded = false;
            }
            try { list.Close(); }
            catch (Exception ex) { AppLog.Error("Close failed prepared floating list", ex); }
        }
        return null;
    }

    private IFloatingCompactListPresentation CreateListWindow()
    {
        // Default construction still creates the same coordinator-managed compact window.
        var list = _createListPresentation();
        list.Closed += (_, _) =>
        {
            if (ReferenceEquals(_list, list))
            {
                _list = null;
                _preparation = null;
                if (_bar is not null) _bar.IsExpanded = false;
            }

            if (ReferenceEquals(_preparedList, list))
            {
                _preparedList = null;
                _preparation = null;
            }
        };
        return list;
    }

    private void OnClipboardRequested(FloatingActionBarWindow bar)
    {
        // An already-queued request from a closed instance cannot toggle the next pair.
        if (_disposed || !ReferenceEquals(_bar, bar)) return;
        // A click/keyboard request also consumes the current hover, so its failure or explicit
        // close cannot be immediately undone by the next stationary-pointer observation.
        _buttonHoverConsumed = true;
        _hoverOpenedAtMs = null;
        if (_list is { IsVisible: true } || _expandCancellation is not null)
        {
            // A second click also cancels an expand that is still waiting for the shared rows.
            CloseList();
            return;
        }

        ExpandList(bar);
    }

    private void ExpandList(FloatingActionBarWindow bar)
    {
        // Only a new explicit expand retires a failed owner. Successful rows and live work stay
        // shared; replacement queries must re-enter the scheduler rather than bypass its slot.
        if (_prefetch is { IsFaulted: true } or { IsCanceled: true })
        {
            _prefetch = null;
            _preparation = null;
        }
        else if (_preparation is { IsCompletedSuccessfully: true } preparation && preparation.Result is null)
        {
            _preparation = null;
        }

        var epoch = _pressEpoch;
        var target = _target;
        var ownTextInput = _targetIsOwnTextInput;
        var expansion = CancellationTokenSource.CreateLinkedTokenSource(_gestureCancellation.Token);
        _expandCancellation = expansion;
        bar.IsExpanded = true;
        _ = ShowListAsync(bar, epoch, target, ownTextInput, expansion);
    }

    /// <summary>Freeze the query key before awaiting; startup and gestures use the same scheduler.</summary>
    private Task<IReadOnlyList<ClipItem>> PrefetchRowsAsync(CancellationToken cancellationToken)
    {
        return _prefetchScheduler.SubscribeAsync(CompactPanelWindow.MaxRowsCeiling, cancellationToken);
    }

    private Task<IReadOnlyList<ClipItem>> GetGestureRowsAsync(int epoch, IntPtr target, bool ownTextInput,
        CancellationToken cancellationToken)
    {
        if (_prefetch is { } existing) return existing;
        var rows = PrefetchRowsAsync(cancellationToken);
        if (!cancellationToken.IsCancellationRequested && IsCurrentGesture(epoch, target, ownTextInput))
            _prefetch ??= rows;
        return rows;
    }

    private async Task ShowListAsync(FloatingActionBarWindow bar, int epoch, IntPtr target,
        bool ownTextInput, CancellationTokenSource expansion)
    {
        var cancellationToken = expansion.Token;
        bool IsCurrentExpand() => !cancellationToken.IsCancellationRequested
            && IsCurrentGesture(epoch, target, ownTextInput) && ReferenceEquals(_bar, bar)
            && ReferenceEquals(_expandCancellation, expansion);
        try
        {
            var started = _clock.ElapsedMilliseconds;
            var prefetch = GetGestureRowsAsync(epoch, target, ownTextInput, WarmUpToken);
            var rows = await prefetch.WaitAsync(cancellationToken).ConfigureAwait(true);
            if (!IsCurrentExpand()) return;
            var list = await GetPreparedListAsync(epoch, target, ownTextInput)
                .WaitAsync(cancellationToken).ConfigureAwait(true);
            if (list is null || !IsCurrentExpand()) return;
            if (ReferenceEquals(_preparedList, list)) _preparedList = null;
            else if (!ReferenceEquals(_list, list)) return;
            _list = list;
            bool CurrentPair() => IsCurrentGesture(epoch, target, ownTextInput)
                && ReferenceEquals(_bar, bar) && ReferenceEquals(_list, list);
            var sender = FloatingPasteSender.Create(bar, list.NativeWindow, CurrentPair);
            list.SetPasteContext(GestureOrigin(epoch, target, ownTextInput), sender);
            if (!IsCurrentExpand() || !CurrentPair()) return;
            var ownTarget = ownTextInput ? _insertIntoOwnTextInput : null;
            await list.ShowBelowAsync(bar, target, rows, ownTarget).ConfigureAwait(true);
            if (!IsCurrentExpand() || !ReferenceEquals(_list, list)) return;
            var elapsed = _clock.ElapsedMilliseconds - started;
            AppLog.Write($"Floating bar: compact list shown in {elapsed} ms (visible={list.IsVisible}, {list.ActualWidth:0}x{list.ActualHeight:0})");
        }
        catch (OperationCanceledException)
        {
            // Only this expand stops waiting. The gesture's warm-up still owns its subscription.
        }
        catch (Exception ex)
        {
            AppLog.Error("Show floating list", ex);
            if (IsCurrentExpand()) CloseList();
        }
        finally
        {
            if (ReferenceEquals(_expandCancellation, expansion))
            {
                _expandCancellation = null;
                expansion.Dispose();
                if (ReferenceEquals(_bar, bar) && _list is null) bar.IsExpanded = false;
            }
        }
    }

    /// <summary>
    /// One actual repository call and one replaceable latest request. Canceling a subscription
    /// never releases the running slot: only the repository task's real terminal state does.
    /// </summary>
    private sealed class PrefetchScheduler(IClipRepository repository) : IDisposable
    {
        private readonly object _gate = new();
        private PrefetchWork? _running;
        private PrefetchWork? _latest;
        private bool _disposed;

        public Task<IReadOnlyList<ClipItem>> SubscribeAsync(int limit, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<IReadOnlyList<ClipItem>>(cancellationToken);
            PrefetchWork work;
            PrefetchWork? displaced = null;
            var start = false;
            lock (_gate)
            {
                if (_disposed)
                    return Task.FromCanceled<IReadOnlyList<ClipItem>>(new CancellationToken(true));
                // All/null is the only query shape here; limit is frozen before any await.
                // Finished or retired work is never a cache hit for a new gesture.
                if (_running is { Retired: false, Finished: false } running && running.Limit == limit)
                    work = running;
                else if (_latest is { Retired: false, Finished: false } latest && latest.Limit == limit)
                    work = latest;
                else
                {
                    work = new PrefetchWork(limit);
                    if (_running is null)
                    {
                        _running = work;
                        start = true;
                    }
                    else
                    {
                        displaced = _latest;
                        if (displaced is not null) displaced.Retired = displaced.Finished = true;
                        _latest = work;
                    }
                }
                work.Subscribers++;
            }

            if (displaced is not null)
            {
                displaced.Result.TrySetCanceled();
                displaced.Cancel();
                displaced.DisposeCancellation();
            }
            var subscription = AwaitSharedAsync(work, cancellationToken);
            if (start) _ = RunWorkAsync(work);
            return subscription;
        }

        private async Task<IReadOnlyList<ClipItem>> AwaitSharedAsync(
            PrefetchWork work, CancellationToken cancellationToken)
        {
            using var subscription = new PrefetchSubscription(this, work);
            using var registration = cancellationToken.Register(subscription.Dispose);
            return await work.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private void Release(PrefetchWork work)
        {
            var disposePending = false;
            lock (_gate)
            {
                if (--work.Subscribers != 0 || work.Finished) return;
                work.Retired = true;
                if (ReferenceEquals(_latest, work))
                {
                    _latest = null;
                    work.Finished = true;
                    disposePending = true;
                }
                // _running deliberately remains reserved even if this was its last subscriber.
            }
            work.Result.TrySetCanceled();
            work.Cancel();
            if (disposePending) work.DisposeCancellation();
        }

        private async Task RunWorkAsync(PrefetchWork work)
        {
            try
            {
                var token = work.Cancellation.Token;
                token.ThrowIfCancellationRequested();
                var rows = await CompactPanelWindow.LoadRowsAsync(repository, work.Limit, token).ConfigureAwait(false);
                work.Result.TrySetResult(rows);
            }
            catch (OperationCanceledException) { work.Result.TrySetCanceled(); }
            catch (Exception ex) { work.Result.TrySetException(ex); }
            finally
            {
                PrefetchWork? next = null;
                lock (_gate)
                {
                    work.Finished = true;
                    if (ReferenceEquals(_running, work))
                    {
                        _running = null;
                        if (!_disposed && _latest is { Retired: false, Subscribers: > 0 } pending)
                        {
                            next = pending;
                            _running = pending;
                        }
                        _latest = null;
                    }
                }
                work.DisposeCancellation();
                if (next is not null) _ = RunWorkAsync(next);
            }
        }

        public void Dispose()
        {
            PrefetchWork? running;
            PrefetchWork? pending;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                running = _running;
                if (running is not null) running.Retired = true;
                pending = _latest;
                _latest = null;
                if (pending is not null) pending.Retired = pending.Finished = true;
            }
            if (running is not null)
            {
                running.Result.TrySetCanceled();
                running.Cancel(); // Keep its CTS and slot until RunWorkAsync actually finishes.
            }
            if (pending is not null)
            {
                pending.Result.TrySetCanceled();
                pending.Cancel();
                pending.DisposeCancellation();
            }
        }

        private sealed class PrefetchWork(int limit)
        {
            private readonly object _cancellationGate = new();
            private bool _cancellationDisposed;
            public int Limit { get; } = limit;
            public CancellationTokenSource Cancellation { get; } = new();
            public TaskCompletionSource<IReadOnlyList<ClipItem>> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Subscribers { get; set; }
            public bool Retired { get; set; }
            public bool Finished { get; set; }

            public void Cancel()
            {
                lock (_cancellationGate)
                {
                    if (_cancellationDisposed) return;
                    try { Cancellation.Cancel(); }
                    catch (AggregateException ex) { AppLog.Error("Cancel floating prefetch", ex); }
                }
            }

            public void DisposeCancellation()
            {
                lock (_cancellationGate)
                {
                    if (_cancellationDisposed) return;
                    _cancellationDisposed = true;
                    Cancellation.Dispose();
                }
            }
        }

        private sealed class PrefetchSubscription(PrefetchScheduler owner, PrefetchWork work) : IDisposable
        {
            private int _released;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release(work);
            }
        }
    }

    private void InstallOutsideClickHook()
    {
        _outsideClick?.Dispose();
        if (_bar is null)
        {
            return;
        }

        var bar = _bar;
        var epoch = _pressEpoch;
        bool IsCurrentPair() => !_disposed && epoch == _pressEpoch && ReferenceEquals(_bar, bar);
        _outsideClick = OutsideClickHook.StartForPopup(
            IsCurrentPair,
            (x, y) => IsCurrentPair() && (IsInside(bar, x, y) || IsInside(_list?.NativeWindow, x, y)),
            () =>
            {
                if (!IsCurrentPair()) return;
                AppLog.Write("Floating bar closed by outside click");
                CloseBar();
            });
    }

    private static bool IsInside(Window? window, int x, int y)
    {
        if (window is null)
        {
            return false;
        }

        if (HistoryHoverPreview.ContainsPoint(window, x, y)) return true;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    private void OnAutoHideTick()
    {
        if (_disposed)
        {
            return;
        }

        if (_bar is null && _list is null)
        {
            _autoHideTimer.Stop();
            return;
        }

        if (_list?.NativeWindow is CompactPanelWindow { IsPasting: true })
        {
            _pointerLeftAtMs = 0;
            return;
        }

        var overBar = _bar?.IsPointerOver == true;
        var overList = _list?.IsPointerOver == true;
        if (overBar || overList)
        {
            _pointerLeftAtMs = 0;
        }

        // Hover-to-expand is polled rather than driven by WPF MouseEnter: these windows can be
        // shown under a stationary pointer (no enter event) and a non-activating window does not
        // reliably route mouse messages. Polling the cursor is deterministic.
        //
        // No dwell: the pointer is already on the button by the time this runs, and any delay
        // reads as lag. The 16 ms tick is the only latency left.
        // Fallback for a pointer that does not move (raw input sends nothing then): report the
        // same button observation as PointerMoved, including exits while a list is expanded.
        if (_bar is { } bar)
        {
            OnButtonHoverObserved(bar, bar.IsPointerOverButton);
        }

        if (overBar || overList)
        {
            return;
        }

        // A held movement outside the radius closes immediately via its Raw Input event;
        // this timeout still applies when the pointer simply stays away from the pair.
        if (_pointerLeftAtMs == 0)
        {
            _pointerLeftAtMs = _clock.ElapsedMilliseconds;
            return;
        }

        var limit = Math.Max(300, _settings().FloatingAutoHideMs);
        if (_clock.ElapsedMilliseconds - _pointerLeftAtMs >= limit)
        {
            AppLog.Write("Floating bar closed after the pointer left");
            CloseBar();
        }
    }

    /// <summary>Why a target is refused: self, elevated (when we are not), fullscreen, excluded.</summary>
    private bool IsUsableTarget(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (NativeMethods.GetWindowThreadProcessId(hwnd, out var processId) == 0
            || processId == 0 || processId == Environment.ProcessId || !_pasteService.CanProbeForeground(hwnd))
        {
            return false;
        }

        if (IsForegroundFullScreen(hwnd))
        {
            return false;
        }

        var name = NativeMethods.GetProcessName(hwnd);
        return !IsExcludedProcess(name, _settings());
    }

    internal static bool IsExcludedProcess(string? name, AppSettings settings)
        => ClipboardSourcePolicy.IsExcluded(name, settings);

    private static bool IsForegroundFullScreen(IntPtr hwnd)
    {
        // The desktop (Progman, or a WorkerW when a wallpaper engine runs) spans every monitor, so
        // the size test below reads it as a full-screen app and the gesture never fired anywhere on
        // the desktop — the rename case included. The desktop is the opposite of full-screen media.
        var className = NativeMethods.ClassNameOf(hwnd);
        if (className is "Progman" or "WorkerW")
        {
            return false;
        }

        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        var info = new NativeMethods.MonitorInfo
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var monitorWidth = info.Monitor.Right - info.Monitor.Left;
        var monitorHeight = info.Monitor.Bottom - info.Monitor.Top;
        return width >= monitorWidth && height >= monitorHeight;
    }

    private void CloseList(bool keepPrepared = false)
        => CloseDetachedList(DetachList(keepPrepared), _bar);

    private (IFloatingCompactListPresentation? List, IFloatingCompactListPresentation? Prepared,
        CancellationTokenSource? Expansion) DetachList(bool keepPrepared)
    {
        var detached = (_list, keepPrepared ? null : _preparedList, _expandCancellation);
        _list = null;
        if (!keepPrepared) _preparedList = null;
        _expandCancellation = null;
        if (detached.Item1 is not null || detached.Item2 is not null) _preparation = null;
        return detached;
    }

    private static void CloseDetachedList((IFloatingCompactListPresentation? List,
        IFloatingCompactListPresentation? Prepared, CancellationTokenSource? Expansion) detached,
        FloatingActionBarWindow? bar)
    {
        if (bar is not null) bar.IsExpanded = false;
        CancelAndDispose(detached.Expansion);
        try { detached.List?.Close(); }
        catch (Exception ex) { AppLog.Error("Close floating list", ex); }
        try { detached.Prepared?.Close(); }
        catch (Exception ex) { AppLog.Error("Close prepared floating list", ex); }
    }

    private CancellationToken WarmUpToken => (_warmUpCancellation ??=
        CancellationTokenSource.CreateLinkedTokenSource(_gestureCancellation.Token)).Token;

    private CancellationTokenSource? DetachWarmUp()
    {
        var cancellation = _warmUpCancellation;
        _warmUpCancellation = null;
        _prepareKicked = false;
        _prefetch = null;
        _preparation = null;
        return cancellation;
    }

    private static void CancelAndDispose(CancellationTokenSource? cancellation)
    {
        if (cancellation is null) return;
        try { cancellation.Cancel(); }
        catch (AggregateException ex) { AppLog.Error("Cancel floating gesture work", ex); }
        finally { cancellation.Dispose(); }
    }

    private void CloseBar(bool keepWarmUp = false)
    {
        CancellationTokenSource? gesture = null;
        CancellationTokenSource? warmUp = null;
        if (!keepWarmUp)
        {
            ++_pressEpoch;
            _gestureOrigin = null;
            gesture = _gestureCancellation;
            _gestureCancellation = new CancellationTokenSource();
            warmUp = DetachWarmUp();
            _gestureTimer.Stop();
        }

        // Detach this generation before Cancel, Window.Close or a hold lease calls back into us.
        // A reentrant press/pair must not be closed by the remainder of the old teardown.
        var bar = _bar;
        var lists = DetachList(keepWarmUp);
        var outsideClick = _outsideClick;
        var panelHold = _panelHold;
        _bar = null;
        _outsideClick = null;
        _panelHold = null;
        _autoHideTimer.Stop();
        _pointerLeftAtMs = 0;

        CancelAndDispose(gesture);
        CancelAndDispose(warmUp);
        CloseDetachedList(lists, bar);
        try { bar?.Close(); }
        catch (Exception ex) { AppLog.Error("Close floating bar", ex); }
        outsideClick?.Dispose();
        panelHold?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCancellation.Cancel();
        _gestureTimer.Stop();
        _autoHideTimer.Stop();

        if (_rawInput is not null)
        {
            _rawInput.LeftButtonDown -= OnLeftButtonDown;
            _rawInput.LeftButtonUp -= OnLeftButtonUp;
            _rawInput.HeldMovementObserved -= OnHeldMovementObserved;
            _rawInput.PointerMoved -= OnPointerMoved;
            _rawInput.Dispose();
            _rawInput = null;
        }

        CloseBar();
        _prefetchScheduler.Dispose();
        _gestureCancellation.Cancel();
        _gestureCancellation.Dispose();
        _lifetimeCancellation.Dispose();

        // The startup bar that no gesture ever claimed.
        if (_preparedBar is { } prepared)
        {
            _preparedBar = null;
            try
            {
                prepared.Close();
            }
            catch (Exception ex)
            {
                AppLog.Error("Close prepared floating bar", ex);
            }
        }
    }
}
