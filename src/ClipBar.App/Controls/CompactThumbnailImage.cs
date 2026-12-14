using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipBar.App.Services;

namespace ClipBar.App.Controls;

/// <summary>
/// Draws a framed thumbnail at integral physical pixels, never enlarging a small source or
/// a lower-DPI bitmap that is still displayed while its replacement is pending.
/// </summary>
public sealed class CompactThumbnailImage : Image
{
    static CompactThumbnailImage()
    {
        WidthProperty.OverrideMetadata(typeof(CompactThumbnailImage), new FrameworkPropertyMetadata(CompactImagePresentation.IconSize));
        HeightProperty.OverrideMetadata(typeof(CompactThumbnailImage), new FrameworkPropertyMetadata(CompactImagePresentation.IconSize));
    }

    public CompactThumbnailImage()
    {
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
    }

    protected override Size MeasureOverride(Size constraint)
        => new(CompactImagePresentation.IconSize, CompactImagePresentation.IconSize);

    protected override Size ArrangeOverride(Size arrangeSize) => arrangeSize;

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Source is not BitmapSource bitmap) return;
        var bounds = ThumbnailBadgePresentation.DrawBounds(bitmap.PixelWidth, bitmap.PixelHeight,
            RenderSize, VisualTreeHelper.GetDpi(this), centered: true);
        if (!bounds.IsEmpty) drawingContext.DrawImage(bitmap, bounds);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }
}
