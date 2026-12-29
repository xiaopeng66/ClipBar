using ClipBar.Core.Models;
using Microsoft.Data.Sqlite;

namespace ClipBar.Core.Clipboard;

public sealed partial class SqliteClipRepository
{
    public Task<IReadOnlyList<ClipItem>> QueryAsync(ClipFilter filter, string? search, int limit = 200, CancellationToken cancellationToken = default)
        => QueryAsync(filter, search, null, limit, cancellationToken);

    public async Task<IReadOnlyList<ClipItem>> QueryAsync(ClipFilter filter, string? search, string? collectionId,
        int limit = 200, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken, enableHistoryMmap: true).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var where = AddHistoryQueryFilters(command, filter, search, collectionId);
        var matching = where.Count > 0 ? string.Join(" AND ", where) + " AND " : string.Empty;
        // Select the ordinary budget by narrow keys, then read complete rows in final order.
        // Protected rows and the budget share one statement and therefore one read snapshot.
        command.CommandText = $"""
            SELECT {ClipColumns} FROM clips
            WHERE {matching}(is_pinned<>0 OR collection_id IS NOT NULL OR id IN (
                SELECT id FROM clips WHERE {matching}is_pinned=0 AND collection_id IS NULL
                ORDER BY updated_at DESC,id ASC LIMIT $limit
            ))
            ORDER BY is_pinned DESC,updated_at DESC,id ASC;
            """;
        command.Parameters.AddWithValue("$limit", Math.Max(0, limit));
        var result = new List<ClipItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(ReadItem(reader));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private enum HistoryDirection { First, Next, Prev, Last }

    // Instance-scoped, opt-in diagnostics: no payload content is retained, no global listener
    // or database is installed. Consumers can inspect the exact executed SQL and its bounds.
    internal Action<HistoryQueryObservation>? HistoryQueryObserved { get; set; }
    internal sealed record HistoryQueryObservation(string Operation, string Sql,
        IReadOnlyDictionary<string, object> Parameters, double Milliseconds, int RowsRead, int ObjectsCreated);

    public Task<HistoryPage> FirstAsync(HistoryPageRequest request, CancellationToken cancellationToken = default)
        => ReadHistoryPageAsync(request, HistoryDirection.First, null, cancellationToken);

    public Task<HistoryPage> NextAsync(HistoryPageRequest request, HistoryPageCursor after,
        CancellationToken cancellationToken = default)
        => ReadHistoryPageAsync(request, HistoryDirection.Next, after, cancellationToken);

    public Task<HistoryPage> PrevAsync(HistoryPageRequest request, HistoryPageCursor before,
        CancellationToken cancellationToken = default)
        => ReadHistoryPageAsync(request, HistoryDirection.Prev, before, cancellationToken);

    public Task<HistoryPage> LastAsync(HistoryPageRequest request, CancellationToken cancellationToken = default)
        => ReadHistoryPageAsync(request, HistoryDirection.Last, null, cancellationToken);

    public async Task<HistoryPage> QueryHistoryPageAsync(ClipFilter filter, string? search, string? collectionId,
        string? source, HistoryPageCursor? after, int pageSize, CancellationToken cancellationToken = default)
    {
        // Legacy callers have neither a stamp nor a page number. Keep their three-key cursor
        // contract, but share the bounded seek implementation rather than the old tuple scan.
        var page = await ReadHistoryPageAsync(new(filter, search, collectionId, source, pageSize),
            after is null ? HistoryDirection.First : HistoryDirection.Next, after, cancellationToken,
            legacy: true).ConfigureAwait(false);
        return page with { NextCursor = page.NextCursor is { } next
            ? new HistoryPageCursor(next.PinRank, next.UpdatedAt, next.Id) : null };
    }

    private async Task<HistoryPage> ReadHistoryPageAsync(HistoryPageRequest request, HistoryDirection direction,
        HistoryPageCursor? boundary, CancellationToken cancellationToken, bool legacy = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.PageSize);
        cancellationToken.ThrowIfCancellationRequested();
        var scope = new HistoryPageScope(request.Filter, request.Search?.Trim() ?? string.Empty,
            request.CollectionId, string.IsNullOrEmpty(request.Source) ? HistorySource.All : request.Source.ToUpperInvariant(),
            request.PageSize);
        if (scope.Source == HistorySource.All.ToUpperInvariant()) scope = scope with { Source = HistorySource.All };
        var relative = direction is HistoryDirection.Next or HistoryDirection.Prev;
        if (relative && !legacy && (boundary is not { } bound || bound.Scope != scope
            || bound.DataStamp is null || request.ExpectedStamp != bound.DataStamp
            || request.PageNumber != bound.PageNumber))
            throw new ArgumentException("Relative history cursors require their original scope, stamp and current page number.", nameof(boundary));

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken, enableHistoryMmap: true).ConfigureAwait(false);
        // Deferred is intentional: this is a WAL read snapshot, never a writer reservation.
        using var transaction = connection.BeginTransaction(deferred: true);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT store_identity,history_revision FROM retention_state WHERE singleton=1;";
        HistoryDataStamp stamp;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("History snapshot metadata is missing.");
            stamp = new HistoryDataStamp(reader.GetString(0), reader.GetInt64(1));
        }
        if (relative && !legacy && request.ExpectedStamp != stamp)
            throw new HistoryPageStaleException(request.ExpectedStamp!, stamp);

        var filters = AddHistoryQueryFilters(command, request.Filter, request.Search, request.CollectionId);
        if (scope.Source != HistorySource.All)
        {
            connection.CreateFunction<string?, bool>("history_source_matches",
                app => string.Equals(HistorySource.GetIdentity(app), request.Source, StringComparison.OrdinalIgnoreCase),
                isDeterministic: true);
            filters.Add("history_source_matches(source_app)");
        }
        // This exact predicate and binding set is reused by COUNT, tail scan and every seek.
        var matching = HistoryWhere(filters);
        var pageNumber = direction switch
        {
            HistoryDirection.Next => checked((boundary?.PageNumber ?? 1) + 1),
            HistoryDirection.Prev => Math.Max(1, (boundary?.PageNumber ?? 2) - 1),
            _ => 1,
        };
        var take = request.PageSize;
        var hasPrev = direction == HistoryDirection.Next;
        var hasNext = direction == HistoryDirection.Prev;
        if (direction == HistoryDirection.Last)
        {
            command.CommandText = $"SELECT COUNT(*) FROM clips {matching};";
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            Observe("Last.Count", command, clock, 1, 0);
            pageNumber = count == 0 ? 1 : checked((int)(1 + (count - 1) / request.PageSize));
            take = count == 0 ? 0 : checked((int)(1 + (count - 1) % request.PageSize));
            hasPrev = pageNumber > 1;
        }

        var reverse = direction is HistoryDirection.Prev or HistoryDirection.Last;
        var order = reverse ? "is_pinned ASC,updated_at ASC,id COLLATE BINARY DESC"
            : "is_pinned DESC,updated_at DESC,id COLLATE BINARY ASC";
        var index = request.Filter == ClipFilter.All
            ? request.CollectionId is null ? "idx_clips_order" : "idx_clips_collection"
            : request.CollectionId is null ? "idx_clips_kind_order" : "idx_clips_kind_collection";
        var rows = new List<ClipItem>(Math.Min(take, 500));
        HistoryPageCursor? first = null;
        HistoryPageCursor? last = null;
        var probe = false;
        if (take > 0)
        {
            // Splitting the mixed-direction lexicographic key avoids scanning an equal-time
            // ID prefix or sorting the entire match set. Share the remaining P+1 across seeks.
            string[] seeks = boundary is null ? [string.Empty] : reverse
                ? ["is_pinned=$pin AND updated_at=$updatedAt AND id COLLATE BINARY<$id",
                   "is_pinned=$pin AND updated_at>$updatedAt", "is_pinned>$pin"]
                : ["is_pinned=$pin AND updated_at=$updatedAt AND id COLLATE BINARY>$id",
                   "is_pinned=$pin AND updated_at<$updatedAt", "is_pinned<$pin"];
            if (boundary is { } cursor)
            {
                command.Parameters.AddWithValue("$pin", cursor.PinRank);
                command.Parameters.AddWithValue("$updatedAt", cursor.UpdatedAt);
                command.Parameters.AddWithValue("$id", cursor.Id);
            }
            var limit = command.Parameters.Add("$limit", SqliteType.Integer);
            for (var segment = 0; segment < seeks.Length && !probe; segment++)
            {
                var seek = seeks[segment];
                var where = matching + (seek.Length == 0 ? string.Empty
                    : matching.Length == 0 ? "WHERE " + seek : " AND " + seek);
                command.CommandText = $"SELECT {ClipColumns} FROM clips INDEXED BY {index} {where} ORDER BY {order} LIMIT $limit;";
                limit.Value = (long)take + (direction == HistoryDirection.Last ? 0 : 1) - rows.Count;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var read = 0;
                var hydrated = 0;
                await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        read++;
                        if (rows.Count == take) { probe = true; break; }
                        var item = ReadItem(reader);
                        hydrated++;
                        rows.Add(item);
                        // Keep the raw SQLite rank at the boundaries, not the model's bool.
                        last = new HistoryPageCursor(reader.GetInt64(8), item.UpdatedAt, item.Id, scope, stamp, pageNumber);
                        first ??= last;
                    }
                }
                Observe($"{direction}.Rows.{segment}", command, clock, read, hydrated);
            }
        }
        if (direction is HistoryDirection.First or HistoryDirection.Next) hasNext = probe;
        if (direction == HistoryDirection.Prev) hasPrev = probe;
        if (reverse)
        {
            rows.Reverse();
            (first, last) = (last, first);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new HistoryPage(rows, hasNext ? last : null, first, last, pageNumber, hasPrev, hasNext, stamp);

        void Observe(string operation, SqliteCommand executed, System.Diagnostics.Stopwatch clock, int read, int created)
        {
            clock.Stop();
            HistoryQueryObserved?.Invoke(new HistoryQueryObservation(operation, executed.CommandText,
                executed.Parameters.Cast<SqliteParameter>().ToDictionary(parameter => parameter.ParameterName,
                    parameter => parameter.Value!), clock.Elapsed.TotalMilliseconds, read, created));
        }
    }

    public async Task<IReadOnlyList<string?>> GetHistorySourcesAsync(ClipFilter filter, string? search, string? collectionId,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken, enableHistoryMmap: true).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var where = AddHistoryQueryFilters(command, filter, search, collectionId);
        command.CommandText = $"""
            SELECT source_app FROM (
                SELECT DISTINCT source_app FROM clips {HistoryWhere(where)}
            ) ORDER BY source_app;
            """;
        var result = new List<string?>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static string HistoryWhere(List<string> where)
        => where.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", where);

    private static List<string> AddHistoryQueryFilters(
        SqliteCommand command, ClipFilter filter, string? search, string? collectionId)
    {
        var where = new List<string>();
        if (filter != ClipFilter.All)
        {
            where.Add("kind=$kind");
            command.Parameters.AddWithValue("$kind", (int)ToKind(filter));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            // Search decoded paths, not JSON escape fragments (F-060). Invalid stored JSON
            // and non-array values must not abort a search or become searchable paths.
            where.Add("""
                (text LIKE $q ESCAPE '\' OR source_app LIKE $q ESCAPE '\' OR EXISTS (
                    SELECT 1 FROM json_each(CASE WHEN json_valid(file_paths)
                        THEN CASE WHEN json_type(file_paths)='array' THEN file_paths ELSE '[]' END
                        ELSE '[]' END) AS paths
                    WHERE paths.type='text' AND paths.value LIKE $q ESCAPE '\'
                ))
                """);
            command.Parameters.AddWithValue("$q", $"%{EscapeLike(search.Trim())}%");
        }
        if (collectionId is not null)
        {
            where.Add("collection_id=$collectionId");
            command.Parameters.AddWithValue("$collectionId", collectionId);
        }
        return where;
    }

    public async Task<string?> DeleteAsync(string id, CancellationToken cancellationToken = default)
        => (await DeleteSnapshotAsync(id, cancellationToken).ConfigureAwait(false))?.ImagePath;

    public Task<IReadOnlyList<string>> ClearAsync(bool includePinned = false, CancellationToken cancellationToken = default)
        => DeleteImageCandidatesAsync(includePinned
            ? "DELETE FROM clips RETURNING image_path;"
            : "DELETE FROM clips WHERE is_pinned=0 AND collection_id IS NULL RETURNING image_path;",
            cancellationToken);

    private const string TrimSql = """
        DELETE FROM clips WHERE id IN (
            SELECT id FROM clips WHERE is_pinned=0 AND collection_id IS NULL
            ORDER BY updated_at DESC,id ASC LIMIT -1 OFFSET $offset
        ) RETURNING image_path;
        """;

    public Task<IReadOnlyList<string>> TrimAsync(int maxNonPinned, CancellationToken cancellationToken = default)
        => DeleteImageCandidatesAsync(TrimSql, cancellationToken, ("$offset", Math.Max(0, maxNonPinned)));

    // RETURNING keeps candidate enumeration and deletion in one statement. A transaction also
    // keeps cancellation/reader failures from exposing a partial successful deletion to callers.
    private async Task<IReadOnlyList<string>> DeleteImageCandidatesAsync(string sql, CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var images = await DeleteImageCandidatesUnderTransactionAsync(connection, transaction, sql,
            cancellationToken, parameters).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return images;
    }

    private async Task<IReadOnlyList<string>> DeleteImageCandidatesUnderTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, string sql, CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        var images = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                if (!reader.IsDBNull(0) && NormalizeImagePath(reader.GetString(0)) is { } path) images.Add(path);
        }
        cancellationToken.ThrowIfCancellationRequested();
        // These are candidates only. Shared rows/undo images must be checked by the App before release.
        return images.ToList();
    }

    public async Task<IReadOnlyList<string>> GetImagePathsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT image_path FROM clips WHERE image_path IS NOT NULL;";
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (NormalizeImagePath(reader.GetString(0)) is { } path) result.Add(path);
        return result.ToList();
    }

    public async Task<bool> IsImageReferencedAsync(string imagePath, CancellationToken cancellationToken = default)
        => (await GetReferencedImagePathsAsync([imagePath], cancellationToken).ConfigureAwait(false)).Count != 0;

    public async Task<IReadOnlySet<string>> GetReferencedImagePathsAsync(
        IReadOnlyList<string> imagePaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imagePaths);
        cancellationToken.ThrowIfCancellationRequested();
        if (imagePaths.Count > IBatchImageReferenceRepository.MaxCandidates)
            throw new ArgumentOutOfRangeException(nameof(imagePaths), "At most 64 candidates are supported.");

        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in imagePaths)
            if (NormalizeImagePath(candidate) is { } path) pending.Add(path);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (pending.Count == 0) return referenced;

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // Stream the covering index once per batch, retaining only candidate-sized sets. Raw
        // SQL equality/NOCASE would lose legacy separator, dot-segment and Unicode equivalence.
        command.CommandText = "SELECT image_path FROM clips WHERE image_path IS NOT NULL;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NormalizeImagePath(reader.GetString(0)) is { } path && pending.Remove(path))
            {
                referenced.Add(path);
                if (pending.Count == 0) break;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return referenced;
    }
}
