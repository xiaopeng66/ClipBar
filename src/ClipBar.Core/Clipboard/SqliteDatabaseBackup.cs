using Microsoft.Data.Sqlite;

namespace ClipBar.Core.Clipboard;

/// <summary>Consistent pre-upgrade snapshots, confined to the selected local database's sibling backups folder.</summary>
internal static class SqliteDatabaseBackup
{
    internal static void ValidateManagedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Path.IsPathFullyQualified(fullPath) || fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("The managed database and its backups must use local absolute paths.");

        // Walk from the volume down, rejecting junctions/symlinks before probing their children.
        // File.Exists alone follows them and could probe a network target outside the profile.
        var chain = new Stack<string>();
        for (var current = fullPath; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            chain.Push(current);
        foreach (var component in chain)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(component); }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A managed database or backup path must not traverse a reparse point.");
        }
    }

    // Caller holds an IMMEDIATE write reservation on the source. The separate read connection
    // sees committed WAL content while preventing another initializer/writer from changing the
    // source between backup and migration. Never copy only the main .db file of a WAL database.
    internal static async Task CreateAsync(string databasePath, int fromVersion, int toVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateManagedPath(databasePath);
        var parent = Path.GetDirectoryName(databasePath)!;
        var backups = Path.Combine(parent, "backups");
        ValidateManagedPath(backups);
        Directory.CreateDirectory(backups);
        ValidateManagedPath(backups);
        var name = $"{Path.GetFileNameWithoutExtension(databasePath)}-pre-v{fromVersion}-to-v{toVersion}-{DateTime.UtcNow:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.db";
        var destinationPath = Path.Combine(backups, name);
        var partialPath = destinationPath + ".partial";
        try
        {
            // Reserve only our own unique destination, never truncate an existing backup.
            using (new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString()))
            await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = partialPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
            }.ToString()))
            {
                await source.OpenAsync(cancellationToken).ConfigureAwait(false);
                await destination.OpenAsync(cancellationToken).ConfigureAwait(false);
                source.BackupDatabase(destination);
                cancellationToken.ThrowIfCancellationRequested();
                await using var check = destination.CreateCommand();
                check.CommandText = "PRAGMA integrity_check;";
                var integrity = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (!string.Equals(integrity as string, "ok", StringComparison.Ordinal))
                    throw new IOException("The pre-upgrade database backup failed integrity validation.");
                check.CommandText = "PRAGMA user_version;";
                if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != fromVersion)
                    throw new IOException("The pre-upgrade database backup has an unexpected schema version.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partialPath, destinationPath);
        }
        catch
        {
            // A failed/canceled backup is not evidence of a usable snapshot. Never continue the upgrade.
            try { File.Delete(partialPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
