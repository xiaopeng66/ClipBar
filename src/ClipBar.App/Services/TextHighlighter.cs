using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace ClipBar.App.Services;

/// <summary>
/// Marks the search term inside a title (A7). Two attached properties instead of a binding on
/// TextBlock.Text: the highlighter owns the Inlines, so recycling a row re-splits the new title
/// with the current term. The split logic is pure and unit-tested.
/// </summary>
public static class TextHighlighter
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source",
        typeof(string),
        typeof(TextHighlighter),
        new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty TermProperty = DependencyProperty.RegisterAttached(
        "Term",
        typeof(string),
        typeof(TextHighlighter),
        new PropertyMetadata(null, OnChanged));

    public static void SetSource(DependencyObject element, string? value) => element.SetValue(SourceProperty, value);

    public static string? GetSource(DependencyObject element) => (string?)element.GetValue(SourceProperty);

    public static void SetTerm(DependencyObject element, string? value) => element.SetValue(TermProperty, value);

    public static string? GetTerm(DependencyObject element) => (string?)element.GetValue(TermProperty);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock block)
        {
            Apply(block, GetSource(block), GetTerm(block));
        }
    }

    /// <summary>Splits <paramref name="text"/> into alternating non-match/match segments.</summary>
    public static IReadOnlyList<(string Text, bool Match)> Split(string? text, string? term)
        => Split(text, term, CultureInfo.CurrentCulture.CompareInfo);

    /// <summary>
    /// Culture-aware split with an injectable comparer for tests. The matched span is measured in
    /// the same comparison, not assumed to equal the needle's UTF-16 length: linguistic matches
    /// can expand or shrink (e.g. ß ↔ ss), and slicing a fixed length used to run past the string
    /// (F-004).
    /// </summary>
    internal static IReadOnlyList<(string Text, bool Match)> Split(string? text, string? term, CompareInfo comparer)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        return FindSegments(text, term, comparer) ?? [(text, false)];
    }

    private static List<(string Text, bool Match)>? FindSegments(string text, string? term, CompareInfo comparer)
    {
        var needle = term.AsSpan().Trim();
        if (needle.IsEmpty) return null;

        List<(string, bool)>? result = null;
        var index = 0;
        while (index < text.Length)
        {
            var offset = comparer.IndexOf(text.AsSpan(index), needle, CompareOptions.IgnoreCase, out var matchLength);
            if (offset < 0 || matchLength == 0)
            {
                result?.Add((text[index..], false));
                break;
            }

            result ??= [];
            var hit = index + offset;
            if (offset > 0)
            {
                result.Add((text[index..hit], false));
            }

            result.Add((text.Substring(hit, matchLength), true));
            index = hit + matchLength;
        }

        return result;
    }

    private static void Apply(TextBlock block, string? source, string? term)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrWhiteSpace(term)
            || FindSegments(source, term, CultureInfo.CurrentCulture.CompareInfo) is not { } segments)
        {
            // Most recycled rows have no active search term. Keep their title on TextBlock's
            // plain-text path instead of allocating a Run and InlineCollection per rebind.
            block.Text = source ?? string.Empty;
            return;
        }

        block.Inlines.Clear();
        var brush = HighlightBrush();
        foreach (var (text, match) in segments)
        {
            var run = new Run(text)
            {
                FontWeight = match ? AppTypography.SemiBoldWeight : AppTypography.NormalWeight,
            };
            if (match)
            {
                run.Background = brush;
            }

            block.Inlines.Add(run);
        }
    }

    // Per-accent cache: a frozen brush keyed by its colour, so a theme or accent change
    // produces a fresh brush instead of the first-run one living forever (R12-U-05).
    private static readonly Dictionary<Color, Brush> HighlightBrushCache = new();

    private static Brush HighlightBrush()
    {
        var accent = Application.Current?.TryFindResource("SystemAccentColor") as Color?;
        var color = accent ?? Color.FromRgb(0x00, 0x78, 0xD4);
        if (HighlightBrushCache.TryGetValue(color, out var cached))
        {
            return cached;
        }

        var brush = new SolidColorBrush(Color.FromArgb(0x55, color.R, color.G, color.B));
        brush.Freeze();
        HighlightBrushCache[color] = brush;
        return brush;
    }
}
