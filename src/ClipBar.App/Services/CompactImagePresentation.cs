using System.Windows;

namespace ClipBar.App.Services;

/// <summary>One layout/decode contract for the compact slot, row fitting and physical rendering.</summary>
public static class CompactImagePresentation
{
    public const double IconSize = 22;
    internal const double RowHeight = 35;
    // Retain the existing per-thumbnail axis guards at scales beyond supported monitors.
    private const int MaximumPixelWidth = 288;
    private const int MaximumPixelHeight = 192;

    internal static (int Width, int Height) PixelBounds(DpiScale dpi)
        => ThumbnailBadgePresentation.PixelBounds(IconSize, dpi, MaximumPixelWidth, MaximumPixelHeight);
}

internal static class ThumbnailBadgePresentation
{
    internal const int MainIconSize = 40;

    internal static (int Width, int Height) PixelBounds(double iconSize, DpiScale dpi, int maxWidth, int maxHeight)
        => (Pixels(iconSize, dpi.DpiScaleX, maxWidth), Pixels(iconSize, dpi.DpiScaleY, maxHeight));

    // Match UseLayoutRounding, including midpoint-to-even (22 DIP at 175% is 38 px).
    private static int Pixels(double iconSize, double scale, int maximum)
        => (int)Math.Clamp(Math.Round(iconSize * ValidScale(scale)), 1, maximum);

    private static double ValidScale(double scale) => double.IsFinite(scale) && scale > 0 ? scale : 1;

    /// <summary>
    /// Fit in physical pixels (both monitor axes), never enlarge a source pixel, then return
    /// DIP coordinates for WPF drawing. Source DPI metadata does not change its pixel content.
    /// </summary>
    internal static Rect DrawBounds(int sourceWidth, int sourceHeight, Size slot, DpiScale dpi, bool centered)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || !double.IsFinite(slot.Width) || !double.IsFinite(slot.Height)
            || slot.Width <= 0 || slot.Height <= 0) return Rect.Empty;
        var x = ValidScale(dpi.DpiScaleX);
        var y = ValidScale(dpi.DpiScaleY);
        var slotWidth = Math.Round(slot.Width * x);
        var slotHeight = Math.Round(slot.Height * y);
        if (slotWidth < 1 || slotHeight < 1 || !double.IsFinite(slotWidth) || !double.IsFinite(slotHeight)) return Rect.Empty;
        var factor = Math.Min(1, Math.Min(slotWidth / sourceWidth, slotHeight / sourceHeight));
        var width = Math.Max(1, Math.Round(sourceWidth * factor));
        var height = Math.Max(1, Math.Round(sourceHeight * factor));
        // When centering in an odd amount of spare space, round to a physical pixel boundary.
        var left = centered ? Math.Floor((slotWidth - width) / 2) : 0;
        var top = centered ? Math.Floor((slotHeight - height) / 2) : 0;
        return new Rect(left / x, top / y, width / x, height / y);
    }
}
