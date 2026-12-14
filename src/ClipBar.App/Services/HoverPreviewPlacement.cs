using System.Windows;

namespace ClipBar.App.Services;

internal enum HoverPreviewSide
{
    Right,
    Left,
    Below,
    Above,
}

/// <summary>Physical outer frame (including shadow) and its DIP reading-viewport constraint.</summary>
internal readonly record struct HoverPreviewLayout(Rect OuterBounds, Size ContentLimit, HoverPreviewSide Side);

// The reading body can report a required size beyond the candidate's cap. Images and the
// virtualized body already fit/reserve a viewport and don't participate in the reflow search.
internal readonly record struct HoverPreviewMeasurement(Size RequiredContent, bool CanReflow = true);

/// <summary>Pointer-screen geometry only. No owner-monitor fallback and no hotspot-covering overlay.</summary>
internal static class HoverPreviewPlacement
{
    internal const double FramePadding = 6;
    internal const double PointerGap = 12;
    internal const double MinimumContentWidth = 148;
    internal const double MinimumContentHeight = 84;

    internal static HoverPreviewLayout? Calculate(Rect work, Point pointer, double scale, Size desiredContent)
        => Calculate(work, pointer, scale, _ => desiredContent);

    internal static HoverPreviewLayout? Calculate(Rect work, Point pointer, double scale, Func<Size, Size> measure)
        => Calculate(work, pointer, scale, limit => new HoverPreviewMeasurement(measure(limit)));

    internal static HoverPreviewLayout? Calculate(Rect work, Point pointer, double scale, Func<Size, HoverPreviewMeasurement> measure)
    {
        if (!Finite(work) || !double.IsFinite(pointer.X) || !double.IsFinite(pointer.Y)
            || !double.IsFinite(scale) || scale <= 0
            || pointer.X < work.Left || pointer.X >= work.Right
            || pointer.Y < work.Top || pointer.Y >= work.Bottom) return null;

        // Work-area edges round inward and hotspot clearance rounds outward. The cap is on
        // the integer-pixel OUTER frame, including both sides of the shadow padding.
        var workLeft = Math.Ceiling(work.Left);
        var workTop = Math.Ceiling(work.Top);
        var workRight = Math.Floor(work.Right);
        var workBottom = Math.Floor(work.Bottom);
        if (workRight <= workLeft || workBottom <= workTop) return null;
        var bounds = new Rect(workLeft, workTop, workRight - workLeft, workBottom - workTop);
        var halfWidth = Math.Floor(bounds.Width / 2);
        var halfHeight = Math.Floor(bounds.Height / 2);
        var minWidth = Math.Ceiling((MinimumContentWidth + 2 * FramePadding) * scale);
        var minHeight = Math.Ceiling((MinimumContentHeight + 2 * FramePadding) * scale);
        if (halfWidth < minWidth || halfHeight < minHeight) return null;

        var gap = PointerGap * scale;
        var right = Math.Ceiling(pointer.X + gap);
        var left = Math.Floor(pointer.X - gap);
        var below = Math.Ceiling(pointer.Y + gap);
        var above = Math.Floor(pointer.Y - gap);
        var candidates = new (HoverPreviewSide Side, double Width, double Height)[]
        {
            (HoverPreviewSide.Right, Math.Min(halfWidth, bounds.Right - right), halfHeight),
            (HoverPreviewSide.Left, Math.Min(halfWidth, left - bounds.Left), halfHeight),
            (HoverPreviewSide.Below, halfWidth, Math.Min(halfHeight, bounds.Bottom - below)),
            (HoverPreviewSide.Above, halfWidth, Math.Min(halfHeight, above - bounds.Top)),
        };
        if (!candidates.Any(candidate => candidate.Width >= minWidth && candidate.Height >= minHeight)) return null;

        var measurements = new Dictionary<Size, (Size Frame, bool Fits, bool CanReflow)>();
        var measured = MeasureOuter(halfWidth, halfHeight);
        var desired = measured.Frame;
        if (desired.IsEmpty) return null;
        if (measured.Fits || !measured.CanReflow)
            foreach (var candidate in candidates)
                if (candidate.Width >= desired.Width && candidate.Height >= desired.Height)
                    return Layout(candidate.Side, desired.Width, desired.Height);

        // Reflow can make a narrower side fit before clipping becomes necessary at all.
        // Only compare clipped reading area if no candidate holds the whole body.
        var best = candidates[0];
        double bestArea = 0;
        foreach (var candidate in candidates)
        {
            if (candidate.Width < minWidth || candidate.Height < minHeight) continue;
            if (measured.CanReflow)
            {
                var refit = MeasureOuter(candidate.Width, candidate.Height);
                if (refit.Fits) return Layout(candidate.Side, refit.Frame.Width, refit.Frame.Height);
            }
            var area = Math.Min(desired.Width, candidate.Width) * Math.Min(desired.Height, candidate.Height);
            if (area <= bestArea) continue;
            best = candidate;
            bestArea = area;
        }
        desired = MeasureOuter(best.Width, best.Height).Frame;
        return desired.IsEmpty ? null : Layout(best.Side, desired.Width, desired.Height);

        Size ToContent(double w, double h) => new(w / scale - 2 * FramePadding, h / scale - 2 * FramePadding);

        (Size Frame, bool Fits, bool CanReflow) MeasureOuter(double width, double height)
        {
            var key = new Size(width, height);
            if (measurements.TryGetValue(key, out var cached)) return cached;
            var limit = ToContent(width, height);
            if (!double.IsFinite(limit.Width) || !double.IsFinite(limit.Height)) return (Size.Empty, false, false);
            var (size, canReflow) = measure(limit);
            if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)) return (Size.Empty, false, false);
            var requiredWidth = RoundOut(size.Width + 2 * FramePadding, scale);
            var requiredHeight = RoundOut(size.Height + 2 * FramePadding, scale);
            return measurements[key] = (new Size(Math.Clamp(requiredWidth, minWidth, width),
                Math.Clamp(requiredHeight, minHeight, height)), requiredWidth <= width && requiredHeight <= height, canReflow);
        }

        HoverPreviewLayout Layout(HoverPreviewSide side, double w, double h)
        {
            var x = side switch
            {
                HoverPreviewSide.Right => right,
                HoverPreviewSide.Left => left - w,
                _ => Math.Clamp(Math.Floor(pointer.X), bounds.Left, bounds.Right - w),
            };
            var y = side switch
            {
                HoverPreviewSide.Below => below,
                HoverPreviewSide.Above => above - h,
                _ => Math.Clamp(Math.Floor(pointer.Y), bounds.Top, bounds.Bottom - h),
            };
            return new HoverPreviewLayout(new Rect(x, y, w, h), ToContent(w, h), side);
        }
    }

    // Convert a DIP size back to physical pixels without rounding an exact device-pixel
    // boundary up due solely to floating-point division/multiplication at fractional DPI.
    internal static double RoundOut(double size, double scale) => Math.Ceiling(size * scale - 1e-7);

    internal static HoverPreviewLayout GrowHeight(HoverPreviewLayout layout, Rect work, double scale, double deficit)
    {
        if (deficit <= 0 || !double.IsFinite(deficit)) return layout;
        var frame = layout.OuterBounds;
        var top = Math.Ceiling(work.Top);
        var bottom = Math.Floor(work.Bottom);
        var maxHeight = Math.Floor((bottom - top) / 2);
        if (layout.Side == HoverPreviewSide.Above) maxHeight = Math.Min(maxHeight, frame.Bottom - top);
        if (layout.Side == HoverPreviewSide.Below) maxHeight = Math.Min(maxHeight, bottom - frame.Top);
        var height = Math.Min(maxHeight, frame.Height + Math.Max(1, RoundOut(deficit, scale)));
        if (height <= frame.Height) return layout;
        frame.Y = layout.Side == HoverPreviewSide.Above ? frame.Bottom - height : Math.Min(frame.Top, bottom - height);
        frame.Height = height;
        return layout with { OuterBounds = frame, ContentLimit = new Size(layout.ContentLimit.Width, height / scale - 2 * FramePadding) };
    }

    private static bool Finite(Rect rect)
        => !rect.IsEmpty && double.IsFinite(rect.X) && double.IsFinite(rect.Y)
            && double.IsFinite(rect.Right) && double.IsFinite(rect.Bottom)
            && rect.Width > 0 && rect.Height > 0;
}
