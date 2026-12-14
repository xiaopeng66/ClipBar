using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>Opt-in edge chaining for gutter viewers; ordinary WPF input stays in the inner viewport.</summary>
public static class GutterWheelRouting
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(GutterWheelRouting), new PropertyMetadata(false, OnChanged));

    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ScrollViewer scroll) return;
        if ((bool)args.NewValue) scroll.PreviewMouseWheel += OnPreviewMouseWheel;
        else scroll.PreviewMouseWheel -= OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || args.Delta == 0 || sender is not ScrollViewer scroll
            || NearestViewer(args.OriginalSource as DependencyObject) != scroll
            || CanScroll(scroll, args.Delta)) return;

        // WPF marks wheel handled even at a ScrollViewer's edge. Route exactly one
        // bubbling wheel event to the nearest ancestor that can move in this direction;
        // do not duplicate an interior wheel, replace ScrollInfo or affect touch/keys/UIA.
        for (var parent = ElementTree.ParentOf(scroll); parent is not null; parent = ElementTree.ParentOf(parent))
        {
            if (parent is not ScrollViewer ancestor || !CanScroll(ancestor, args.Delta)) continue;
            args.Handled = true;
            ancestor.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
            {
                RoutedEvent = Mouse.MouseWheelEvent,
                Source = ancestor,
            });
            return;
        }
    }

    private static ScrollViewer? NearestViewer(DependencyObject? source)
    {
        for (var current = source; current is not null; current = ElementTree.ParentOf(current))
            if (current is ScrollViewer scroll) return scroll;
        return null;
    }

    private static bool CanScroll(ScrollViewer scroll, int delta)
        => scroll.IsEnabled && scroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled
            && (delta > 0 ? scroll.VerticalOffset > 0 : scroll.VerticalOffset < scroll.ScrollableHeight);
}
