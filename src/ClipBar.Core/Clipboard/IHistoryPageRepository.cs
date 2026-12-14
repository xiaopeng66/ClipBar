using ClipBar.Core.Models;

namespace ClipBar.Core.Clipboard;

public interface IHistoryPageRepository
{
    /// <summary>Reads the first page in the stable history order.</summary>
    Task<HistoryPage> FirstAsync(HistoryPageRequest request, CancellationToken cancellationToken = default);

    /// <summary>Reads the page immediately after the supplied exclusive cursor.</summary>
    Task<HistoryPage> NextAsync(HistoryPageRequest request, HistoryPageCursor after,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the page immediately before the supplied first-row cursor.</summary>
    Task<HistoryPage> PrevAsync(HistoryPageRequest request, HistoryPageCursor before,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the final page using a short count-and-reverse read transaction.</summary>
    Task<HistoryPage> LastAsync(HistoryPageRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compatibility query for callers that only support forward cursor paging. New callers must
    /// use FirstAsync/NextAsync/PrevAsync/LastAsync so a scope and data stamp are carried along.
    /// </summary>
    async Task<HistoryPage> QueryHistoryPageAsync(ClipFilter filter, string? search, string? collectionId,
        string? source, HistoryPageCursor? after, int pageSize, CancellationToken cancellationToken = default)
    {
        var request = new HistoryPageRequest(filter, search, collectionId, source, pageSize, null, 1);
        return after is { } cursor
            ? await NextAsync(request, cursor, cancellationToken).ConfigureAwait(false)
            : await FirstAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Distinct stored source names for the entire type, search and collection scope.</summary>
    Task<IReadOnlyList<string?>> GetHistorySourcesAsync(ClipFilter filter, string? search, string? collectionId,
        CancellationToken cancellationToken = default);
}

public sealed record HistoryPageRequest(
    ClipFilter Filter,
    string? Search,
    string? CollectionId,
    string? Source,
    int PageSize,
    HistoryDataStamp? ExpectedStamp = null,
    int PageNumber = 1)
{
    public HistoryPageRequest WithPage(int page) => this with { PageNumber = Math.Max(1, page) };
}

public sealed record HistoryDataStamp(string StoreIdentity, long HistoryRevision);

public sealed record HistoryPage(
    IReadOnlyList<ClipItem> Items,
    HistoryPageCursor? NextCursor,
    HistoryPageCursor? FirstCursor = null,
    HistoryPageCursor? LastCursor = null,
    int PageNumber = 1,
    bool HasPrev = false,
    bool HasNext = false,
    HistoryDataStamp? DataStamp = null,
    bool IsStale = false)
{
    // Kept for old probe/test callers that only know the original two-field result.
    public HistoryPage(IReadOnlyList<ClipItem> items, HistoryPageCursor? nextCursor)
        : this(items, nextCursor, null, null, 1, false, nextCursor is not null, null, false) { }
}

/// <summary>Membership and ordering inputs attached to every non-legacy cursor.</summary>
public sealed record HistoryPageScope(ClipFilter Filter, string Search, string? CollectionId, string Source, int PageSize);

/// <summary>The raw SQLite key, plus the scope, read snapshot and page that produced it.</summary>
public readonly record struct HistoryPageCursor(long PinRank, long UpdatedAt, string Id,
    HistoryPageScope? Scope = null, HistoryDataStamp? DataStamp = null, int PageNumber = 1);

public sealed class HistoryPageStaleException : InvalidOperationException
{
    public HistoryPageStaleException(HistoryDataStamp expected, HistoryDataStamp actual)
        : base("The history page data stamp is no longer current.")
    {
        Expected = expected;
        Actual = actual;
    }

    public HistoryDataStamp Expected { get; }
    public HistoryDataStamp Actual { get; }
}
