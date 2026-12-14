namespace ClipBar.Core.Models;

/// <summary>A single collection and its total membership, independent of the current query.</summary>
public sealed class ClipCollection
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string NameKey { get; init; } = string.Empty;
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; init; }
    public int ItemCount { get; init; }
}
