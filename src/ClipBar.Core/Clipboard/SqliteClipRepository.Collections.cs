using ClipBar.Core.Models;
using Microsoft.Data.Sqlite;

namespace ClipBar.Core.Clipboard;

public sealed partial class SqliteClipRepository
{
    public async Task<IReadOnlyList<ClipCollection>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id,c.name,c.name_key,c.created_at,c.updated_at,COUNT(i.id)
            FROM collections AS c LEFT JOIN clips AS i ON i.collection_id=c.id
            GROUP BY c.id ORDER BY c.created_at ASC,c.id ASC;
            """;
        var collections = new List<ClipCollection>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) collections.Add(ReadCollection(reader));
        return collections;
    }

    public async Task<ClipCollection> CreateCollectionAsync(string name, CancellationToken cancellationToken = default)
    {
        var validated = CollectionName.Validate(name);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO collections(id,name,name_key,created_at,updated_at)
            VALUES($id,$name,$key,$now,$now)
            RETURNING id,name,name_key,created_at,updated_at,0;
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$name", validated.Name);
        command.Parameters.AddWithValue("$key", validated.Key);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The collection was not created.");
            return ReadCollection(reader);
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
        {
            throw new InvalidOperationException("A collection with this name already exists.", ex);
        }
    }

    public async Task<ClipCollection?> RenameCollectionAsync(string id, string name, CancellationToken cancellationToken = default)
    {
        var validated = CollectionName.Validate(name);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE collections SET name=$name,name_key=$key,updated_at=$now WHERE id=$id
            RETURNING id,name,name_key,created_at,updated_at,(SELECT COUNT(*) FROM clips WHERE collection_id=$id);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", validated.Name);
        command.Parameters.AddWithValue("$key", validated.Key);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadCollection(reader) : null;
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
        {
            throw new InvalidOperationException("A collection with this name already exists.", ex);
        }
    }

    public async Task<bool> DeleteCollectionAsync(string id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // ON DELETE SET NULL is enforced by every connection. Content, pin, hash and times stay put.
        command.CommandText = "DELETE FROM collections WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    public async Task<bool> SetCollectionAsync(string clipId, string? collectionId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT $collectionId IS NULL OR EXISTS(SELECT 1 FROM collections WHERE id=$collectionId) AS target_exists,
                   collection_id IS $collectionId AS unchanged
            FROM clips WHERE id=$id;
            """;
        command.Parameters.AddWithValue("$id", clipId);
        command.Parameters.AddWithValue("$collectionId", (object?)collectionId ?? DBNull.Value);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return false;
            if (!reader.GetBoolean(0)) throw new KeyNotFoundException("The target collection no longer exists.");
            if (reader.GetBoolean(1)) return true;
        }
        command.CommandText = "UPDATE clips SET collection_id=$collectionId WHERE id=$id;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static ClipCollection ReadCollection(SqliteDataReader reader) => new()
    {
        Id=reader.GetString(0), Name=reader.GetString(1), NameKey=reader.GetString(2),
        CreatedAt=reader.GetInt64(3), UpdatedAt=reader.GetInt64(4), ItemCount=reader.GetInt32(5),
    };
}
