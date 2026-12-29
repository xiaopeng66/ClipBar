using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipBar.App.Controls;
using ClipBar.App.Platform;
using ClipBar.Core.Models;

namespace ClipBar.App.Services;

/// <summary>Verified HWND metadata in physical pixels, not evidence that a frame was presented.</summary>
internal sealed record HoverPreviewWindowSnapshot(
    IntPtr Handle, int ExtendedStyle, NativeMethods.WindowRect WindowRect,
    IntPtr Monitor, NativeMethods.Rect WorkArea, uint Dpi)
{
    internal Point Pointer { get; init; }
    internal HoverPreviewSide Side { get; init; }
    internal Rect ExpectedBounds { get; init; }
    internal bool IsWindow => Handle != IntPtr.Zero && NativeMethods.IsWindow(Handle);
    internal bool HasRequiredStyle => (ExtendedStyle & NativeMethods.WsExNoActivate) != 0
        && (ExtendedStyle & NativeMethods.WsExToolWindow) != 0;
    internal bool IsWithinWorkArea => Monitor != IntPtr.Zero && WorkArea.Right > WorkArea.Left
        && WorkArea.Bottom > WorkArea.Top && WindowRect.Left >= WorkArea.Left && WindowRect.Top >= WorkArea.Top
        && WindowRect.Right <= WorkArea.Right && WindowRect.Bottom <= WorkArea.Bottom;
}

internal readonly record struct HoverPreviewTarget(Point Pointer, IntPtr Monitor, Rect WorkArea, double Scale);

/// <summary>One lazy, non-activating reading popup per history window, not per virtual row.</summary>
public static class HistoryHoverPreview
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(HistoryHoverPreview), new PropertyMetadata(false, OnEnabledChanged));
    public static readonly DependencyProperty ItemProperty = DependencyProperty.RegisterAttached(
        "Item", typeof(ClipItem), typeof(HistoryHoverPreview), new PropertyMetadata(null, OnItemChanged));
    private static readonly DependencyProperty TrackerProperty = DependencyProperty.RegisterAttached(
        "Tracker", typeof(WindowTracker), typeof(HistoryHoverPreview), new PropertyMetadata(null));

    public static bool GetIsEnabled(Window window) => (bool)window.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(Window window, bool value) => window.SetValue(IsEnabledProperty, value);
    public static ClipItem? GetItem(DependencyObject element) => (ClipItem?)element.GetValue(ItemProperty);
    public static void SetItem(DependencyObject element, ClipItem? value) => element.SetValue(ItemProperty, value);
    public static void Cancel(Window window) => (window.GetValue(TrackerProperty) as WindowTracker)?.Cancel();

    internal static ClipItem? ReadCurrentItem(FrameworkElement element)
    {
        // Model intentionally has no blanket notifications: update only the candidate binding.
        element.GetBindingExpression(ItemProperty)?.UpdateTarget();
        return GetItem(element);
    }

    internal static bool ContainsPoint(Window window, int x, int y)
        => (window.GetValue(TrackerProperty) as WindowTracker)?.ContainsPoint(x, y) == true;
    internal static HoverPreviewWindowSnapshot? ReadSnapshot(Window window)
        => (window.GetValue(TrackerProperty) as WindowTracker)?.Snapshot;
    internal static bool IsPointerOver(Window window) => NativeMethods.GetCursorPos(out var point)
        && ContainsPoint(window, point.X, point.Y);

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Window window) return;
        var tracker = window.GetValue(TrackerProperty) as WindowTracker;
        if (!GetIsEnabled(window)) tracker?.Dispose();
        else if (tracker is null) window.SetValue(TrackerProperty, new WindowTracker(window));
    }

    private static void OnItemChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (Window.GetWindow(element) is { } window && window.GetValue(TrackerProperty) is WindowTracker tracker)
            tracker.Invalidate(element);
    }

    internal static Popup CreatePopup(FrameworkElement anchor, FrameworkElement content) => new()
    {
        PlacementTarget = anchor,
        Placement = PlacementMode.Relative,
        AllowsTransparency = true,
        PopupAnimation = PopupAnimation.None,
        StaysOpen = true,
        Focusable = false,
        Child = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(HoverPreviewPlacement.FramePadding),
            Opacity = 0,
            IsHitTestVisible = false,
            Child = content,
        },
    };

    /// <summary>Closed preparation only. Native placement/validation is performed by the tracker.</summary>
    internal static (Popup Popup, HistoryHoverPreviewContent Content, HoverPreviewLayout Layout)? PreparePopup(
        FrameworkElement anchor, ClipItem item, Rect work, Point pointer, double scale, Func<bool>? validatePublication = null)
    {
        HistoryHoverPreviewContent? content = null;
        Popup? popup = null;
        try
        {
            var dpi = new DpiScale(scale, scale);
            var layout = HoverPreviewPlacement.Calculate(work, pointer, scale, limit =>
            {
                // Geometry rejects an unusable pointer screen before calling into WPF.
                if (content is null)
                {
                    content = new HistoryHoverPreviewContent(item)
                    {
                        ValidatePublication = validatePublication,
                        MinWidth = HoverPreviewPlacement.MinimumContentWidth,
                        MinHeight = HoverPreviewPlacement.MinimumContentHeight,
                    };
                    VisualTreeHelper.SetRootDpi(content, dpi);
                }
                if (!content.HasInlineBody)
                    return new HoverPreviewMeasurement(content.MeasureNonInlineForPlacement(limit, scale), CanReflow: false);
                popup ??= NewPopup();
                return new HoverPreviewMeasurement(MeasureInlineFrame((Border)popup.Child, content, limit, scale));
            });
            if (layout is not { } selected || content is null) { content?.Dispose(); return null; }

            // Image/virtualized viewports stay fixed once chosen. Only the bounded inline
            // body can refit, while the frame is still transparent and non-interactive.
            content.SetPreviewViewport(selected.ContentLimit, scale);
            popup ??= NewPopup();
            var frame = (Border)popup.Child;
            frame.Width = selected.OuterBounds.Width / scale;
            frame.Height = selected.OuterBounds.Height / scale;
            ArrangeClosedFrame(frame);
            if (content.HasInlineBody)
            {
                if (content.InlineHeightDeficit is { } deficit && deficit > 0)
                {
                    var grown = HoverPreviewPlacement.GrowHeight(selected, work, scale, deficit);
                    if (grown != selected)
                    {
                        selected = grown;
                        ApplyViewport(frame, content, selected, scale);
                        ArrangeClosedFrame(frame);
                    }
                }
                content.SetInlineOverflow(content.InlineHeightDeficit is > 0);
            }
            if (!content.HasReadingSpace) { content.Dispose(); return null; }
            return (popup, content, selected);

            Popup NewPopup()
            {
                var result = CreatePopup(anchor, content!);
                VisualTreeHelper.SetRootDpi((Border)result.Child, dpi);
                return result;
            }
        }
        catch
        {
            content?.Dispose();
            throw;
        }
    }

    private static Size MeasureInlineFrame(Border frame, HistoryHoverPreviewContent content, Size limit, double scale)
    {
        const double inset = 2 * HoverPreviewPlacement.FramePadding;
        frame.Width = frame.Height = content.Width = content.Height = double.NaN;
        var maxWidth = limit.Width + inset;
        var desiredWidth = content.MeasureDetachedInlineWidth(frame, new Size(maxWidth, limit.Height + inset), scale);
        var widthWithRoundingSlack = (HoverPreviewPlacement.RoundOut(desiredWidth, scale) + 1) / scale;
        var width = Math.Min(maxWidth, widthWithRoundingSlack);
        var compact = Probe(width);
        if (compact.Height > limit.Height && width < maxWidth)
        {
            // If rounding down to the compact reading width costs a line, a wider
            // card on this same side may fit before we settle for scrolling.
            var wider = Probe(maxWidth);
            if (wider.Height <= limit.Height) return wider;
        }
        return compact;

        Size Probe(double outerWidth)
        {
            // Probe the actual no-gutter viewport at the final physical width. The
            // content's DesiredSize alone can hide overflow or change after rounding.
            frame.Width = outerWidth;
            frame.Height = limit.Height + inset;
            content.SetPreviewViewport(new Size(outerWidth - inset, limit.Height), scale);
            ArrangeClosedFrame(frame);
            return new Size(outerWidth - inset, Math.Max(0, limit.Height + (content.InlineHeightDeficit ?? 1)));
        }
    }

    private static void ArrangeClosedFrame(Border frame)
    {
        var size = new Size(frame.Width, frame.Height);
        frame.Measure(size);
        frame.Arrange(new Rect(size));
    }

    private static void ApplyViewport(Border frame, HistoryHoverPreviewContent content, HoverPreviewLayout layout, double scale)
    {
        content.SetPreviewViewport(layout.ContentLimit, scale);
        frame.Width = layout.OuterBounds.Width / scale;
        frame.Height = layout.OuterBounds.Height / scale;
    }

    internal static bool ValidateNativeGeometry(HoverPreviewWindowSnapshot snapshot,
        IntPtr targetMonitor, Rect targetWork, double scale, HoverPreviewLayout expected, Point pointer)
    {
        if (snapshot.Handle == IntPtr.Zero || targetMonitor == IntPtr.Zero || snapshot.Monitor != targetMonitor
            || !snapshot.HasRequiredStyle || !snapshot.IsWithinWorkArea || !double.IsFinite(scale) || scale <= 0
            || snapshot.Dpi == 0 || Math.Abs(snapshot.Dpi - 96 * scale) > 0.01) return false;
        var work = snapshot.WorkArea;
        if (work.Left != targetWork.Left || work.Top != targetWork.Top
            || work.Right != targetWork.Right || work.Bottom != targetWork.Bottom) return false;
        var rect = snapshot.WindowRect;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return false;
        var actual = new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        if (!targetWork.Contains(actual) || actual.Contains(pointer)
            || actual.Width > Math.Floor(targetWork.Width / 2)
            || actual.Height > Math.Floor(targetWork.Height / 2)) return false;
        // One physical pixel accommodates native/WPF layout rounding, but never relaxes the half-area cap.
        var wanted = expected.OuterBounds;
        return Math.Abs(actual.Left - wanted.Left) <= 1 && Math.Abs(actual.Top - wanted.Top) <= 1
            && Math.Abs(actual.Right - wanted.Right) <= 1 && Math.Abs(actual.Bottom - wanted.Bottom) <= 1;
    }

    /// <summary>Root-scoped visual hit test applies ancestor clips; a row rectangle is insufficient.</summary>
    internal static bool IsVisibleAnchorHit(UIElement root, FrameworkElement anchor, Point rootPoint)
        => IsDescendantOf(Hit(root, rootPoint), anchor);

    private static DependencyObject? Hit(UIElement root, Point point)
    {
        DependencyObject? hit = null;
        VisualTreeHelper.HitTest(root, node => node is UIElement element
                && (element.Visibility != Visibility.Visible || !element.IsHitTestVisible)
                ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
            result => { hit = result.VisualHit; return HitTestResultBehavior.Stop; }, new PointHitTestParameters(point));
        return hit;
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        for (; node is not null; node = Parent(node))
            if (ReferenceEquals(node, ancestor)) return true;
        return false;
    }

    private static DependencyObject? Parent(DependencyObject element)
        => (element is Visual ? VisualTreeHelper.GetParent(element) : null)
            ?? (element as FrameworkContentElement)?.Parent ?? LogicalTreeHelper.GetParent(element);

    private static FrameworkElement? FindRow(DependencyObject element)
    {
        for (var node = element; node is not null; node = Parent(node))
            if (node is ListBoxItem row) return row;
        return null;
    }

    private sealed record CandidateIdentity(object? DataContext, object? RowContext, ClipItem Item,
        string Id, string Hash, long UpdatedAt, ClipKind Kind, bool IsPinned, string? CollectionId,
        string? Text, string? ImagePath, object Paths, int PathCount, long BindingVersion, long PublicationVersion)
    {
        internal static CandidateIdentity Read(FrameworkElement anchor, ClipItem item)
        {
            var row = FindRow(anchor);
            var flat = row as FlatHistoryListBoxItem;
            var list = flat?.OwnerList;
            return new(anchor.DataContext, row?.DataContext, item, item.Id, item.Hash, item.UpdatedAt, item.Kind,
                item.IsPinned, item.CollectionId, item.Text, item.ImagePath, item.FilePaths, item.FilePaths.Count,
                flat?.Slot?.BindingVersion ?? 0, list?.Display.PublicationVersion ?? 0);
        }
    }

    private sealed class WindowTracker : IDisposable
    {
        private readonly Window _window;
        private readonly HoverPreviewSession _session = new();
        private readonly DispatcherTimer _timer;
        private FrameworkElement? _anchor;
        private DependencyPropertyChangedEventHandler? _bindingChanged;
        private RoutedEventHandler? _unloaded;
        private ClipItem? _item;
        private CandidateIdentity? _identity;
        private Popup? _popup;
        private HistoryHoverPreviewContent? _content;
        private long? _leftAt;
        private HoverPreviewWindowSnapshot? _snapshot;
        private HoverPreviewTarget? _target;
        private HoverPreviewLayout? _layout;
        private HwndSource? _placementSource;
        private HwndSource? _popupSource;
        private DispatcherOperation? _validation;
        private long _generation;
        private long _observation;
        private int _attachmentRetries;
        private int _inlineLayoutRetries;
        private bool _inlineOverflowConfirmed;
        private bool _disposed;

        internal HoverPreviewWindowSnapshot? Snapshot => _snapshot;

        internal WindowTracker(Window window)
        {
            _window = window;
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, OnTick, window.Dispatcher);
            _timer.Stop();
            window.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(OnMouseMove), true);
            window.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnMouseDown), true);
            window.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnMouseWheel), true);
            window.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown), true);
            window.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged), true);
            window.AddHandler(ContextMenuService.ContextMenuOpeningEvent, new ContextMenuEventHandler(OnContextMenu), true);
            window.IsVisibleChanged += OnVisibleChanged;
            window.Deactivated += OnDeactivated;
            window.LocationChanged += OnGeometryChanged;
            window.SizeChanged += OnSizeChanged;
            window.DpiChanged += OnDpiChanged;
            window.Closed += OnClosed;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_disposed || !_window.IsVisible || e.LeftButton == MouseButtonState.Pressed
                || e.RightButton == MouseButtonState.Pressed || Mouse.Captured is not null
                || !NativeMethods.GetCursorPos(out var point)) { Cancel(); return; }
            Observe(new Point(point.X, point.Y), Environment.TickCount64);
        }

        private FrameworkElement? HitAnchor(Point screenPoint)
        {
            var hwnd = new WindowInteropHelper(_window).Handle;
            var hitWindow = NativeMethods.WindowFromPoint(new NativeMethods.Point((int)screenPoint.X, (int)screenPoint.Y));
            if (hwnd == IntPtr.Zero || (hitWindow != hwnd && NativeMethods.GetAncestor(hitWindow, 2) != hwnd)
                || PresentationSource.FromVisual(_window)?.RootVisual is not UIElement root) return null;
            try
            {
                for (var node = Hit(root, root.PointFromScreen(screenPoint)); node is not null; node = Parent(node))
                    if (node is FrameworkElement element && element.IsVisible && GetItem(element) is not null) return element;
            }
            catch (InvalidOperationException) { /* A disconnected/recycled source is not a hit. */ }
            return null;
        }

        private bool MatchesCandidate(FrameworkElement anchor, ClipItem? item)
            => ReferenceEquals(anchor, _anchor) && item is not null && ReferenceEquals(item, _item)
                && anchor.IsVisible && Window.GetWindow(anchor) == _window
                && _identity == CandidateIdentity.Read(anchor, item);

        private bool EnsureCurrent(long generation)
        {
            if (_disposed || generation != _generation) return false;
            var valid = _anchor is { IsVisible: true } anchor && Window.GetWindow(anchor) == _window
                && MatchesCandidate(anchor, ReadCurrentItem(anchor));
            if (generation != _generation) return false;
            if (!valid) Cancel();
            return valid;
        }

        private void Arm(FrameworkElement anchor, ClipItem item, Point point, long now)
        {
            if (!ResetCandidate()) return;
            _anchor = anchor;
            _item = item;
            _identity = CandidateIdentity.Read(anchor, item);
            var generation = _generation;
            _bindingChanged = (_, _) => { if (generation == _generation) Cancel(); };
            _unloaded = (_, _) => { if (generation == _generation) Cancel(); };
            anchor.DataContextChanged += _bindingChanged;
            anchor.Unloaded += _unloaded;
            _session.Move(item, point, now); // Physical coordinates, independent of the owner's DPI.
            _timer.Start();
        }

        private bool Observe(Point point, long now)
        {
            var overPopup = _popup?.IsOpen == true && ContainsPoint((int)point.X, (int)point.Y);
            if (_popup is not null && _target is { } target
                && (!TryReadTarget(target.Pointer, out var frozen) || frozen != target
                    || (!overPopup && (!TryReadTarget(point, out var current)
                        || current.Monitor != target.Monitor || current.Scale != target.Scale))))
            {
                if (!ResetCandidate()) return false;
            }
            return ObserveCandidate(overPopup ? null : HitAnchor(point), point, now, overPopup);
        }

        // Acquisition is outside this transition: it consumes only a verified root/viewport hit
        // and popup hit. Tests can exercise the real lifetime without opening a desktop window.
        private bool ObserveCandidate(FrameworkElement? anchor, Point point, long now, bool overPopup)
        {
            var observation = ++_observation;
            if (_popup is not null && overPopup) { _leftAt = null; return false; }
            if (_popup is not null)
            {
                if (ReferenceEquals(anchor, _anchor)) { _leftAt = null; return false; }
                // Crossing an adjacent row on the way to the reading card must not steal it.
                _leftAt ??= now;
                if (now - _leftAt.Value < 250 || !ResetCandidate()) return false;
            }
            if (anchor is null) { Cancel(); return false; }
            var generation = _generation;
            var item = ReadCurrentItem(anchor);
            if (generation != _generation || observation != _observation || _disposed) return false;
            if (item is null) { Cancel(); return false; }
            if (!MatchesCandidate(anchor, item))
            {
                Arm(anchor, item, point, now);
                return false;
            }
            _session.Move(item, point, now);
            return true;
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (_disposed || !_window.IsVisible) { Cancel(); return; }
            if (!EnsureCurrent(_generation)) return;
            if (!NativeMethods.GetCursorPos(out var point)) { Cancel(); return; }
            var physical = new Point(point.X, point.Y);
            var overPopup = ContainsPoint(point.X, point.Y);
            if (!overPopup && (Mouse.LeftButton == MouseButtonState.Pressed
                || Mouse.RightButton == MouseButtonState.Pressed || Mouse.Captured is not null)) { Cancel(); return; }
            var now = Environment.TickCount64;
            if (Observe(physical, now) && _session.TryOpen(now) is { } item) OpenAt(item, physical);
        }

        private (Popup Popup, HistoryHoverPreviewContent Content, HoverPreviewLayout Layout)? PrepareCandidate(
            FrameworkElement anchor, ClipItem item, HoverPreviewTarget target)
        {
            var generation = _generation;
            return PreparePopup(anchor, item, target.WorkArea, target.Pointer, target.Scale, () => EnsureCurrent(generation));
        }

        private void OpenAt(ClipItem item, Point physical)
        {
            var generation = _generation;
            var observation = _observation;
            if (!ReferenceEquals(item, _item) || !EnsureCurrent(generation) || observation != _observation) return;
            if (_anchor is null || HitAnchor(physical) != _anchor
                || !TryReadTarget(physical, out var target)) { Cancel(); return; }
            var prepared = PrepareCandidate(_anchor, item, target);
            if (generation != _generation)
            {
                prepared?.Content.Dispose();
                return;
            }
            if (prepared is null) { Cancel(); return; }
            _content = prepared.Value.Content;
            _popup = prepared.Value.Popup;
            _layout = prepared.Value.Layout;
            _target = target;
            try
            {
                // A hidden native target is created at the selected PHYSICAL origin, on the
                // pointer's monitor, before the Popup exists. Its visual is connected but cannot
                // intercept input. Never divide global desktop coordinates by a monitor scale.
                var placementSource = CreatePlacementSource(new WindowInteropHelper(_window).Handle,
                    _layout.Value.OuterBounds.TopLeft);
                if (generation != _generation) { placementSource.Dispose(); return; }
                _placementSource = placementSource;
                var targetHwnd = _placementSource.Handle;
                if (NativeMethods.MonitorFromWindow(targetHwnd, 0) != target.Monitor
                    || ReadDpi(targetHwnd) != (uint)Math.Round(target.Scale * 96))
                { Reject("placement-target-dpi-or-monitor"); return; }
                var root = (FrameworkElement)_placementSource.RootVisual;
                _popup.PlacementTarget = root;
                _popup.PlacementRectangle = new Rect(0, 0, 0, 0);
                _popup.HorizontalOffset = _popup.VerticalOffset = 0;
                _content.ContentChanged += OnContentChanged;
                _content.SizeChanged += OnContentSizeChanged;
                var frame = (FrameworkElement)_popup.Child;
                frame.Loaded += OnFrameLoaded;
                frame.SizeChanged += OnContentSizeChanged;
                _popup.Opened += OnPopupOpened;
                _popup.Closed += OnPopupClosed;
                if (!EnsureCurrent(generation)) return;
                _popup.IsOpen = true; // Child remains transparent/non-interactive until validation.
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (generation == _generation) Reject("popup-create-" + exception.GetType().Name);
            }
        }

        private static HwndSource CreatePlacementSource(IntPtr owner, Point physicalOrigin)
        {
            var parameters = new HwndSourceParameters("ClipBar preview placement")
            {
                ParentWindow = owner,
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP, deliberately without WS_VISIBLE.
                ExtendedWindowStyle = NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow | 0x20,
                PositionX = checked((int)physicalOrigin.X),
                PositionY = checked((int)physicalOrigin.Y),
                Width = 1,
                Height = 1,
                HwndSourceHook = NoActivateHook,
            };
            var source = new HwndSource(parameters);
            source.RootVisual = new Border { IsHitTestVisible = false, Focusable = false };
            return source;
        }

        private static IntPtr NoActivateHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == 0x0021) { handled = true; return new IntPtr(3); } // WM_MOUSEACTIVATE / MA_NOACTIVATE.
            return IntPtr.Zero;
        }

        private void OnPopupOpened(object? sender, EventArgs e)
        {
            if (ReferenceEquals(sender, _popup)) QueueValidation();
        }
        private void OnPopupClosed(object? sender, EventArgs e) { if (ReferenceEquals(sender, _popup)) Cancel(); }
        private void OnFrameLoaded(object sender, RoutedEventArgs e) { if (ReferenceEquals(sender, _popup?.Child)) QueueValidation(); }
        private void OnContentChanged(object? sender, EventArgs e) { if (ReferenceEquals(sender, _content)) QueueValidation(); }
        private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (ReferenceEquals(sender, _content) || ReferenceEquals(sender, _popup?.Child)) QueueValidation();
        }

        private void QueueValidation()
        {
            if (_disposed || _popup is null || _validation?.Status == DispatcherOperationStatus.Pending) return;
            var generation = _generation;
            var popup = _popup;
            _validation = _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_disposed || generation != _generation || !ReferenceEquals(popup, _popup)) return;
                _validation = null;
                if (popup.IsOpen) CapturePopupSnapshot();
            }));
        }

        private void CapturePopupSnapshot()
        {
            if (_popup?.IsOpen != true || _content is null || _target is not { } target || _layout is not { } layout) return;
            var generation = _generation;
            var source = PresentationSource.FromVisual(_content) as HwndSource;
            if (source is null)
            {
                if (++_attachmentRetries < 3) QueueValidation();
                else Reject("popup-not-attached");
                return;
            }
            if (!ReferenceEquals(_popupSource, source))
            {
                _popupSource?.RemoveHook(OnPopupNativeMessage);
                _popupSource = source;
                source.AddHook(OnPopupNativeMessage);
                var style = NativeMethods.GetWindowLongPtr(source.Handle, NativeMethods.GwlExStyle).ToInt64();
                NativeMethods.SetWindowLongPtr(source.Handle, NativeMethods.GwlExStyle,
                    new IntPtr(style | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow));
            }
            var snapshot = ReadWindowSnapshot(source.Handle);
            if (!EnsureCurrent(generation)) return;
            if (snapshot is null || !TryReadTarget(target.Pointer, out var currentTarget) || currentTarget != target)
            { Reject("native-geometry-or-candidate"); return; }
            if (_snapshot is null && _content.HasInlineBody && !ValidateInlineBody(_popup, _content, target, layout)) return;
            if (!ValidateNativeGeometry(snapshot, target.Monitor, target.WorkArea, target.Scale, layout, target.Pointer))
            { Reject("native-geometry-or-candidate"); return; }
            _snapshot = snapshot with { Pointer = target.Pointer, Side = layout.Side, ExpectedBounds = layout.OuterBounds };
            _popup.Child.IsHitTestVisible = true;
            _popup.Child.Opacity = 1;
        }

        private bool ValidateInlineBody(Popup popup, HistoryHoverPreviewContent content, HoverPreviewTarget target,
            HoverPreviewLayout layout)
        {
            var frame = (Border)popup.Child;
            if (frame.IsMeasureValid && frame.IsArrangeValid && content.InlineHeightDeficit is { } deficit)
            {
                // The popup's attached layout is the authority, not a detached DesiredSize.
                // Probe without gutters so a second wrap caused by the bar cannot justify it.
                if (content.InlineBarVisible)
                {
                    if (_inlineOverflowConfirmed && deficit > 0) return true;
                    _inlineOverflowConfirmed = false;
                    content.SetInlineOverflow(false);
                }
                else if (deficit <= 0) return true;
                else
                {
                    var grown = HoverPreviewPlacement.GrowHeight(layout, target.WorkArea, target.Scale, deficit);
                    if (grown != layout)
                    {
                        _layout = grown;
                        ApplyViewport(frame, content, grown, target.Scale);
                        // The hidden target stays on the same monitor. Move only by the
                        // local DIP delta (e.g. growing upwards without moving the gap).
                        popup.VerticalOffset += (grown.OuterBounds.Top - layout.OuterBounds.Top) / target.Scale;
                    }
                    else
                    {
                        _inlineOverflowConfirmed = true;
                        content.SetInlineOverflow(true);
                    }
                }
            }
            if (++_inlineLayoutRetries <= 4) QueueValidation();
            else Reject("popup-inline-layout-unsettled");
            return false;
        }

        private IntPtr OnPopupNativeMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            var result = NoActivateHook(hwnd, msg, wParam, lParam, ref handled);
            if (msg is 0x02E0 or 0x007E or 0x001A) // DPI/display/work-area changes: conceal before deferred teardown.
            {
                if (_popup?.Child is { } frame) { frame.Opacity = 0; frame.IsHitTestVisible = false; }
                _snapshot = null;
                var generation = _generation;
                _window.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    if (generation == _generation) Reject("popup-native-environment-changed");
                }));
            }
            return result;
        }

        private static HoverPreviewWindowSnapshot? ReadWindowSnapshot(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || !NativeMethods.GetWindowRect(hwnd, out var rect)) return null;
            var monitor = NativeMethods.MonitorFromWindow(hwnd, 0);
            if (!ReadWork(monitor, out var work)) return null;
            return new(hwnd, (int)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64(), rect,
                monitor, new NativeMethods.Rect { Left = (int)work.Left, Top = (int)work.Top,
                    Right = (int)work.Right, Bottom = (int)work.Bottom }, ReadDpi(hwnd));
        }

        internal bool ContainsPoint(int x, int y)
        {
            if (_snapshot is null || _popup?.IsOpen != true || _popup.Child.Opacity != 1
                || !NativeMethods.GetWindowRect(_snapshot.Handle, out var rect)) return false;
            var hit = NativeMethods.WindowFromPoint(new NativeMethods.Point(x, y));
            if (hit != _snapshot.Handle && NativeMethods.GetAncestor(hit, 2) != _snapshot.Handle) return false;
            return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
        }

        internal void Invalidate(DependencyObject element) { if (ReferenceEquals(element, _anchor)) Cancel(); }
        private void Reject(string reason) { AppLog.Write("Hover preview closed: " + reason); Cancel(); }
        private void OnMouseDown(object sender, MouseButtonEventArgs e) => Cancel();
        private void OnMouseWheel(object sender, MouseWheelEventArgs e) => Cancel();
        private void OnKeyDown(object sender, KeyEventArgs e) => Cancel();
        private void OnContextMenu(object sender, ContextMenuEventArgs e) => Cancel();
        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange != 0 || e.HorizontalChange != 0 || e.ViewportHeightChange != 0
                || e.ViewportWidthChange != 0 || e.ExtentHeightChange != 0 || e.ExtentWidthChange != 0) Cancel();
        }
        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) { if (!(bool)e.NewValue) Cancel(); }
        private void OnDeactivated(object? sender, EventArgs e) => Cancel();
        private void OnGeometryChanged(object? sender, EventArgs e) => Cancel();
        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Cancel();
        private void OnDpiChanged(object sender, DpiChangedEventArgs e) => Cancel();
        private void OnClosed(object? sender, EventArgs e) => Dispose();

        internal void Cancel() => ResetCandidate();

        private bool ResetCandidate()
        {
            var generation = ++_generation;
            var validation = _validation;
            _validation = null;
            _timer.Stop();
            _session.Cancel();
            _leftAt = null;
            if (_anchor is not null)
            {
                if (_bindingChanged is not null) _anchor.DataContextChanged -= _bindingChanged;
                if (_unloaded is not null) _anchor.Unloaded -= _unloaded;
            }
            _bindingChanged = null;
            _unloaded = null;
            _anchor = null;
            _item = null;
            _identity = null;
            _snapshot = null;
            _target = null;
            _layout = null;
            _attachmentRetries = 0;
            _inlineLayoutRetries = 0;
            _inlineOverflowConfirmed = false;
            _popupSource?.RemoveHook(OnPopupNativeMessage);
            _popupSource = null;
            var popup = _popup;
            _popup = null; // Reentrant Closed/Unloaded cannot cancel a newer generation.
            var content = _content;
            _content = null;
            var placementSource = _placementSource;
            _placementSource = null;
            validation?.Abort();
            if (popup is not null)
            {
                popup.Opened -= OnPopupOpened;
                popup.Closed -= OnPopupClosed;
                if (popup.Child is FrameworkElement frame)
                {
                    frame.Loaded -= OnFrameLoaded;
                    frame.SizeChanged -= OnContentSizeChanged;
                    frame.Opacity = 0;
                    frame.IsHitTestVisible = false;
                }
                popup.IsOpen = false;
                popup.Child = null;
                popup.PlacementTarget = null;
            }
            if (content is not null)
            {
                content.ContentChanged -= OnContentChanged;
                content.SizeChanged -= OnContentSizeChanged;
                content.Dispose();
            }
            placementSource?.Dispose();
            return !_disposed && generation == _generation;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!GetIsEnabled(_window) && ReferenceEquals(_window.GetValue(TrackerProperty), this))
                _window.ClearValue(TrackerProperty);
            Cancel();
            _timer.Tick -= OnTick;
            _window.RemoveHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(OnMouseMove));
            _window.RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnMouseDown));
            _window.RemoveHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnMouseWheel));
            _window.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown));
            _window.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
            _window.RemoveHandler(ContextMenuService.ContextMenuOpeningEvent, new ContextMenuEventHandler(OnContextMenu));
            _window.IsVisibleChanged -= OnVisibleChanged;
            _window.Deactivated -= OnDeactivated;
            _window.LocationChanged -= OnGeometryChanged;
            _window.SizeChanged -= OnSizeChanged;
            _window.DpiChanged -= OnDpiChanged;
            _window.Closed -= OnClosed;
            if (ReferenceEquals(_window.GetValue(TrackerProperty), this)) _window.ClearValue(TrackerProperty);
        }
    }

    private static bool TryReadTarget(Point physical, out HoverPreviewTarget target)
    {
        target = default;
        var monitor = NativeMethods.MonitorFromPoint(new NativeMethods.Point((int)physical.X, (int)physical.Y), 0);
        if (!ReadWork(monitor, out var work)) return false;
        try
        {
            if (PreviewGetDpiForMonitor(monitor, NativeMethods.MdtEffectiveDpi, out var x, out var y) != 0
                || x == 0 || x != y) return false;
            target = new HoverPreviewTarget(physical, monitor, work, x / 96.0);
            return physical.X >= work.Left && physical.X < work.Right && physical.Y >= work.Top && physical.Y < work.Bottom;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    private static bool ReadWork(IntPtr monitor, out Rect work)
    {
        work = Rect.Empty;
        var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info)
            || info.Work.Right <= info.Work.Left || info.Work.Bottom <= info.Work.Top) return false;
        work = new Rect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
        return true;
    }

    private static uint ReadDpi(IntPtr hwnd)
    {
        try { return NativeMethods.GetDpiForWindow(hwnd); }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { return 0; }
    }

    [DllImport("shcore.dll", EntryPoint = "GetDpiForMonitor")]
    private static extern int PreviewGetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
