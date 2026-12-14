using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipBar.App.Services;

namespace ClipBar.App.Controls;

/// <summary>Paints the preframed Small image at the top left of the rounded Main badge.</summary>
public sealed class MainThumbnailImage : FrameworkElement
{
    private const double CornerRadius = 8;

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source),
        typeof(BitmapSource), typeof(MainThumbnailImage), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public MainThumbnailImage()
    {
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
    }

    public BitmapSource? Source
    {
        get => (BitmapSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
        => new(ThumbnailBadgePresentation.MainIconSize, ThumbnailBadgePresentation.MainIconSize);

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Source is not { } bitmap) return;
        var bounds = ThumbnailBadgePresentation.DrawBounds(bitmap.PixelWidth, bitmap.PixelHeight,
            RenderSize, VisualTreeHelper.GetDpi(this), centered: false);
        if (bounds.IsEmpty) return;
        drawingContext.PushClip(new RectangleGeometry(new Rect(RenderSize), CornerRadius, CornerRadius));
        drawingContext.DrawImage(bitmap, bounds);
        drawingContext.Pop();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }
}
