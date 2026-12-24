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
    public Task<int> RemoveMovedMessagesAsync(MailFolder source, IReadOnlyList<long> messageIds,
        CancellationToken cancellationToken = default) =>
        UpdateSelectedAsync(source, messageIds, null, cancellationToken);

    public Task<int> ChangeStateAsync(MailFolder folder, IReadOnlyList<long> messageIds,
        MessageStateChange change, CancellationToken cancellationToken = default) =>
        UpdateSelectedAsync(folder, messageIds, change, cancellationToken);

    private async Task<int> UpdateSelectedAsync(MailFolder folder, IReadOnlyList<long> messageIds,
        MessageStateChange? change, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var operation = change switch
        {
            null => "DELETE FROM Messages",
            MessageStateChange.MarkRead or MessageStateChange.MarkUnread => "UPDATE Messages SET IsRead = $value",
            MessageStateChange.Flag or MessageStateChange.Unflag => "UPDATE Messages SET IsFlagged = $value",
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        command.CommandText = $"""
            {operation}
            WHERE FolderId = $folder AND Id IN (SELECT value FROM json_each($ids))
              AND EXISTS (SELECT 1 FROM Folders WHERE Id = $folder AND AccountId = $account AND UidValidity = $validity);
            """;
        if (change.HasValue)
            command.Parameters.AddWithValue("$value", change is MessageStateChange.MarkRead or MessageStateChange.Flag);
        command.Parameters.AddWithValue("$folder", folder.Id);
        command.Parameters.AddWithValue("$account", folder.AccountId.ToString("D"));
        command.Parameters.AddWithValue("$validity", (long)folder.UidValidity);
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(messageIds));
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected != messageIds.Count)
            throw new InvalidOperationException("The selected messages changed during synchronization.");

        if (change is null or MessageStateChange.MarkRead or MessageStateChange.MarkUnread)
        {
            command.CommandText = """
                UPDATE Folders SET UnreadCount = (SELECT COUNT(*) FROM Messages WHERE FolderId = $folder AND IsRead = 0),
                                   TotalCount = (SELECT COUNT(*) FROM Messages WHERE FolderId = $folder)
                WHERE Id = $folder;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return affected;
    }

    public async Task<int?> SetMessageReadAsync(
        long messageId,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE Messages SET IsRead = $isRead WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", messageId);
        command.Parameters.AddWithValue("$isRead", isRead ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken);

        command.CommandText = """
            UPDATE Folders SET UnreadCount = (SELECT COUNT(*) FROM Messages WHERE FolderId = Folders.Id AND IsRead = 0)
            WHERE Id = (SELECT FolderId FROM Messages WHERE Id = $id)
            RETURNING UnreadCount;
            """;
        var unreadCount = await command.ExecuteScalarAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return unreadCount is long count ? (int)count : null;
    }

    public async Task SetMessageFlaggedAsync(
        long messageId,
        bool isFlagged,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Messages SET IsFlagged = $isFlagged WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", messageId);
        command.Parameters.AddWithValue("$isFlagged", isFlagged ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteMessageAsync(long messageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Messages WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", messageId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
