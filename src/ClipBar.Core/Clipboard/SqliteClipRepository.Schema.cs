using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace ClipBar.Core.Clipboard;

public sealed partial class SqliteClipRepository
{
    public const int CurrentSchemaVersion = 6;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InitializationLocks = new(StringComparer.OrdinalIgnoreCase);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_initialized) return;
        var gate = InitializationLocks.GetOrAdd(_databasePath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            SqliteDatabaseBackup.ValidateManagedPath(_databasePath);
            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            if (File.Exists(_databasePath))
            {
                // Even closing an otherwise read-only use of a WRITABLE connection can checkpoint
                // a stranded WAL and delete its sidecars. Inspect through SQLite's ReadOnly mode
                // first (not the main-file header: the newer version may exist only in the WAL).
                await using var preflight = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString)
                {
                    Mode = SqliteOpenMode.ReadOnly, Pooling = false,
                }.ToString());
                await preflight.OpenAsync(cancellationToken).ConfigureAwait(false);
                var recordedVersion = await ReadVersionAsync(preflight, null, cancellationToken).ConfigureAwait(false);
                RejectUnsupportedVersion(recordedVersion);
                if (recordedVersion == CurrentSchemaVersion)
                    await ValidateRetentionSchemaAsync(preflight, null, cancellationToken).ConfigureAwait(false);
            }
            // A rejected/failed initialization must release its file handle, not retain it in a pool.
            await using var connection = await OpenConnectionAsync(cancellationToken, pooling: false).ConfigureAwait(false);
            var version = await ReadVersionAsync(connection, null, cancellationToken).ConfigureAwait(false);
            RejectUnsupportedVersion(version); // Before WAL, DDL, backup or image/path repair.

            // The SQLite write reservation serializes initializers across processes too. Re-read
            // the version under this reservation: a different instance may just have upgraded it.
            using (var transaction = connection.BeginTransaction(deferred: false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                version = await ReadVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                RejectUnsupportedVersion(version);
                await using var inspect = connection.CreateCommand();
                inspect.Transaction = transaction;
                inspect.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='clips';";
                var hasHistory = Convert.ToInt32(await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
                if (!hasHistory && version != 0)
                    throw new InvalidDataException("The versioned history database is missing its clips table.");

                if (hasHistory && version < CurrentSchemaVersion)
                    await SqliteDatabaseBackup.CreateAsync(_databasePath, version, CurrentSchemaVersion, cancellationToken).ConfigureAwait(false);

                if (!hasHistory)
                    await CreateSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                else if (version < CurrentSchemaVersion)
                    await MigrateAsync(connection, transaction, version, cancellationToken).ConfigureAwait(false);

                if (version == CurrentSchemaVersion)
                    await ValidateRetentionSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                else
                    await EnsureRetentionSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                await EnsureQueryIndexesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                await RepairImagePathsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                if (version < CurrentSchemaVersion)
                {
                    await using var stamp = connection.CreateCommand();
                    stamp.Transaction = transaction;
                    stamp.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
                    await stamp.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            // Changing journal mode must follow successful backup/migration. After the commit,
            // finish initialization without reporting cancellation for already committed changes.
            await using var pragmas = connection.CreateCommand();
            pragmas.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
            await pragmas.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            _initialized = true;
        }
        finally { gate.Release(); }
    }

    private static async Task<int> ReadVersionAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static void RejectUnsupportedVersion(int version)
    {
        if (version < 0 || version > CurrentSchemaVersion)
            throw new NotSupportedException($"History schema {version} is not supported (maximum {CurrentSchemaVersion}).");
    }

    private const string CreateCollectionsSql = """
        CREATE TABLE IF NOT EXISTS collections (
            id TEXT PRIMARY KEY NOT NULL,
            name TEXT NOT NULL,
            name_key TEXT NOT NULL UNIQUE,
            created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL
        );
        """;

    private const string CreateIndexesSql = """
        CREATE UNIQUE INDEX IF NOT EXISTS idx_clips_hash ON clips(hash);
        CREATE INDEX IF NOT EXISTS idx_clips_order ON clips(is_pinned DESC, updated_at DESC, id ASC);
        CREATE INDEX IF NOT EXISTS idx_clips_collection ON clips(collection_id, is_pinned DESC, updated_at DESC, id ASC);
        """;

    private static async Task EnsureQueryIndexesAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        // Index maintenance also runs for current histories, without a migration stamp
        // or backup. The initialization write reservation makes this safe across instances.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_clips_kind_order ON clips(kind, is_pinned DESC, updated_at DESC, id ASC);
            CREATE INDEX IF NOT EXISTS idx_clips_kind_collection ON clips(kind, collection_id, is_pinned DESC, updated_at DESC, id ASC);
            CREATE INDEX IF NOT EXISTS idx_clips_image_path ON clips(image_path) WHERE image_path IS NOT NULL;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateRetentionSchemaAsync(SqliteConnection connection,
        SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE (type='table' AND name IN ('clips','collections','retention_state','retention_operations'))
                OR (type='trigger' AND name IN ('trg_retention_clips_insert','trg_retention_clips_update',
                    'trg_retention_clips_delete','trg_retention_collections_insert',
                    'trg_retention_collections_update','trg_retention_collections_delete'));
            """;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 10)
            throw new InvalidDataException("The versioned history database is missing required retention tables or triggers.");
        await ReadRetentionPolicyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureRetentionSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS retention_state (
                singleton INTEGER PRIMARY KEY CHECK(singleton=1),
                store_identity TEXT NOT NULL,
                policy_version INTEGER NOT NULL CHECK(policy_version>=0),
                history_revision INTEGER NOT NULL CHECK(history_revision>=0),
                policy_active INTEGER NOT NULL CHECK(policy_active IN (0,1)),
                unlimited INTEGER NOT NULL CHECK(unlimited IN (0,1)),
                last_finite_limit INTEGER NOT NULL CHECK(last_finite_limit>=0)
            );
            CREATE TABLE IF NOT EXISTS retention_operations (
                operation_id TEXT PRIMARY KEY NOT NULL,
                draft_digest TEXT NOT NULL,
                unlimited INTEGER NOT NULL CHECK(unlimited IN (0,1)),
                last_finite_limit INTEGER NOT NULL CHECK(last_finite_limit>=0),
                basis_policy_version INTEGER NOT NULL CHECK(basis_policy_version>=0),
                basis_history_revision INTEGER NOT NULL CHECK(basis_history_revision>=0),
                total_count INTEGER NOT NULL CHECK(total_count>=0),
                protected_count INTEGER NOT NULL CHECK(protected_count>=0),
                eligible_count INTEGER NOT NULL CHECK(eligible_count>=0),
                delete_count INTEGER NOT NULL CHECK(delete_count>=0),
                candidate_digest TEXT NOT NULL,
                confirmation_token TEXT NOT NULL,
                expires_at_ms INTEGER NOT NULL,
                requirements INTEGER NOT NULL,
                status INTEGER NOT NULL CHECK(status IN (0,1,2)),
                deleted_count INTEGER,
                committed_at_ms INTEGER,
                result_store_identity TEXT,
                result_policy_version INTEGER,
                result_history_revision INTEGER,
                image_candidates_json TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_retention_operation_expiry
                ON retention_operations(expires_at_ms) WHERE status=0;
            CREATE TRIGGER IF NOT EXISTS trg_retention_clips_insert AFTER INSERT ON clips BEGIN
                UPDATE retention_state SET history_revision=history_revision+1 WHERE singleton=1;
            END;
            CREATE TRIGGER IF NOT EXISTS trg_retention_clips_update AFTER UPDATE ON clips BEGIN
                UPDATE retention_state SET history_revision=history_revision+1 WHERE singleton=1;
            END;
            CREATE TRIGGER IF NOT EXISTS trg_retention_clips_delete AFTER DELETE ON clips BEGIN
                UPDATE retention_state SET history_revision=history_revision+1 WHERE singleton=1;
            END;
            CREATE TRIGGER IF NOT EXISTS trg_retention_collections_insert AFTER INSERT ON collections BEGIN
                UPDATE retention_state SET history_revision=history_revision+1 WHERE singleton=1;
            END;
            CREATE TRIGGER IF NOT EXISTS trg_retention_collections_update AFTER UPDATE ON collections BEGIN
                UPDATE retention_state SET history_revision=history_revision+1 WHERE singleton=1;
            END;
            CREATE TRIGGER IF NOT EXISTS trg_retention_collections_delete AFTER DELETE ON collections BEGIN
                UPDATE retention_state SET history_revision=history_revision+1 WHERE singleton=1;
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var seed = connection.CreateCommand();
        seed.Transaction = transaction;
        seed.CommandText = """
            INSERT OR IGNORE INTO retention_state(
                singleton,store_identity,policy_version,history_revision,policy_active,unlimited,last_finite_limit)
            VALUES(1,$identity,0,0,0,0,500);
            """;
        seed.Parameters.AddWithValue("$identity", Guid.NewGuid().ToString("N"));
        await seed.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CreateCollectionsSql + """
            CREATE TABLE clips (
                id TEXT PRIMARY KEY NOT NULL,
                kind INTEGER NOT NULL,
                text TEXT,
                html TEXT,
                image_path TEXT,
                file_paths TEXT,
                source_app TEXT,
                hash TEXT NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL,
                size_bytes INTEGER NOT NULL DEFAULT 0,
                image_width INTEGER NOT NULL DEFAULT 0,
                image_height INTEGER NOT NULL DEFAULT 0,
                truncation INTEGER NOT NULL DEFAULT 0,
                collection_id TEXT REFERENCES collections(id) ON DELETE SET NULL
            );
            """ + CreateIndexesSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task MigrateAsync(SqliteConnection connection, SqliteTransaction transaction, int fromVersion, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // v0-v3 used the same clip layout. v1->v2 was only a versioning baseline;
        // v2->v3 repaired relocated image paths; v3->v4 appended truncation flags.
        if (fromVersion < 4)
        {
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('clips') WHERE name='truncation' COLLATE NOCASE;";
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
            {
                command.CommandText = "ALTER TABLE clips ADD COLUMN truncation INTEGER NOT NULL DEFAULT 0;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        command.CommandText = CreateCollectionsSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('clips') WHERE name='collection_id' COLLATE NOCASE;";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
        {
            // Guarded like truncation above: a database that already carries the column must not
            // fail the whole migration with "duplicate column name" (F-092).
            command.CommandText = "ALTER TABLE clips ADD COLUMN collection_id TEXT REFERENCES collections(id) ON DELETE SET NULL;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        command.CommandText = CreateIndexesSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RepairImagePathsAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var imagesDirectory = Path.Combine(Path.GetDirectoryName(_databasePath)!, "images");
        // Probing File.Exists follows junctions and can land outside the profile (or on a network
        // target). Refuse the whole repair step unless every component of the images path is a
        // plain local directory (F-062).
        try
        {
            SqliteDatabaseBackup.ValidateManagedPath(imagesDirectory);
        }
        catch (IOException)
        {
            return;
        }

        var repairs = new List<(string Id, string NewPath)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id,image_path FROM clips WHERE image_path IS NOT NULL AND image_path <> '';";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var path = reader.GetString(1);
                // Do not stat database-controlled paths (including UNC). Only the selected
                // profile's images folder may be probed for a relocated content-addressed file.
                if (NormalizeImagePath(path) is not null) continue;
                string fileName;
                try { fileName = Path.GetFileName(path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (string.IsNullOrWhiteSpace(fileName)) continue;
                var candidate = Path.Combine(imagesDirectory, fileName);
                if (File.Exists(candidate)) repairs.Add((id, candidate));
            }
        }
        foreach (var (id, newPath) in repairs)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE clips SET image_path=$path WHERE id=$id;";
            update.Parameters.AddWithValue("$path", newPath);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
