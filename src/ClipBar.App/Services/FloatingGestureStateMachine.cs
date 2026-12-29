namespace ClipBar.App.Services;

/// <summary>
/// What the gesture recogniser wants the shell to do next.
/// </summary>
public enum GestureAction
{
    None,

    /// <summary>The left button was held still long enough: show the floating bar at this point.</summary>
    ShowBarFromHold,

    /// <summary>A drag-select ended: ask the selection probe, then maybe show the bar.</summary>
    ProbeSelection,
}

/// <summary>
/// Pure gesture state machine for the native floating clipboard bar.
/// <para>
/// A left press that stays put for the hold duration opens the bar, while a press that moves past
/// the drag threshold becomes a selection drag whose release asks for the selected text.
/// </para>
/// <para>
/// Deliberately free of Windows, WPF and timers: the caller feeds it raw coordinates and a
/// monotonic clock, which makes every rule testable without a desktop.
/// </para>
/// </summary>
public sealed class FloatingGestureStateMachine
{
    private enum State
    {
        Idle,
        Pressed,
        Dragging,
        HoldFired,
        HoldCanceled,
    }

    private const int DragSelectMinimumMs = 200;
    private const int FiredHoldRadiusPx = 4;

    private int _holdDurationMs;
    private int _dragThresholdPx;

    private State _state = State.Idle;
    private int _downX;
    private int _downY;
    private long _downAtMs;
    private long _dragStartedAtMs;
    private bool _holdCancelled;

    public FloatingGestureStateMachine(int holdDurationMs, int dragThresholdPx)
        => SetThresholds(holdDurationMs, dragThresholdPx);

    internal void SetThresholds(int holdDurationMs, int dragThresholdPx)
    {
        _holdDurationMs = Math.Max(50, holdDurationMs);
        _dragThresholdPx = Math.Max(1, dragThresholdPx);
    }

    /// <summary>Current state name, for tests and diagnostics.</summary>
    public string StateName => _state.ToString();

    /// <summary>Left button pressed at <paramref name="x"/>,<paramref name="y"/>.</summary>
    public void Down(int x, int y, long nowMs)
    {
        _state = State.Pressed;
        _downX = x;
        _downY = y;
        _downAtMs = nowMs;
        _dragStartedAtMs = 0;
        _holdCancelled = false;
    }

    /// <summary>
    /// Pointer moved. Returns <c>true</c> only when the independent selection threshold is
    /// crossed. Before firing, any movement revokes the hold. Afterwards, only a known physical
    /// screen point outside the fixed radius revokes it; a fired hold still consumes Up.
    /// </summary>
    public bool Move(int x, int y, long nowMs, bool movementObserved = false)
        => Move(new ScreenPoint(x, y), nowMs, movementObserved);

    internal bool Move(ScreenPoint? point, long nowMs, bool movementObserved)
    {
        if (_state is not (State.Pressed or State.HoldFired)) return false;
        if (point is not { } position)
        {
            // Unlocated raw movement can disprove a stationary press, but cannot establish distance.
            if (_state == State.Pressed && movementObserved) _holdCancelled = true;
            return false;
        }

        var deltaX = Math.Abs((long)position.X - _downX);
        var deltaY = Math.Abs((long)position.Y - _downY);
        if (_state == State.HoldFired)
        {
            // The press was stationary at firing, so its original point is also the fixed
            // trigger point. Check the axes first to bound the squared arithmetic.
            if (deltaX > FiredHoldRadiusPx || deltaY > FiredHoldRadiusPx
                || deltaX * deltaX + deltaY * deltaY > FiredHoldRadiusPx * FiredHoldRadiusPx)
            {
                _state = State.HoldCanceled;
            }
            return false;
        }

        if (movementObserved || deltaX != 0 || deltaY != 0) _holdCancelled = true;
        if (deltaX <= _dragThresholdPx && deltaY <= _dragThresholdPx) return false;
        _state = State.Dragging;
        _dragStartedAtMs = nowMs;
        return true;
    }

    /// <summary>Observes an event position and advances the hold deadline.</summary>
    public GestureAction Tick(int x, int y, long nowMs)
    {
        Move(x, y, nowMs);
        return Tick(nowMs, out _);
    }

    // A live check can disprove a stationary pending hold, but supplies neither a drag sample
    // nor any movement for a fired hold. It cannot be attributed to a queued packet.
    internal bool VetoPendingHoldAt(int x, int y)
    {
        if (!CanHold || (x == _downX && y == _downY)) return false;
        _holdCancelled = true;
        return true;
    }

    internal GestureAction Tick(long nowMs, out ScreenPoint anchor)
    {
        anchor = default;
        if (!CanHold || nowMs - _downAtMs < _holdDurationMs) return GestureAction.None;

        _state = State.HoldFired;
        anchor = new ScreenPoint(_downX, _downY);
        return GestureAction.ShowBarFromHold;
    }

    /// <summary>
    /// Left button released. Returns <see cref="GestureAction.ProbeSelection"/> for a real
    /// drag-select (moved past the threshold and held long enough), otherwise
    /// <see cref="GestureAction.None"/>.
    /// </summary>
    public GestureAction Up(long nowMs, out int x, out int y)
    {
        var action = GestureAction.None;
        if (_state == State.Dragging && nowMs - _dragStartedAtMs >= DragSelectMinimumMs)
        {
            action = GestureAction.ProbeSelection;
        }

        x = _downX;
        y = _downY;
        _state = State.Idle;
        return action;
    }

    /// <summary>Drops any in-flight gesture (disabled, target changed, excluded app).</summary>
    public void Reset() => _state = State.Idle;

    public bool IsHoldFired => _state == State.HoldFired;

    /// <summary>Only a still, not-yet-fired press may start hold preparation or show a hold bar.</summary>
    public bool CanHold => _state == State.Pressed && !_holdCancelled;

    /// <summary>True while a press or drag is in flight.</summary>
    public bool IsActive => _state != State.Idle;
}
