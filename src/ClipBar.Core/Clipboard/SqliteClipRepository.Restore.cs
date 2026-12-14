using ClipBar.Core.Models;
using Microsoft.Data.Sqlite;

namespace ClipBar.Core.Clipboard;

public sealed partial class SqliteClipRepository
{
    public async Task<ClipItem?> DeleteSnapshotAsync(string id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"DELETE FROM clips WHERE id=$id RETURNING {ClipColumns};";
        command.Parameters.AddWithValue("$id", id);
        ClipItem? snapshot = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) snapshot = ReadItem(reader);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    public async Task<ClipRestoreResult> RestoreAsync(ClipItem snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var copy = ClipSnapshot.Copy(snapshot); // Never mutate caller-owned undo state or its file list.
        copy.ImagePath = NormalizeImagePath(copy.ImagePath);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {ClipColumns} FROM clips WHERE id=$id;";
        command.Parameters.AddWithValue("$id", copy.Id);
        ClipItem? resident = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) resident = ReadItem(reader);
        }
        if (resident is not null)
        {
            // Same row identity: text/files compare structured content (a legacy row may have been
            // upgraded in place), images compare their byte hash rather than a relocated path.
            var status = ClipSnapshot.IsIdConflict(resident, copy)
                ? ClipRestoreStatus.IdConflict : ClipRestoreStatus.AlreadyExists;
            return new(status, resident); // No touch, metadata replay, rehash or trim on either conflict.
        }

        // Another row may own this hash. Image identity is the byte hash itself, so a hit is the
        // same clip. Text/files may carry a legacy-ambiguous hash: there a bare key hit is not
        // proof of equal content in an imported/damaged database (F-063).
        command.CommandText = $"SELECT {ClipColumns} FROM clips WHERE hash=$hash LIMIT 1;";
        command.Parameters.AddWithValue("$hash", copy.Hash);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) resident = ReadItem(reader);
        }
        if (resident is not null)
        {
            if (copy.Kind is not (ClipKind.Text or ClipKind.Files))
            {
                return new(ClipRestoreStatus.AlreadyExists, resident);
            }

            if (ClipHash.HasSameContent(resident, copy))
            {
                return new(ClipRestoreStatus.AlreadyExists, resident);
            }

            // Different structured content under the same legacy key: restore under the canonical
            // hash instead. Equal canonical hashes with different content would be a real digest
            // collision, and refusing is safer than discarding the undo payload.
            var canonicalHash = ClipHash.Compute(copy);
            if (string.Equals(canonicalHash, resident.Hash, StringComparison.Ordinal))
            {
                return new(ClipRestoreStatus.IdConflict, resident);
            }

            copy.Hash = canonicalHash;
        }
        if (copy.Kind is ClipKind.Text or ClipKind.Files)
        {
            // A deleted legacy-hash row may have been recaptured under the canonical identity
            // with a new ID. Prefer that resident without replaying the undo metadata, but a
            // matching key alone is not proof of equal content in an imported/damaged database.
            var canonicalHash = ClipHash.Compute(copy);
            if (!string.Equals(canonicalHash, copy.Hash, StringComparison.Ordinal))
            {
                command.CommandText = $"SELECT {ClipColumns} FROM clips WHERE hash=$canonicalHash LIMIT 1;";
                command.Parameters.AddWithValue("$canonicalHash", canonicalHash);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var canonicalResident = ReadItem(reader);
                    if (ClipHash.HasSameContent(canonicalResident, copy))
                        return new(ClipRestoreStatus.AlreadyExists, canonicalResident);
                }
            }
        }
        if (copy.CollectionId is not null)
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM collections WHERE id=$collectionId);";
            command.Parameters.AddWithValue("$collectionId", copy.CollectionId);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
                copy.CollectionId = null;
        }
        command.Parameters.Clear();
        BindItem(command, copy);
        command.CommandText = $"""
            INSERT INTO clips ({ClipColumns})
            VALUES ($id,$kind,$text,$html,$imagePath,$filePaths,$sourceApp,$hash,
                    $isPinned,$createdAt,$updatedAt,$sizeBytes,$imageWidth,$imageHeight,$truncation,$collectionId)
            RETURNING {ClipColumns};
            """;
        ClipItem actual;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The snapshot was not restored.");
            actual = ReadItem(reader);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(ClipRestoreStatus.Restored, actual);
    }
}
