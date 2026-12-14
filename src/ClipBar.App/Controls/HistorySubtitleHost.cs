using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ClipBar.App.Controls;

/// <summary>Lets a fitting history subtitle keep the same native text layout as the row changes width.</summary>
public sealed class HistorySubtitleHost : Decorator
{
    private TextBlock? _measuredText;
    private double _fitWidth;
    private double _arrangeWidth;

    protected override Size MeasureOverride(Size constraint)
    {
        _arrangeWidth = double.PositiveInfinity;
        if (Child is not TextBlock { TextWrapping: TextWrapping.NoWrap, TextAlignment: TextAlignment.Left,
            FlowDirection: FlowDirection.LeftToRight, Background: null } text || !double.IsPositiveInfinity(constraint.Height))
        {
            _measuredText = null;
            return base.MeasureOverride(constraint);
        }

        // The last fit threshold is only a hint to avoid probing on every narrow width.
        // A fitting result always comes from a current WPF Measure, including after a rebind.
        if (!ReferenceEquals(_measuredText, text) || !text.IsMeasureValid || constraint.Width >= _fitWidth)
        {
            text.Measure(new Size(double.PositiveInfinity, constraint.Height));
            // DesiredSize can round down to a device pixel; leave room for the unrounded line.
            _fitWidth = text.DesiredSize.Width + 1 / VisualTreeHelper.GetDpi(text).DpiScaleX;
            _measuredText = text;
            if (constraint.Width >= _fitWidth)
            {
                _arrangeWidth = _fitWidth;
                return text.DesiredSize;
            }
        }

        return base.MeasureOverride(constraint);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(0, 0, Math.Min(_arrangeWidth, finalSize.Width), finalSize.Height));
        return finalSize;
    }
}
