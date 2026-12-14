using System.Windows.Interop;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>
/// Feeds the floating bar from Raw Input addressed to the hidden panel's HWND. The WPF thread
/// filter only observes queue points for that HWND; the window hook decodes the packet without
/// handling the message or intercepting the target application's input.
/// </summary>
public sealed class RawMouseInputService : IDisposable
{
    private readonly HwndSource _source;
    private readonly HwndSourceHook _hook;
    private readonly RawMouseQueuedMessage _queue;
    private readonly RawMousePacketRouter _packets = new();
    private bool _disposed;
    private bool _loggedFirstPacket;
    private bool _loggedMissingPoint;

    private RawMouseInputService(HwndSource source, IntPtr hwnd)
    {
        _source = source;
        _queue = new RawMouseQueuedMessage(hwnd);
        _hook = WndProc;
        _source.AddHook(_hook);
        ComponentDispatcher.ThreadFilterMessage += ObserveThreadMessage;
    }

    // Button edges still reach the recogniser without an event position. It can end a press but
    // cannot start a new position-dependent gesture or probe selection from an unknown point.
    internal event Action<ScreenPoint?>? LeftButtonDown
    {
        add => _packets.LeftButtonDown += value;
        remove => _packets.LeftButtonDown -= value;
    }

    internal event Action<ScreenPoint?>? LeftButtonUp
    {
        add => _packets.LeftButtonUp += value;
        remove => _packets.LeftButtonUp -= value;
    }

    internal event Action<ScreenPoint?, bool>? HeldMovementObserved
    {
        add => _packets.HeldMovementObserved += value;
        remove => _packets.HeldMovementObserved -= value;
    }

    /// <summary>Effective movement with no button held, for immediate hover observation.</summary>
    public event Action<ScreenPoint>? PointerMoved
    {
        add => _packets.PointerMoved += value;
        remove => _packets.PointerMoved -= value;
    }

    /// <summary>
    /// Attaches to <paramref name="hwnd"/>. Returns null on registration failure, leaving the
    /// feature off and the rest of ClipBar unaffected.
    /// </summary>
    public static RawMouseInputService? TryAttach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        var source = HwndSource.FromHwnd(hwnd);
        if (source is null)
        {
            return null;
        }

        if (!RawInputInterop.RegisterMouse(hwnd))
        {
            AppLog.Write("Raw Input registration failed; native floating bar stays off");
            return null;
        }

        return new RawMouseInputService(source, hwnd);
    }

    private void ObserveThreadMessage(ref MSG message, ref bool handled)
    {
        // Despite the keyboard wording on ThreadFilterMessage, WPF v10.0.0 (72ca82c7)
        // Dispatcher.PushFrameImpl calls RaiseThreadMessage before DispatchMessage for every
        // message it dequeues. ComponentDispatcherThread invokes the filter without a key check.
        _queue.Observe(message, handled);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != RawInputInterop.WmInput || _disposed)
        {
            return IntPtr.Zero;
        }

        var timing = FilterSwitchTiming.Current;
        var started = timing?.Now() ?? 0;
        timing?.Record(FilterSwitchTimingStage.RawInputEnter, message: RawInputInterop.WmInput);
        try
        {
            var queued = _queue.Take(hwnd, msg, wParam, lParam);
            if (!RawInputInterop.TryReadMouse(lParam, out var packet))
            {
                return IntPtr.Zero;
            }

            if (!_loggedFirstPacket)
            {
                _loggedFirstPacket = true;
                AppLog.Write("Raw Input: first mouse packet received");
            }

            if (queued is { } message)
            {
                // MSG.pt is a screen point at posting (physical pixels in our PerMonitorV2 app).
                // Extend the 32-bit message uptime around the current uptime to handle tick wrap.
                var now = Environment.TickCount64;
                var postedAt = now + unchecked(message.time - (int)now);
                _packets.Process(packet, new ScreenPoint(message.pt_x, message.pt_y), postedAt);
            }
            else
            {
                if (!_loggedMissingPoint)
                {
                    _loggedMissingPoint = true;
                    AppLog.Write("Raw Input: no matching queued WM_INPUT point; distance is unavailable for these packets");
                }
                // A different pump may not raise the filter. A live cursor read could already be
                // after Up; raw counts are not pixels. Neither is a replacement for the queue point.
                _packets.Process(packet, null);
            }

            return IntPtr.Zero;
        }
        finally
        {
            timing?.Record(FilterSwitchTimingStage.RawInputExit, message: RawInputInterop.WmInput,
                durationTicks: timing.DurationSince(started));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ComponentDispatcher.ThreadFilterMessage -= ObserveThreadMessage;
        _source.RemoveHook(_hook);
        if (!RawInputInterop.RemoveMouse())
        {
            AppLog.Write("Raw Input unregistration failed; input remains registered until process exit");
        }
    }
}

/// <summary>One candidate from the current WPF message dispatch, never a last-position cache.</summary>
internal sealed class RawMouseQueuedMessage(IntPtr targetHwnd)
{
    private MSG? _pending;

    internal void Observe(MSG message, bool handled)
        => _pending = !handled && message.hwnd == targetHwnd && message.message == RawInputInterop.WmInput
            ? message : null;

    internal MSG? Take(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam)
    {
        var pending = _pending;
        _pending = null;
        return pending is { } queued && queued.hwnd == hwnd && queued.message == message
            && queued.wParam == wParam && queued.lParam == lParam ? queued : null;
    }
}

/// <summary>Ordered packet interpretation, separate from HWND registration and queue observation.</summary>
internal sealed class RawMousePacketRouter
{
    private bool _held;
    private long _buttonVersion;
    private long? _latestPostedAt;
    private ScreenPoint? _lastPoint;
    private readonly Dictionary<IntPtr, (ushort Flags, int X, int Y)> _absolute = new();
    internal event Action<ScreenPoint?>? LeftButtonDown;
    internal event Action<ScreenPoint?>? LeftButtonUp;
    internal event Action<ScreenPoint?, bool>? HeldMovementObserved;
    internal event Action<ScreenPoint>? PointerMoved;

    internal void Process(RawInputInterop.MousePacket packet, ScreenPoint? point, long? postedAt = null)
    {
        if (postedAt is { } time)
        {
            if (_latestPostedAt is { } previous && time < previous) return;
            _latestPostedAt = time;
        }

        var down = RawInputInterop.IsLeftDown(packet.ButtonFlags);
        var up = RawInputInterop.IsLeftUp(packet.ButtonFlags);
        var rawMoved = HasMovement(packet);
        var pointMoved = !down && point is { } position && _lastPoint is { } last && last != position;
        if (point is not null || down) _lastPoint = point;
        var version = _buttonVersion;

        // One packet can carry all three; evaluate its own point before releasing. Handlers can
        // pump messages. A newer button edge supersedes the unprocessed remainder of this packet.
        if (down)
        {
            _held = true;
            version = ++_buttonVersion;
            LeftButtonDown?.Invoke(point);
        }
        if (version != _buttonVersion) return;
        if (rawMoved || pointMoved)
        {
            if (_held) HeldMovementObserved?.Invoke(point, rawMoved);
            else if (point is { } hoverPoint) PointerMoved?.Invoke(hoverPoint);
        }
        if (version != _buttonVersion || !up || !_held) return;
        _held = false;
        ++_buttonVersion;
        LeftButtonUp?.Invoke(point);
    }

    private bool HasMovement(RawInputInterop.MousePacket packet)
    {
        if ((packet.Flags & 1) == 0) return packet.LastX != 0 || packet.LastY != 0;
        var current = (Flags: (ushort)(packet.Flags & 3), X: packet.LastX, Y: packet.LastY);
        var known = _absolute.TryGetValue(packet.Device, out var previous);
        // Keep device identities bounded across hot-plugged absolute devices. A new coordinate
        // space establishes a baseline rather than interpreting its nonzero origin as movement.
        if (!known && _absolute.Count >= 32) _absolute.Clear();
        _absolute[packet.Device] = current;
        return known && previous.Flags == current.Flags && (previous.X != current.X || previous.Y != current.Y);
    }
}
