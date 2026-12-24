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
    public async Task<long> UpsertMessageAsync(
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        PrepareMessageUpsert(command);
        SetMessageParameters(command, message);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        message.Id = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        return message.Id;
    }

    public async Task UpsertMessagesAsync(IReadOnlyList<MessageSummary> messages, CancellationToken cancellationToken = default)
    {
        if (messages.Count == 0)
            return;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        PrepareMessageUpsert(command);
        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SetMessageParameters(command, message);
            await command.ExecuteScalarAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void PrepareMessageUpsert(SqliteCommand command)
    {
        command.CommandText = """
            INSERT INTO Messages (
                AccountId, FolderId, Uid, MessageId, Subject, FromName, FromAddress, ToAddresses, CcAddresses,
                Date, Preview, IsRead, IsFlagged, HasAttachments, Size, ThreadReferences)
            VALUES (
                $accountId, $folderId, $uid, $messageId, $subject, $fromName, $fromAddress, $to, $cc,
                $date, $preview, $isRead, $isFlagged, $hasAttachments, $size, $threadReferences)
            ON CONFLICT(FolderId, Uid) DO UPDATE SET
                MessageId = excluded.MessageId,
                Subject = excluded.Subject,
                FromName = excluded.FromName,
                FromAddress = excluded.FromAddress,
                ToAddresses = excluded.ToAddresses,
                CcAddresses = excluded.CcAddresses,
                Date = excluded.Date,
                Preview = excluded.Preview,
                IsRead = excluded.IsRead,
                IsFlagged = excluded.IsFlagged,
                HasAttachments = excluded.HasAttachments,
                Size = excluded.Size,
                ThreadReferences = COALESCE(excluded.ThreadReferences, Messages.ThreadReferences)
            RETURNING Id;
            """;
        command.Parameters.AddWithValue("$accountId", DBNull.Value);
        command.Parameters.AddWithValue("$folderId", DBNull.Value);
        command.Parameters.AddWithValue("$uid", DBNull.Value);
        command.Parameters.AddWithValue("$messageId", DBNull.Value);
        command.Parameters.AddWithValue("$subject", DBNull.Value);
        command.Parameters.AddWithValue("$fromName", DBNull.Value);
        command.Parameters.AddWithValue("$fromAddress", DBNull.Value);
        command.Parameters.AddWithValue("$to", DBNull.Value);
        command.Parameters.AddWithValue("$cc", DBNull.Value);
        command.Parameters.AddWithValue("$date", DBNull.Value);
        command.Parameters.AddWithValue("$preview", DBNull.Value);
        command.Parameters.AddWithValue("$isRead", DBNull.Value);
        command.Parameters.AddWithValue("$isFlagged", DBNull.Value);
        command.Parameters.AddWithValue("$hasAttachments", DBNull.Value);
        command.Parameters.AddWithValue("$size", DBNull.Value);
        command.Parameters.AddWithValue("$threadReferences", DBNull.Value);
    }

    private static void SetMessageParameters(SqliteCommand command, MessageSummary message)
    {
        command.Parameters["$accountId"].Value = message.AccountId.ToString("D");
        command.Parameters["$folderId"].Value = message.FolderId;
        command.Parameters["$uid"].Value = (long)message.Uid;
        command.Parameters["$messageId"].Value = (object?)message.MessageId ?? DBNull.Value;
        command.Parameters["$subject"].Value = message.Subject;
        command.Parameters["$fromName"].Value = message.FromName;
        command.Parameters["$fromAddress"].Value = message.FromAddress;
        command.Parameters["$to"].Value = message.ToAddresses;
        command.Parameters["$cc"].Value = message.CcAddresses;
        command.Parameters["$date"].Value = ToDb(message.Date.ToUniversalTime());
        command.Parameters["$preview"].Value = message.Preview;
        command.Parameters["$isRead"].Value = message.IsRead ? 1 : 0;
        command.Parameters["$isFlagged"].Value = message.IsFlagged ? 1 : 0;
        command.Parameters["$hasAttachments"].Value = message.HasAttachments ? 1 : 0;
        command.Parameters["$size"].Value = message.Size;
        command.Parameters["$threadReferences"].Value = (object?)message.ThreadReferences ?? DBNull.Value;
    }

    public async Task<IReadOnlyList<uint>> GetCachedMessageUidsAsync(
        long folderId, CancellationToken cancellationToken = default, bool missingThreadReferences = false)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = missingThreadReferences
            ? "SELECT Uid FROM Messages WHERE FolderId = $folderId AND ThreadReferences IS NULL;"
            : "SELECT Uid FROM Messages WHERE FolderId = $folderId;";
        command.Parameters.AddWithValue("$folderId", folderId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var uids = new List<uint>();
        while (await reader.ReadAsync(cancellationToken))
        {
            uids.Add((uint)reader.GetInt64(0));
        }

        return uids;
    }

    public async Task UpdateCachedMessagesAsync(
        long folderId, uint uidValidity,
        IReadOnlyList<(uint Uid, bool? IsRead, bool? IsFlagged, string? ThreadReferences)> updates,
        CancellationToken cancellationToken = default)
    {
        if (updates.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Messages
            SET IsRead = COALESCE($isRead, IsRead),
                IsFlagged = COALESCE($isFlagged, IsFlagged),
                ThreadReferences = COALESCE(ThreadReferences, $threadReferences)
            WHERE FolderId = $folderId AND Uid = $uid
              AND EXISTS (SELECT 1 FROM Folders WHERE Id = $folderId AND UidValidity = $uidValidity)
              AND (IsRead <> $isRead OR IsFlagged <> $isFlagged
                   OR (ThreadReferences IS NULL AND $threadReferences IS NOT NULL));
            """;
        command.Parameters.AddWithValue("$folderId", folderId);
        var uid = command.Parameters.Add("$uid", SqliteType.Integer);
        var isRead = command.Parameters.Add("$isRead", SqliteType.Integer);
        var isFlagged = command.Parameters.Add("$isFlagged", SqliteType.Integer);
        var threadReferences = command.Parameters.Add("$threadReferences", SqliteType.Text);
        command.Parameters.AddWithValue("$uidValidity", (long)uidValidity);
        foreach (var update in updates)
        {
            uid.Value = (long)update.Uid;
            isRead.Value = (object?)update.IsRead ?? DBNull.Value;
            isFlagged.Value = (object?)update.IsFlagged ?? DBNull.Value;
            threadReferences.Value = (object?)update.ThreadReferences ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        command.CommandText = """
            UPDATE Folders SET UnreadCount = (SELECT COUNT(*) FROM Messages WHERE FolderId = $folderId AND IsRead = 0)
            WHERE Id = $folderId;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MessageSummary>> GetMessagesAsync(
        long folderId,
        string? search,
        CancellationToken cancellationToken = default,
        MessageFilter filter = MessageFilter.All)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, AccountId, FolderId, Uid, MessageId, Subject, FromName, FromAddress, ToAddresses,
                   Date, Preview, IsRead, IsFlagged, HasAttachments, Size, ThreadReferences, CcAddresses
            FROM Messages m
            WHERE m.FolderId = $folderId
              AND ($unread = 0 OR IsRead = 0)
              AND ($flagged = 0 OR IsFlagged = 1)
              AND ($attachments = 0 OR HasAttachments = 1)
              AND ($sender IS NULL OR m.FromAddress = $sender COLLATE mail_address)
              AND ($recipient IS NULL OR contains_address(m.ToAddresses, $recipient))
              AND ($subjectQuery IS NULL OR contains_text(m.Subject, $subjectQuery))
              AND ($isRead IS NULL OR m.IsRead = $isRead)
              AND ($isFlagged IS NULL OR m.IsFlagged = $isFlagged)
              AND ($after IS NULL OR m.Date >= $after)
              AND ($before IS NULL OR m.Date < $before)
              AND ($largerThan IS NULL OR m.Size > $largerThan)
              AND ($smallerThan IS NULL OR m.Size < $smallerThan)
              /* search candidates */
              AND ($search IS NULL OR contains_header(Subject, FromName, FromAddress,
                       ToAddresses || char(10) || CcAddresses, Preview, $search)
                   OR EXISTS (
                       SELECT 1 FROM Bodies b
                       WHERE b.MessageId = m.Id AND (contains_body_text(b.Text, b.Html, $search)
                           OR contains_attachment_name(b.AttachmentsJson, $search))
                   ))
            ORDER BY Date DESC, Id DESC;
            """;
        command.Parameters.AddWithValue("$folderId", folderId);
        AddMessageQueryParameters(connection, command, search, filter);

        var result = new List<MessageSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(ReadMessage(reader, 0));
        }

        return result;
    }

    public async Task<IReadOnlyList<UnifiedMessage>> GetUnifiedInboxAsync(
        string? search,
        CancellationToken cancellationToken = default,
        MessageFilter filter = MessageFilter.All,
        bool includeSent = false,
        IReadOnlyList<long>? conversationSeeds = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        if (conversationSeeds is { Count: 0 }) return [];
        using var transaction = connection.BeginTransaction(deferred: true);
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, DisplayName, EmailAddress, UserName, ImapHost, ImapPort, SmtpHost, SmtpPort,
                   ImapUseSsl, SmtpUseSsl, Color, IsEnabled, CreatedAt, Signature, SignatureRtf, MicrosoftClientId,
                   CheckMailOnStartup, CheckMailPeriodically, CheckMailIntervalMinutes, UseImapIdle
            FROM Accounts WHERE IsEnabled = 1;

            SELECT Id, AccountId, FullName, DisplayName, Role, UidValidity, UidNext,
                   UnreadCount, TotalCount, LastSyncedAt, HighestModSeq, LastFullSyncAt, ServerMessageCount
            FROM Folders WHERE Role = $inbox OR ($includeSent = 1 AND Role = $sent);

            SELECT m.Id, m.AccountId, m.FolderId, m.Uid, m.MessageId, m.Subject, m.FromName,
                   m.FromAddress, m.ToAddresses, m.Date, m.Preview, m.IsRead, m.IsFlagged,
                   m.HasAttachments, m.Size, m.ThreadReferences, m.CcAddresses
            FROM Messages m
            JOIN Folders f ON f.Id = m.FolderId
            JOIN Accounts a ON a.Id = m.AccountId
            WHERE (f.Role = $inbox OR ($includeSent = 1 AND f.Role = $sent))
              AND a.IsEnabled = 1
              /* conversation scope */
              AND ($unread = 0 OR m.IsRead = 0)
              AND ($flagged = 0 OR m.IsFlagged = 1)
              AND ($attachments = 0 OR m.HasAttachments = 1)
              AND ($sender IS NULL OR m.FromAddress = $sender COLLATE mail_address)
              AND ($recipient IS NULL OR contains_address(m.ToAddresses, $recipient))
              AND ($subjectQuery IS NULL OR contains_text(m.Subject, $subjectQuery))
              AND ($isRead IS NULL OR m.IsRead = $isRead)
              AND ($isFlagged IS NULL OR m.IsFlagged = $isFlagged)
              AND ($after IS NULL OR m.Date >= $after)
              AND ($before IS NULL OR m.Date < $before)
              AND ($largerThan IS NULL OR m.Size > $largerThan)
              AND ($smallerThan IS NULL OR m.Size < $smallerThan)
              /* search candidates */
              AND ($search IS NULL OR contains_header(m.Subject, m.FromName, m.FromAddress,
                       m.ToAddresses || char(10) || m.CcAddresses, m.Preview, $search)
                   OR EXISTS (
                       SELECT 1 FROM Bodies b
                       WHERE b.MessageId = m.Id AND (contains_body_text(b.Text, b.Html, $search)
                           OR contains_attachment_name(b.AttachmentsJson, $search))
                   ))
            ORDER BY m.Date DESC, m.Id DESC;
            """;
        AddMessageQueryParameters(connection, command, search, filter);

        command.Parameters.AddWithValue("$inbox", (int)FolderRole.Inbox);
        command.Parameters.AddWithValue("$sent", (int)FolderRole.Sent);
        command.Parameters.AddWithValue("$includeSent", includeSent ? 1 : 0);

        if (conversationSeeds is not null)
            await RestrictToConversationsAsync(connection, command, conversationSeeds, cancellationToken);

        // Share account and folder metadata within a single consistent SQLite snapshot.
        var accounts = new Dictionary<Guid, MailAccount>();
        var folders = new Dictionary<long, MailFolder>();
        var result = new List<UnifiedMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var account = ReadAccount(reader, 0);
            accounts.Add(account.Id, account);
        }
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var folder = ReadFolder(reader, 0);
            folders.Add(folder.Id, folder);
        }
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = ReadMessage(reader, 0);
            result.Add(new UnifiedMessage
            {
                Message = message, Account = accounts[message.AccountId], Folder = folders[message.FolderId]
            });
        }

        return result;
    }

    public async Task<MessageSummary?> GetMessageAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, AccountId, FolderId, Uid, MessageId, Subject, FromName, FromAddress, ToAddresses,
                   Date, Preview, IsRead, IsFlagged, HasAttachments, Size, ThreadReferences, CcAddresses
            FROM Messages
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", messageId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadMessage(reader, 0) : null;
    }
}
