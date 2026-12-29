using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ClipBar.App.Controls;

/// <summary>Lets a fitting history subtitle keep the same native text layout as the row changes width.</summary>
public sealed class HistorySubtitleHost : Decorator
{
    private TextBlock? _clippedText;
    private double _clippedWidth;
    private double _arrangeWidth;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not TextBlock { TextWrapping: TextWrapping.NoWrap, TextAlignment: TextAlignment.Left,
            FlowDirection: FlowDirection.LeftToRight, Background: null } text || !double.IsPositiveInfinity(constraint.Height))
        {
            _clippedText = null;
            _arrangeWidth = double.PositiveInfinity;
            return base.MeasureOverride(constraint);
        }

        if (ReferenceEquals(_clippedText, text) && constraint.Width <= _clippedWidth)
        {
            _clippedWidth = constraint.Width;
            return base.MeasureOverride(constraint);
        }

        text.Measure(new Size(double.PositiveInfinity, constraint.Height));
        // DesiredSize can round down to a device pixel; leave room for the unrounded line.
        var fitWidth = text.DesiredSize.Width + 1 / VisualTreeHelper.GetDpi(text).DpiScaleX;
        if (constraint.Width >= fitWidth)
        {
            _clippedText = null;
            _arrangeWidth = fitWidth;
            return text.DesiredSize;
        }

        _clippedText = text;
        _clippedWidth = constraint.Width;
        _arrangeWidth = double.PositiveInfinity;
        return base.MeasureOverride(constraint);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(0, 0, Math.Min(_arrangeWidth, finalSize.Width), finalSize.Height));
        return finalSize;
    }
}
