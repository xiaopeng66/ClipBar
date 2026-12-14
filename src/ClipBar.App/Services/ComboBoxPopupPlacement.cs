using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ClipBar.App.Services;

/// <summary>Anchors popup content, not the surrounding transparent shadow space.</summary>
public static class ComboBoxPopupPlacement
{
    public static readonly DependencyProperty ContentElementProperty = DependencyProperty.RegisterAttached(
        "ContentElement", typeof(FrameworkElement), typeof(ComboBoxPopupPlacement),
        new PropertyMetadata(null, OnContentElementChanged));

    public static FrameworkElement? GetContentElement(DependencyObject element)
        => (FrameworkElement?)element.GetValue(ContentElementProperty);

    public static void SetContentElement(DependencyObject element, FrameworkElement? value)
        => element.SetValue(ContentElementProperty, value);

    private static void OnContentElementChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Popup popup) return;
        // Register during template construction, not Loaded/Opened: the first placement
        // must already know which rectangle is visible. The popup owns this delegate.
        popup.CustomPopupPlacementCallback = e.NewValue is FrameworkElement content
            ? (popupSize, targetSize, _) => Place(popup, content, popupSize, targetSize)
            : null;
    }

    private static CustomPopupPlacement[] Place(Popup popup, FrameworkElement content,
        Size popupSize, Size targetSize)
    {
        if (popup.Child is not UIElement child || popup.PlacementTarget is not FrameworkElement target)
            return [];

        // A callback can precede the first arrangement. Establish actual geometry now,
        // rather than returning an uncorrected first position and fixing a later frame.
        if (!child.IsMeasureValid || !child.IsArrangeValid)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            child.Arrange(new Rect(new Point(), child.DesiredSize));
        }

        Rect contentBounds;
        var contentToDevice = ToDevice(content);
        if (contentToDevice is not null)
        {
            contentBounds = contentToDevice.TransformBounds(new Rect(content.RenderSize));
        }
        else
        {
            // A closed, disconnected popup has no native presentation transform. This
            // fallback models only unmirrored logical axes, scaled to callback arguments;
            // it is not evidence of real HWND mirroring or monitor/DPI behavior.
            contentBounds = content.TransformToAncestor(child).TransformBounds(new Rect(content.RenderSize));
            var scaleX = Scale(popupSize.Width, child.RenderSize.Width,
                Scale(targetSize.Width, target.RenderSize.Width, 1));
            var scaleY = Scale(popupSize.Height, child.RenderSize.Height,
                Scale(targetSize.Height, target.RenderSize.Height, 1));
            contentBounds.Transform(new Matrix(scaleX, 0, 0, scaleY, 0, 0));
        }

        var targetBounds = TargetBounds(popup, target, targetSize);
        var x = target.FlowDirection == FlowDirection.RightToLeft
            ? targetBounds.Right - contentBounds.Right
            : targetBounds.Left - contentBounds.Left;

        // WPF v10 Popup.UpdatePosition supplies device-space sizes and adds its target
        // origin to these device-space points. GetPlacementTargetInterestPoints has
        // ALREADY applied HorizontalOffset/VerticalOffset in target DIPs to that origin.
        // Do not apply the raw callback offset again. Offer both positions and leave
        // candidate selection, native size restriction and screen nudging to WPF.
        return
        [
            new CustomPopupPlacement(new Point(x, targetBounds.Bottom - contentBounds.Top), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(x, targetBounds.Top - contentBounds.Bottom), PopupPrimaryAxis.Horizontal),
        ];
    }

    private static Rect TargetBounds(Popup popup, FrameworkElement target, Size callbackSize)
    {
        var rectangle = popup.PlacementRectangle;
        if (rectangle.IsEmpty) rectangle = new Rect(target.RenderSize);
        var transform = ToDevice(target);
        if (transform is null)
        {
            return new Rect(new Point(), new Size(
                callbackSize.Width > 0 ? callbackSize.Width : rectangle.Width,
                callbackSize.Height > 0 ? callbackSize.Height : rectangle.Height));
        }

        var bounds = transform.TransformBounds(rectangle);
        var origin = transform.Transform(rectangle.TopLeft);
        var width = callbackSize.Width > 0 ? callbackSize.Width : bounds.Width;
        var height = callbackSize.Height > 0 ? callbackSize.Height : bounds.Height;
        // Observe where native target-local (0,0) lies within its physical bounds.
        // In an RTL presentation tree it can be the physical RIGHT, not LEFT. Using
        // the actual transform avoids guessing that origin from FlowDirection alone.
        // Callback dimensions retain WPF's target-to-screen pixel rounding.
        return new Rect(
            bounds.Width > 0 ? (bounds.Left - origin.X) * width / bounds.Width : 0,
            bounds.Height > 0 ? (bounds.Top - origin.Y) * height / bounds.Height : 0,
            width, height);
    }

    private static GeneralTransform? ToDevice(Visual visual)
    {
        var source = PresentationSource.FromVisual(visual);
        if (source is null || source.IsDisposed || source.RootVisual is not Visual root
            || source.CompositionTarget is not { } compositionTarget)
            return null;

        // Match Popup.TransformToClient / PointUtil.GetVisualTransform: visual -> root,
        // then the root's own transform AND offset, then its actual device matrix. A
        // DPI multiplier alone would lose popup-root transforms and RTL mirroring.
        var rootTransform = VisualTreeHelper.GetTransform(root)?.Value ?? Matrix.Identity;
        var rootOffset = VisualTreeHelper.GetOffset(root);
        rootTransform.Translate(rootOffset.X, rootOffset.Y);
        rootTransform.Append(compositionTarget.TransformToDevice);
        var transform = new GeneralTransformGroup();
        transform.Children.Add(visual.TransformToAncestor(root));
        transform.Children.Add(new MatrixTransform(rootTransform));
        return transform;
    }

    private static double Scale(double deviceLength, double layoutLength, double fallback)
        => deviceLength > 0 && layoutLength > 0 ? deviceLength / layoutLength : fallback;
}
