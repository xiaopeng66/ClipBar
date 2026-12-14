using System.Globalization;
using System.Text;

namespace ClipBar.Core.Clipboard;

internal static class CollectionName
{
    internal static (string Name, string Key) Validate(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Any(character => char.IsControl(character)
                || char.GetUnicodeCategory(character) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            throw new ArgumentException("A collection name cannot contain control characters or line breaks.", nameof(name));
        var normalized = name.Trim().Normalize(NormalizationForm.FormC);
        var length = new StringInfo(normalized).LengthInTextElements;
        if (length is < 1 or > 40)
            throw new ArgumentException("A collection name must contain 1 to 40 text elements.", nameof(name));
        return (normalized, normalized.ToUpperInvariant().Normalize(NormalizationForm.FormC));
    }
}
