using System.Windows;
using System.Windows.Media;

namespace ClipBar.App.Services;

/// <summary>
/// Shared UI typography values usable without Application resources. Individual windows may
/// still require App.xaml for their existing control templates and converters.
/// </summary>
public static class AppTypography
{
    /// <summary>Primary UI family with a Windows fallback for systems without YaHei UI.</summary>
    public static FontFamily UiFontFamily { get; } = new("Microsoft YaHei UI, Segoe UI");

    public static double BodySize { get; } = 13d;
    public static double SecondarySize { get; } = 12d;
    public static double MetadataSize { get; } = 11d;
    public static double TitleSize { get; } = 18d;

    public static FontWeight NormalWeight => FontWeights.Normal;
    public static FontWeight SemiBoldWeight => FontWeights.SemiBold;
}
