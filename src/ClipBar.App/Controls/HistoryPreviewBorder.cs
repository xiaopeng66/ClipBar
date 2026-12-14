using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ClipBar.App.Controls;

/// <summary>Supplies the preview's current measure constraint, not a recycled row's old arranged width.</summary>
public sealed class HistoryPreviewBorder : Border
{
    private static readonly DependencyPropertyKey ContentMeasureWidthPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(ContentMeasureWidth), typeof(double), typeof(HistoryPreviewBorder), new PropertyMetadata(0d));

    public static readonly DependencyProperty ContentMeasureWidthProperty = ContentMeasureWidthPropertyKey.DependencyProperty;

    public double ContentMeasureWidth => (double)GetValue(ContentMeasureWidthProperty);

    protected override Size MeasureOverride(Size constraint)
    {
        var width = double.IsFinite(constraint.Width)
            ? Math.Max(0, constraint.Width - BorderThickness.Left - BorderThickness.Right - Padding.Left - Padding.Right)
            : 0;
        SetValue(ContentMeasureWidthPropertyKey, width);
        if (Child is Image image && Window.GetWindow(this) is { } window && FindHistoryList() is { } history)
        {
            if (ResolveOwnerInputs(image, WidthProperty, window, history) && !HasOwners(image, window, history))
                return AbortOwnerChange();
            if (ResolveOwnerInputs(image, HeightProperty, window, history) && !HasOwners(image, window, history))
                return AbortOwnerChange();
        }
        return base.MeasureOverride(constraint);
    }

    private ListBox? FindHistoryList()
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ListBox history) return history;
        return null;
    }

    private bool HasOwners(Image image, Window window, ListBox history)
        => ReferenceEquals(Child, image) && ReferenceEquals(Window.GetWindow(this), window)
            && ReferenceEquals(FindHistoryList(), history);

    private Size AbortOwnerChange()
    {
        InvalidateMeasure();
        return new Size();
    }

    private static bool ResolveOwnerInputs(Image image, DependencyProperty property, Window window, ListBox history)
    {
        var expression = BindingOperations.GetMultiBindingExpression(image, property);
        if (expression is null) return false;
        var original = expression.ParentMultiBinding;
        var replace = false;
        foreach (var input in original.Bindings)
            if (input is Binding part && OwnerSource(part, window, history) is { } source
                && !ReferenceEquals(part.Source, source)) replace = true;
        if (!replace) return false;

        // New scratch templates can be measured before FindAncestor inputs attach. Resolve
        // those same owners now; the multi-binding remains the only writer of both sizes.
        var resolved = new MultiBinding
        {
            Converter = original.Converter,
            ConverterParameter = original.ConverterParameter,
            ConverterCulture = original.ConverterCulture,
            Mode = original.Mode,
            UpdateSourceTrigger = original.UpdateSourceTrigger,
        };
        foreach (var input in original.Bindings)
        {
            if (input is Binding part && OwnerSource(part, window, history) is { } source)
                resolved.Bindings.Add(new Binding
                {
                    Path = part.Path,
                    Source = source,
                    Mode = part.Mode,
                    UpdateSourceTrigger = part.UpdateSourceTrigger,
                });
            else resolved.Bindings.Add(input);
        }
        BindingOperations.SetBinding(image, property, resolved);
        return true;
    }

    private static object? OwnerSource(Binding binding, Window window, ListBox history)
        => binding.RelativeSource?.AncestorType == typeof(Window) || binding.Source is Window ? window
            : binding.RelativeSource?.AncestorType == typeof(ListBox) || binding.Source is ListBox ? history : null;
}
