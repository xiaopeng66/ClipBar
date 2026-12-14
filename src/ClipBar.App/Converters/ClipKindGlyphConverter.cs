using System.Globalization;
using System.Windows;
using System.Windows.Data;
using ClipBar.Core.Models;
using Wpf.Ui.Controls;

namespace ClipBar.App.Converters;

/// <summary>Type identity remains available when the image is missing or colours are unavailable.</summary>
public sealed class ClipKindGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value switch
        {
            ClipKind.Image => SymbolRegular.Image24,
            ClipKind.Files => SymbolRegular.Document24,
            _ => SymbolRegular.TextDescription24,
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => DependencyProperty.UnsetValue;
}
