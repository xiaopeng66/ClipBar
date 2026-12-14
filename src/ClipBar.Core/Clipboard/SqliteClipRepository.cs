using System.Text.Json;
using ClipBar.Core.Models;
using ClipBar.Core.Settings;
using Microsoft.Data.Sqlite;

namespace ClipBar.Core.Clipboard;

public sealed partial class SqliteClipRepository : IAtomicClipCaptureRepository, IBatchImageReferenceRepository,
    IHistoryPageRepository, IRetentionCommitStoreV1
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private volatile bool _initialized;

    private const string ClipColumns = """
        id, kind, text, html, image_path, file_paths, source_app, hash,
        is_pinned, created_at, updated_at, size_bytes, image_width, image_height, truncation, collection_id
        """;

    public SqliteClipRepository(string databasePath)
    {
        _databasePath = Path.GetFullPath(databasePath);
        SqliteDatabaseBackup.ValidateManagedPath(_databasePath);
        // Private caches avoid SQLITE_LOCKED table locks. SQLite's busy timeout retries the
        // ordinary SQLITE_BUSY writer contention, while WAL lets readers run beside a writer.
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            ForeignKeys = true, // SQLite enforces this per connection, not per database.
        }.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken, bool pooling = true,
        bool enableHistoryMmap = false)
    {
        // History mappings must close with their connection, not remain idle in a pool.
        var connectionString = pooling && !enableHistoryMmap ? _connectionString
            : new SqliteConnectionStringBuilder(_connectionString) { Pooling = false }.ToString();
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var pragma = connection.CreateCommand();
            var mmapLimit = enableHistoryMmap ? 268_435_456L : 0L;
            pragma.CommandText = $"PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON; PRAGMA main.mmap_size = {mmapLimit};";
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            // Unsupported mmap can return zero or no row; read the effective cap separately.
            pragma.CommandText = "PRAGMA main.mmap_size;";
            var actualMmapLimit = await pragma.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (actualMmapLimit is long actual && (actual < 0 || actual > mmapLimit))
                throw new InvalidOperationException("SQLite returned an out-of-range mmap limit.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ClipItem> AddOrTouchAsync(ClipItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        PrepareCapturedItem(item);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var actual = await AddOrTouchUnderTransactionAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return actual;
    }

    public async Task<ClipCaptureResult> AddOrTouchAndTrimAsync(
        ClipItem item, long maxNonPinned, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        PrepareCapturedItem(item);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var actual = await AddOrTouchUnderTransactionAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
        var removed = await DeleteImageCandidatesUnderTransactionAsync(connection, transaction, TrimSql,
            cancellationToken, ("$offset", Math.Max(0L, maxNonPinned))).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ClipCaptureResult(actual, removed);
    }

    private void PrepareCapturedItem(ClipItem item)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (item.CreatedAt == 0) item.CreatedAt = now;
        item.UpdatedAt = now;
        item.ImagePath = NormalizeImagePath(item.ImagePath);
        var hasStructuredIdentity = item.Kind is ClipKind.Text or ClipKind.Files;
        item.Hash = hasStructuredIdentity || string.IsNullOrWhiteSpace(item.Hash) ? ClipHash.Compute(item) : item.Hash;
    }

    private async Task<ClipItem> AddOrTouchUnderTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, ClipItem item, CancellationToken cancellationToken)
    {
        if (item.Kind is ClipKind.Text or ClipKind.Files)
            await UpgradeLegacyHashAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO clips ({ClipColumns})
            VALUES ($id,$kind,$text,$html,$imagePath,$filePaths,$sourceApp,$hash,
                    $isPinned,$createdAt,$updatedAt,$sizeBytes,$imageWidth,$imageHeight,$truncation,$collectionId)
            ON CONFLICT(hash) DO UPDATE SET
                text = COALESCE(excluded.text, clips.text),
                html = COALESCE(excluded.html, clips.html),
                image_path = COALESCE(excluded.image_path, clips.image_path),
                file_paths = COALESCE(excluded.file_paths, clips.file_paths),
                source_app = COALESCE(excluded.source_app, clips.source_app),
                updated_at = excluded.updated_at,
                size_bytes = excluded.size_bytes,
                image_width = excluded.image_width,
                image_height = excluded.image_height,
                truncation = clips.truncation | excluded.truncation
            RETURNING {ClipColumns};
            """;
        BindItem(command, item);
        ClipItem actual;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The capture did not return its stored row.");
            actual = ReadItem(reader);
        }
        return actual;
    }

    private async Task UpgradeLegacyHashAsync(SqliteConnection connection, SqliteTransaction transaction, ClipItem item, CancellationToken cancellationToken)
    {
        // The write transaction reserves the database before lookup. Equal old hashes alone do
        // not prove equal content, and an already-canonical resident always takes precedence.
        await using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = $"""
            SELECT {ClipColumns} FROM clips
            WHERE hash=$legacyHash AND NOT EXISTS (SELECT 1 FROM clips WHERE hash=$hash);
            """;
        lookup.Parameters.AddWithValue("$legacyHash", ClipHash.ComputeLegacy(item));
        lookup.Parameters.AddWithValue("$hash", item.Hash);
        ClipItem? legacy = null;
        await using (var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) legacy = ReadItem(reader);
        }
        if (legacy is null || !ClipHash.HasSameContent(legacy, item)) return;
        await using var upgrade = connection.CreateCommand();
        upgrade.Transaction = transaction;
        upgrade.CommandText = "UPDATE clips SET hash=$hash WHERE id=$id;";
        upgrade.Parameters.AddWithValue("$hash", item.Hash);
        upgrade.Parameters.AddWithValue("$id", legacy.Id);
        await upgrade.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ClipItem?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ClipColumns} FROM clips WHERE id=$id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadItem(reader) : null;
    }

    public async Task SetPinnedAsync(string id, bool pinned, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE clips SET is_pinned=$pinned, updated_at=$now WHERE id=$id;";
        command.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM clips;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Global Int64 counts from one statement snapshot; no payloads or UI filters participate.</summary>
    public async Task<RetentionCountsV1> GetRetentionCountsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*),
                   COUNT(*) FILTER (WHERE is_pinned <> 0 OR collection_id IS NOT NULL),
                   COUNT(*) FILTER (WHERE is_pinned = 0 AND collection_id IS NULL)
            FROM clips;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("History statistics did not return a result.");
        return new RetentionCountsV1(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_initialized) await InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void BindItem(SqliteCommand command, ClipItem item)
    {
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$kind", (int)item.Kind);
        command.Parameters.AddWithValue("$text", (object?)item.Text ?? DBNull.Value);
        command.Parameters.AddWithValue("$html", (object?)item.Html ?? DBNull.Value);
        command.Parameters.AddWithValue("$imagePath", (object?)item.ImagePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$filePaths", JsonSerializer.Serialize(item.FilePaths));
        command.Parameters.AddWithValue("$sourceApp", (object?)item.SourceApp ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", item.Hash);
        command.Parameters.AddWithValue("$isPinned", item.IsPinned ? 1 : 0);
        command.Parameters.AddWithValue("$createdAt", item.CreatedAt);
        command.Parameters.AddWithValue("$updatedAt", item.UpdatedAt);
        command.Parameters.AddWithValue("$sizeBytes", item.SizeBytes);
        command.Parameters.AddWithValue("$imageWidth", item.ImageWidth);
        command.Parameters.AddWithValue("$imageHeight", item.ImageHeight);
        command.Parameters.AddWithValue("$truncation", (int)item.Truncation);
        command.Parameters.AddWithValue("$collectionId", (object?)item.CollectionId ?? DBNull.Value);
    }

    private string? NormalizeImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
        try
        {
            var imagesDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_databasePath)!, "images"));
            var fullPath = Path.GetFullPath(path);
            return string.Equals(Path.GetDirectoryName(fullPath), imagesDirectory, StringComparison.OrdinalIgnoreCase)
                ? fullPath : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private ClipItem ReadItem(SqliteDataReader reader)
    {
        var item = new ClipItem(reader.GetString(0))
        {
            Kind = (ClipKind)reader.GetInt32(1),
            Text = reader.IsDBNull(2) ? null : reader.GetString(2),
            Html = reader.IsDBNull(3) ? null : reader.GetString(3),
            ImagePath = reader.IsDBNull(4) ? null : NormalizeImagePath(reader.GetString(4)),
            SourceApp = reader.IsDBNull(6) ? null : reader.GetString(6),
            Hash = reader.GetString(7),
            IsPinned = reader.GetInt32(8) != 0,
            CreatedAt = reader.GetInt64(9),
            UpdatedAt = reader.GetInt64(10),
            SizeBytes = reader.GetInt64(11),
            ImageWidth = reader.GetInt32(12),
            ImageHeight = reader.GetInt32(13),
            Truncation = (ClipTruncation)reader.GetInt32(14),
            CollectionId = reader.IsDBNull(15) ? null : reader.GetString(15),
        };
        if (!reader.IsDBNull(5))
        {
            try
            {
                var json = reader.GetString(5);
                // The writer uses [] for an empty list. Keep the model's own empty list.
                if (json != "[]" && JsonSerializer.Deserialize<List<string>>(json) is { Count: > 0 } paths)
                {
                    // Stored JSON can still contain nulls or blanks (F-064). Compact this
                    // freshly decoded list in place, keeping the order of the valid paths.
                    paths.RemoveAll(string.IsNullOrWhiteSpace);
                    item.FilePaths = paths;
                }
            }
            catch (JsonException) { /* Leave the model's empty list for malformed stored JSON. */ }
        }
        return item;
    }

    private static ClipKind ToKind(ClipFilter filter) => filter switch
    {
        ClipFilter.Text => ClipKind.Text,
        ClipFilter.Image => ClipKind.Image,
        ClipFilter.Files => ClipKind.Files,
        _ => ClipKind.Text,
    };

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
