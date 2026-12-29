namespace ClipBar.Core.Models;

public sealed class ClipItem
{
    public ClipItem() : this(Guid.NewGuid().ToString("N")) { }

    internal ClipItem(string id) => Id = id;

    public string Id { get; set; }

    public ClipKind Kind { get; set; }

    /// <summary>Plain text, or a searchable fallback for files/images.</summary>
    public string? Text { get; set; }

    public string? Html { get; set; }

    public ClipTruncation Truncation { get; set; }

    public bool IsTruncated => Kind switch
    {
        ClipKind.Text => (Truncation & (ClipTruncation.Text | ClipTruncation.Html)) != ClipTruncation.None,
        ClipKind.Files => (Truncation & ClipTruncation.Files) != ClipTruncation.None,
        _ => false,
    };

    public string? ImagePath { get; set; }

    public List<string> FilePaths { get; set; } = [];

    public string? SourceApp { get; set; }

    public string Hash { get; set; } = string.Empty;

    public bool IsPinned { get; set; }

    /// <summary>Optional single collection membership; independent of pinning.</summary>
    public string? CollectionId { get; set; }

    public bool IsFavorite => CollectionId is not null;

    public bool IsProtected => IsPinned || IsFavorite;

    public long CreatedAt { get; set; }

    public long UpdatedAt { get; set; }

    public long SizeBytes { get; set; }

    public int ImageWidth { get; set; }

    public int ImageHeight { get; set; }

    public ClipItem Clone()
    {
        var copy = (ClipItem)MemberwiseClone();
        copy.FilePaths = [.. FilePaths];
        return copy;
    }

    public string DisplayText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Text))
            {
                return Text;
            }

            return Kind switch
            {
                ClipKind.Image => ImageWidth > 0 && ImageHeight > 0
                    ? $"图片 {ImageWidth}×{ImageHeight}"
                    : "图片",
                ClipKind.Files => FilePaths.Count == 0
                    ? "文件"
                    : string.Join("\n", FilePaths.Select(Path.GetFileName)),
                _ => string.Empty,
            };
        }
    }
}

[Flags]
public enum ClipTruncation
{
    None = 0,
    Text = 1,
    Html = 2,
    Files = 4,
}
