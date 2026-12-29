using System.Globalization;
using System.Text;

namespace ClipBar.App.Services;

public static class HtmlFormatHelper
{
    public const int MaxFragmentCharacters = ClipboardMonitor.MaxTextLength;
    private const string HeaderTemplate =
        "Version:0.9\r\n" +
        "StartHTML:{0:D10}\r\n" +
        "EndHTML:{1:D10}\r\n" +
        "StartFragment:{2:D10}\r\n" +
        "EndFragment:{3:D10}\r\n";

    public static string? ExtractFragment(string? htmlFormat)
        => ExtractFragment(htmlFormat, out _);

    internal static string? ExtractFragment(string? htmlFormat, out int fragmentLength)
    {
        fragmentLength = 0;
        if (string.IsNullOrWhiteSpace(htmlFormat))
        {
            return null;
        }

        try
        {
            if (!TryReadFragmentOffsets(htmlFormat, out var start, out var end)
                || end <= start || end > Platform.ClipboardPayloadReader.MaxHtmlBytes)
                return null;

            var fragmentStart = GetCharacterIndexAtByteOffset(htmlFormat, start);
            if (fragmentStart < 0) return null;
            var fragmentEnd = GetCharacterIndexAtByteOffset(htmlFormat, end - start, fragmentStart);
            if (fragmentEnd > fragmentStart)
            {
                fragmentLength = fragmentEnd - fragmentStart;
                var length = Math.Min(fragmentLength, MaxFragmentCharacters);
                if (length > 0 && length < fragmentLength
                    && char.IsHighSurrogate(htmlFormat[fragmentStart + length - 1]))
                    length--;
                return htmlFormat.Substring(fragmentStart, length);
            }
        }
        catch (ArgumentException)
        {
        }

        // The offsets are the only thing that tells us where the fragment begins. When they are
        // missing or out of range, the raw buffer (CF_HTML header included) is not HTML we can
        // render, so drop the HTML and keep the plain-text clip instead of storing the header.
        return null;
    }

    private static int GetCharacterIndexAtByteOffset(string text, int byteOffset, int startIndex = 0)
    {
        if (byteOffset <= text.Length - startIndex && Ascii.IsValid(text.AsSpan(startIndex, byteOffset)))
            return startIndex + byteOffset;

        var bytes = 0;
        for (var index = startIndex; index < text.Length; index++)
        {
            if (bytes == byteOffset) return index;
            if (!Rune.TryGetRuneAt(text, index, out var scalar)) return -1;
            var width = scalar.Utf8SequenceLength;
            if (bytes + width > byteOffset) return -1;
            bytes += width;
            index += scalar.Utf16SequenceLength - 1;
        }
        return bytes == byteOffset ? text.Length : -1;
    }

    public static string Build(string fragment, string? plainText)
    {
        var (before, after) = TableContext(fragment);
        var prefix = $"<html><body>{before}<!--StartFragment-->";
        var suffix = $"<!--EndFragment-->{after}</body></html>";
        var htmlStart = Encoding.UTF8.GetByteCount(string.Format(CultureInfo.InvariantCulture, HeaderTemplate, 0, 0, 0, 0));
        var fragmentStart = htmlStart + Encoding.UTF8.GetByteCount(prefix);
        var fragmentEnd = fragmentStart + Encoding.UTF8.GetByteCount(fragment);
        var htmlEnd = fragmentEnd + Encoding.UTF8.GetByteCount(suffix);

        var header = string.Format(CultureInfo.InvariantCulture, HeaderTemplate, htmlStart, htmlEnd, fragmentStart, fragmentEnd);
        return header + prefix + fragment + suffix;
    }

    private static (string Before, string After) TableContext(ReadOnlySpan<char> fragment)
    {
        var opening = fragment.TrimStart(" \t\r\n\f");
        while (opening.StartsWith("<!--"))
        {
            var commentEnd = opening[4..].IndexOf("-->");
            if (commentEnd < 0) return ("", "");
            opening = opening[(4 + commentEnd + 3)..].TrimStart(" \t\r\n\f");
        }
        if (!opening.StartsWith("<")) return ("", "");
        var end = opening.IndexOfAny(" \t\r\n\f>");
        if (end is < 3 or > 9 || !opening[end..].Contains('>')) return ("", "");
        return opening[1..end].ToString().ToLowerInvariant() switch
        {
            "td" or "th" => ("<table><tr>", "</tr></table>"),
            "tr" or "thead" or "tbody" or "tfoot" or "caption" or "colgroup" or "col" => ("<table>", "</table>"),
            _ => ("", ""),
        };
    }

    private static bool TryReadFragmentOffsets(ReadOnlySpan<char> text, out int start, out int end)
    {
        start = end = -1;
        var htmlStart = -1;
        var htmlEnd = -1;
        var headerBytes = 0;
        var remaining = text;
        while (!remaining.IsEmpty)
        {
            var bodyStart = htmlStart > 0 ? htmlStart : start;
            if (bodyStart >= 0 && headerBytes >= bodyStart) break;
            var length = remaining.IndexOfAny('\r', '\n');
            if (length < 0) break;
            var line = remaining[..length].Trim(" \t");
            var colon = line.IndexOf(':');
            if (colon < 1 || line[0] == '<') break;
            var key = line[..colon];
            var value = line[(colon + 1)..].TrimStart(" \t");
            if (key.Equals("StartFragment", StringComparison.OrdinalIgnoreCase))
            {
                if (start >= 0 || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out start)) return false;
            }
            else if (key.Equals("EndFragment", StringComparison.OrdinalIgnoreCase))
            {
                if (end >= 0 || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out end)) return false;
            }
            else if (key.Equals("StartHTML", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out htmlStart)) return false;
            }
            else if (key.Equals("EndHTML", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out htmlEnd)) return false;
            }

            var newline = remaining[length..].StartsWith("\r\n") ? 2 : 1;
            headerBytes += Encoding.UTF8.GetByteCount(remaining[..(length + newline)]);
            remaining = remaining[(length + newline)..];
        }
        return start >= headerBytes && start >= htmlStart && end >= 0 && (htmlEnd <= 0 || end <= htmlEnd);
    }
}
