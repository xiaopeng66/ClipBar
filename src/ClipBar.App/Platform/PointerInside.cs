using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace ClipBar.App.Platform;

/// <summary>Physical-point hit testing, independent of WPF capture and IsMouseOver.</summary>
internal static class PointerInside
{
    public static bool Element(FrameworkElement element)
        => NativeMethods.GetCursorPos(out var point) && Element(element, new Point(point.X, point.Y));

    internal static IntPtr WindowHandle(FrameworkElement element)
        => (PresentationSource.FromVisual(element) as HwndSource)?.Handle ?? IntPtr.Zero;

    internal static bool HistoryRow(FrameworkElement row)
        => NativeMethods.GetCursorPos(out var point) && HistoryRow(row, new Point(point.X, point.Y));

    internal static bool HistoryRow(FrameworkElement row, Point screenPoint)
        => HistoryRow(row, screenPoint, NativeWindowAt);

    internal static bool HistoryRow(FrameworkElement row, Point screenPoint, Func<Point, IntPtr> windowAt)
        => HitRow(row, screenPoint, windowAt, bodyOnly: false);

    internal static bool HistoryRowBody(FrameworkElement row)
        => NativeMethods.GetCursorPos(out var point)
            && HistoryRowBody(row, new Point(point.X, point.Y), NativeWindowAt);

    internal static bool HistoryRowBody(FrameworkElement row, Point screenPoint, Func<Point, IntPtr> windowAt)
        => HitRow(row, screenPoint, windowAt, bodyOnly: true);

    private static bool HitRow(FrameworkElement row, Point screenPoint, Func<Point, IntPtr> windowAt, bool bodyOnly)
    {
        if (!row.IsVisible || !row.IsEnabled || !row.IsHitTestVisible || row.ActualWidth <= 0 || row.ActualHeight <= 0
            || !double.IsFinite(screenPoint.X) || !double.IsFinite(screenPoint.Y)
            || PresentationSource.FromVisual(row) is not HwndSource { RootVisual: UIElement root } source)
            return false;

        try
        {
            // First reject other HWNDs (including popup/child overlays at identical coordinates).
            // A WPF-only root hit test cannot see a window covering this panel.
            if (source.Handle == IntPtr.Zero || windowAt(screenPoint) != source.Handle) return false;
            // The root applies scroll viewports and all ancestor clips, unlike a row rectangle
            // or a hit test scoped to the captured row. Inline controls are not row-body actions.
            for (var hit = root.InputHitTest(root.PointFromScreen(screenPoint)) as DependencyObject;
                hit is not null; hit = ElementTree.ParentOf(hit))
            {
                if (ReferenceEquals(hit, row)) return true;
                if (bodyOnly && hit is ButtonBase or ScrollBar or Thumb or TextBoxBase) return false;
            }
        }
        catch (InvalidOperationException)
        {
            // The presentation source may disappear between capture loss and hit testing.
        }
        return false;
    }

    private static IntPtr NativeWindowAt(Point point)
    {
        if (point.X < int.MinValue || point.X > int.MaxValue || point.Y < int.MinValue || point.Y > int.MaxValue)
            return IntPtr.Zero;
        return NativeMethods.WindowFromPoint(new NativeMethods.Point((int)point.X, (int)point.Y));
    }

    // WM_MOUSEACTIVATE is sent; GetMessagePos/Time can describe a different queued message.
    // Use the live HWND + clipped root hit only as a candidate. Routed Down and Up must
    // independently hit this same row; a moved pointer cannot authorize a different row.
    internal static object? HistoryPressSource(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.GetCursorPos(out var live)
            || HwndSource.FromHwnd(hwnd)?.RootVisual is not UIElement root) return null;
        var point = new Point(live.X, live.Y);
        if (NativeWindowAt(point) != hwnd) return null;
        try { return root.InputHitTest(root.PointFromScreen(point)); }
        catch (InvalidOperationException) { return null; }
    }

    internal static bool LeftButtonDown() => NativeMethods.IsKeyPhysicallyDown(GetAsyncKeyState(0x01));

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    private static bool Element(FrameworkElement element, Point point)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        try
        {
            var topLeft = element.PointToScreen(new Point(0, 0));
            var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            return point.X >= Math.Min(topLeft.X, bottomRight.X) && point.X <= Math.Max(topLeft.X, bottomRight.X)
                && point.Y >= Math.Min(topLeft.Y, bottomRight.Y) && point.Y <= Math.Max(topLeft.Y, bottomRight.Y);
        }
        catch (InvalidOperationException) { return false; }
    }
}
