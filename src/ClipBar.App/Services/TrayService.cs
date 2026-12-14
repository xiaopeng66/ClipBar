using ClipBar.App.Localization;
using System.Windows;
using ClipBar.App.Platform;
using Hardcodet.Wpf.TaskbarNotification;

namespace ClipBar.App.Services;

public sealed class TrayService : IDisposable
{
    private static string DefaultTooltip => L.Get("Tray.Tooltip");
    private static string PausedTooltip => L.Get("Tray.PausedTooltip");

    private readonly TaskbarIcon _tray;
    private readonly Action<PasteWindowSnapshot> _open;
    private readonly Action _settings;
    private readonly Action _checkUpdates;
    private readonly Action _clear;
    private readonly Action _exit;
    private readonly Func<bool> _isCapturePaused;
    private readonly Action _toggleCapture;
    private TrayMenuWindow? _menuWindow;
    private bool _disposed;

    public TrayService(
        Action<PasteWindowSnapshot> open,
        Action settings,
        Action checkUpdates,
        Action clear,
        Action exit,
        Func<bool> isCapturePaused,
        Action toggleCapture)
    {
        _open = open;
        _settings = settings;
        _checkUpdates = checkUpdates;
        _clear = clear;
        _exit = exit;
        _isCapturePaused = isCapturePaused;
        _toggleCapture = toggleCapture;

        _tray = new TaskbarIcon
        {
            ToolTipText = DefaultTooltip,
            Icon = LoadIcon(),
        };

        // Both tray routes freeze the originating window at the actual user request. The
        // panel can only start an asynchronous focus proof if that origin is still live.
        _tray.TrayLeftMouseUp += (_, _) => _open(NativePasteEnvironment.SnapshotForeground());
        _tray.TrayRightMouseUp += (_, _) => ShowMenu();
    }

    /// <summary>Reflects the capture pause in the tooltip; the menu label is rebuilt on open.</summary>
    public void UpdateCaptureState(bool paused)
        => _tray.ToolTipText = paused ? PausedTooltip : DefaultTooltip;

    /// <summary>Built on every open so the pause label reflects the current state (A2).</summary>
    private IReadOnlyList<TrayMenuEntry> BuildMenu() =>
    [
        OpenEntry(_open, NativePasteEnvironment.SnapshotForeground),
        TrayMenuEntry.Separator(),
        TrayMenuEntry.Item(_isCapturePaused() ? L.Get("Tray.Resume") : L.Get("Tray.Pause"), _toggleCapture),
        TrayMenuEntry.Item(L.Get("Common.Settings"), _settings),
        TrayMenuEntry.Item(L.Get("Tray.Updates"), _checkUpdates),
        TrayMenuEntry.Item(L.Get("Tray.Clear"), _clear),
        TrayMenuEntry.Separator(),
        TrayMenuEntry.Item(L.Get("Tray.Exit"), _exit),
    ];

    internal static TrayMenuEntry OpenEntry(Action<PasteWindowSnapshot> open, Func<PasteWindowSnapshot> snapshotForeground)
        => new(L.Get("Tray.Open"), null, Bold: true)
        {
            PrepareAction = () =>
            {
                var origin = snapshotForeground();
                return () => open(origin);
            },
        };

    public void ShowBalloon(string title, string message)
    {
        try
        {
            _tray.ShowBalloonTip(title, message, BalloonIcon.Info);
        }
        catch (Exception ex)
        {
            AppLog.Error("Show balloon", ex);
        }
    }

    /// <summary>Shows the Fluent tray menu anchored to the tray icon (falls back to the taskbar corner).</summary>
    private void ShowMenu()
    {
        _menuWindow?.Close();

        // GetCursorPos can fail (no interactive desktop yet). The old fallback was (0, 0),
        // which parked the menu in the top-left corner of the primary monitor; the tray lives
        // at the bottom right, so fall back to that work-area corner instead.
        var cursor = NativeMethods.GetCursorPos(out var point)
            ? point
            : DefaultAnchor();

        var window = TrayMenuWindow.Create(BuildMenu(), width: 0);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menuWindow, window))
            {
                _menuWindow = null;
            }
        };
        _menuWindow = window;

        // Anchor the bottom edge to the cursor so the menu opens upward like the Win11 tray menu.
        try
        {
            window.ShowAt(cursor.X, cursor.Y);
        }
        catch (Exception ex)
        {
            // Same guard as the panel-side menus: a failed show must not leak the menu window
            // or crash via the global dispatcher handler (R12-F-07).
            AppLog.Error("Show tray menu", ex);
            try
            {
                window.Close();
            }
            catch (Exception closeFailure)
            {
                AppLog.Error("Close tray menu after failed show", closeFailure);
            }
        }
    }

    /// <summary>Bottom-right corner of the primary monitor's work area, in physical pixels.</summary>
    private static NativeMethods.Point DefaultAnchor()
    {
        var info = new NativeMethods.MonitorInfo
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };

        var monitor = NativeMethods.MonitorFromPoint(
            new NativeMethods.Point(0, 0),
            NativeMethods.MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return new NativeMethods.Point(info.Work.Right - 8, info.Work.Bottom - 8);
        }

        // Last resort: the screen's working area via SystemParameters (DIPs → pixels).
        var area = SystemParameters.WorkArea;
        var scale = NativeMethods.MonitorScale(monitor);
        return new NativeMethods.Point(
            (int)(area.Right * scale) - 8,
            (int)(area.Bottom * scale) - 8);
    }

    private static System.Drawing.Icon? LoadIcon()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (resource?.Stream is null)
            {
                return null;
            }

            using var stream = resource.Stream;
            return new System.Drawing.Icon(stream);
        }
        catch (Exception ex)
        {
            AppLog.Error("Load tray icon", ex);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _menuWindow?.Close();
        _tray.Dispose();
    }
}
