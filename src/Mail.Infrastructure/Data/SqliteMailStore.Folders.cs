using System.Globalization;
using System.Text.Json;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Mail;
using Microsoft.Data.Sqlite;

namespace Mail.Infrastructure.Data;

public sealed partial class SqliteMailStore
{
    public async Task<IReadOnlyList<MailFolder>> GetFoldersAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, AccountId, FullName, DisplayName, Role, UidValidity, UidNext,
                   UnreadCount, TotalCount, LastSyncedAt, HighestModSeq, LastFullSyncAt, ServerMessageCount
            FROM Folders
            WHERE AccountId = $accountId
            ORDER BY CASE Role
                        WHEN 1 THEN 0
                        WHEN 2 THEN 1
                        WHEN 3 THEN 2
                        WHEN 4 THEN 3
                        WHEN 5 THEN 4
                        WHEN 6 THEN 5
                        ELSE 10
                     END,
                     DisplayName COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString("D"));

        var result = new List<MailFolder>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadFolder(reader, 0));
        }

        return result;
    }

    public async Task<MailFolder?> GetFolderAsync(long folderId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, AccountId, FullName, DisplayName, Role, UidValidity, UidNext,
                   UnreadCount, TotalCount, LastSyncedAt, HighestModSeq, LastFullSyncAt, ServerMessageCount
            FROM Folders
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", folderId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadFolder(reader, 0) : null;
    }

    public async Task<MailFolder?> GetFolderByFullNameAsync(
        Guid accountId,
        string fullName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, AccountId, FullName, DisplayName, Role, UidValidity, UidNext,
                   UnreadCount, TotalCount, LastSyncedAt, HighestModSeq, LastFullSyncAt, ServerMessageCount
            FROM Folders
            WHERE AccountId = $accountId AND FullName = $fullName;
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString("D"));
        command.Parameters.AddWithValue("$fullName", fullName);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadFolder(reader, 0) : null;
    }

    public async Task<MailFolder?> GetFolderByRoleAsync(
        Guid accountId,
        FolderRole role,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, AccountId, FullName, DisplayName, Role, UidValidity, UidNext,
                   UnreadCount, TotalCount, LastSyncedAt, HighestModSeq, LastFullSyncAt, ServerMessageCount
            FROM Folders
            WHERE AccountId = $accountId AND Role = $role
            ORDER BY Id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString("D"));
        command.Parameters.AddWithValue("$role", (int)role);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadFolder(reader, 0) : null;
    }

    public async Task<long> SaveFolderAsync(MailFolder folder, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        if (folder.Id == 0)
        {
            command.CommandText = """
                INSERT INTO Folders (
                    AccountId, FullName, DisplayName, Role, UidValidity, UidNext,
                    UnreadCount, TotalCount, LastSyncedAt, HighestModSeq, LastFullSyncAt, ServerMessageCount)
                VALUES (
                    $accountId, $fullName, $displayName, $role, $uidValidity, $uidNext,
                    $unread, $total, $lastSynced, $highestModSeq, $lastFullSync, $serverMessageCount)
                ON CONFLICT(AccountId, FullName) DO UPDATE SET
                    DisplayName = excluded.DisplayName,
                    Role = excluded.Role
                RETURNING Id;
                """;
        }
        else
        {
            command.CommandText = """
                UPDATE Folders SET
                    FullName = $fullName,
                    DisplayName = $displayName,
                    Role = $role,
                    UidValidity = $uidValidity,
                    UidNext = $uidNext,
                    UnreadCount = $unread,
                    TotalCount = $total,
                    LastSyncedAt = $lastSynced,
                    HighestModSeq = $highestModSeq,
                    LastFullSyncAt = $lastFullSync,
                    ServerMessageCount = $serverMessageCount
                WHERE Id = $id
                RETURNING Id;
                """;
            command.Parameters.AddWithValue("$id", folder.Id);
        }

        command.Parameters.AddWithValue("$accountId", folder.AccountId.ToString("D"));
        command.Parameters.AddWithValue("$fullName", folder.FullName);
        command.Parameters.AddWithValue("$displayName", folder.DisplayName);
        command.Parameters.AddWithValue("$role", (int)folder.Role);
        command.Parameters.AddWithValue("$uidValidity", (long)folder.UidValidity);
        command.Parameters.AddWithValue("$uidNext", (long)folder.UidNext);
        command.Parameters.AddWithValue("$unread", folder.UnreadCount);
        command.Parameters.AddWithValue("$total", folder.TotalCount);
        command.Parameters.AddWithValue("$lastSynced", ToDb(folder.LastSyncedAt));
        command.Parameters.AddWithValue("$highestModSeq", folder.HighestModSeq.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$lastFullSync", ToDb(folder.LastFullSyncAt));
        command.Parameters.AddWithValue("$serverMessageCount", (object?)folder.ServerMessageCount ?? DBNull.Value);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        folder.Id = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        return folder.Id;
    }

    public async Task RenameFolderTreeAsync(Guid accountId, string oldPath, string newPath, string displayName,
        char separator, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Folders
            SET FullName = $newPath || substr(FullName, length($oldPath) + 1),
                DisplayName = CASE WHEN FullName = $oldPath THEN $displayName ELSE DisplayName END
            WHERE AccountId = $accountId
              AND (FullName = $oldPath OR ($hasSeparator = 1 AND instr(FullName, $oldPrefix) = 1));
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString("D"));
        command.Parameters.AddWithValue("$oldPath", oldPath);
        command.Parameters.AddWithValue("$newPath", newPath);
        command.Parameters.AddWithValue("$displayName", displayName);
        command.Parameters.AddWithValue("$hasSeparator", separator == '\0' ? 0 : 1);
        command.Parameters.AddWithValue("$oldPrefix", oldPath + separator);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task PrepareFolderSyncAsync(long folderId, uint uidValidity, bool reset,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM Messages WHERE FolderId = $id AND $reset;
            UPDATE Folders SET UidValidity = $uidValidity, UidNext = 0, LastSyncedAt = NULL, HighestModSeq = '0', LastFullSyncAt = NULL, ServerMessageCount = NULL,
                TotalCount = CASE WHEN $reset THEN 0 ELSE TotalCount END,
                UnreadCount = CASE WHEN $reset THEN 0 ELSE UnreadCount END
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", folderId);
        command.Parameters.AddWithValue("$reset", reset);
        command.Parameters.AddWithValue("$uidValidity", (long)uidValidity);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpdateFolderSyncStateAsync(
        long folderId,
        uint uidValidity,
        uint uidNext,
        ulong highestModSeq,
        DateTimeOffset syncedAt,
        bool fullSync,
        int serverMessageCount,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Folders
            SET UidValidity = $uidValidity, UidNext = $uidNext, HighestModSeq = $highestModSeq,
                LastSyncedAt = $syncedAt, ServerMessageCount = $serverMessageCount,
                LastFullSyncAt = CASE WHEN $fullSync THEN $syncedAt ELSE LastFullSyncAt END
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", folderId);
        command.Parameters.AddWithValue("$uidValidity", (long)uidValidity);
        command.Parameters.AddWithValue("$uidNext", (long)uidNext);
        command.Parameters.AddWithValue("$syncedAt", ToDb(syncedAt));
        command.Parameters.AddWithValue("$highestModSeq", highestModSeq.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$fullSync", fullSync);
        command.Parameters.AddWithValue("$serverMessageCount", serverMessageCount);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RefreshFolderCountsAsync(long folderId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Folders SET
                TotalCount = (SELECT COUNT(*) FROM Messages WHERE FolderId = $id),
                UnreadCount = (SELECT COUNT(*) FROM Messages WHERE FolderId = $id AND IsRead = 0)
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", folderId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkFolderMessagesReadAsync(long folderId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE Messages SET IsRead = 1 WHERE FolderId = $id AND IsRead = 0;";
            update.Parameters.AddWithValue("$id", folderId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var counts = connection.CreateCommand())
        {
            counts.Transaction = transaction;
            counts.CommandText = "UPDATE Folders SET UnreadCount = 0 WHERE Id = $id;";
            counts.Parameters.AddWithValue("$id", folderId);
            await counts.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteMessagesForFolderAsync(long folderId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Messages WHERE FolderId = $id;";
        command.Parameters.AddWithValue("$id", folderId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteCachedMessagesAsync(long folderId, IReadOnlyList<uint> uids,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Messages WHERE FolderId = $folderId AND Uid = $uid;";
        command.Parameters.AddWithValue("$folderId", folderId);
        var uid = command.Parameters.Add("$uid", SqliteType.Integer);
        foreach (var value in uids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uid.Value = (long)value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteCachedFoldersAsync(Guid accountId, IReadOnlyList<long> folderIds,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Folders WHERE AccountId = $account AND Id = $folder;";
        command.Parameters.AddWithValue("$account", accountId.ToString("D"));
        var folder = command.Parameters.Add("$folder", SqliteType.Integer);
        foreach (var id in folderIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            folder.Value = id;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
