using System.Globalization;
using System.Text.Json;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Mail;
using Microsoft.Data.Sqlite;

namespace Mail.Infrastructure.Data;

public sealed partial class SqliteMailStore : IMailStore
{
    private readonly string _connectionString;

    public SqliteMailStore(string? databasePath = null)
    {
        var path = databasePath ?? AppPaths.DatabasePath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        AppPaths.EnsureCreated();

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA temp_store = MEMORY;

            CREATE TABLE IF NOT EXISTS Accounts (
                Id TEXT NOT NULL CONSTRAINT PK_Accounts PRIMARY KEY,
                DisplayName TEXT NOT NULL DEFAULT '',
                EmailAddress TEXT NOT NULL DEFAULT '',
                UserName TEXT NOT NULL DEFAULT '',
                ImapHost TEXT NOT NULL DEFAULT '',
                ImapPort INTEGER NOT NULL DEFAULT 993,
                SmtpHost TEXT NOT NULL DEFAULT '',
                SmtpPort INTEGER NOT NULL DEFAULT 465,
                ImapUseSsl INTEGER NOT NULL DEFAULT 1,
                SmtpUseSsl INTEGER NOT NULL DEFAULT 1,
                Color TEXT NOT NULL DEFAULT '#0078D4',
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL,
                Signature TEXT NOT NULL DEFAULT '',
                SignatureRtf TEXT NULL,
                MicrosoftClientId TEXT NULL,
                CheckMailOnStartup INTEGER NOT NULL DEFAULT 1,
                CheckMailPeriodically INTEGER NOT NULL DEFAULT 1,
                CheckMailIntervalMinutes INTEGER NOT NULL DEFAULT 10,
                UseImapIdle INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS Drafts (
                Id TEXT NOT NULL PRIMARY KEY,
                AccountId TEXT NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                Content TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Outbox (
                Id TEXT NOT NULL PRIMARY KEY,
                AccountId TEXT NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                Content TEXT NOT NULL,
                QueuedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Folders (
                Id INTEGER NOT NULL CONSTRAINT PK_Folders PRIMARY KEY AUTOINCREMENT,
                AccountId TEXT NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                FullName TEXT NOT NULL,
                DisplayName TEXT NOT NULL DEFAULT '',
                Role INTEGER NOT NULL DEFAULT 0,
                UidValidity INTEGER NOT NULL DEFAULT 0,
                UidNext INTEGER NOT NULL DEFAULT 0,
                UnreadCount INTEGER NOT NULL DEFAULT 0,
                TotalCount INTEGER NOT NULL DEFAULT 0,
                LastSyncedAt TEXT NULL,
                HighestModSeq TEXT NOT NULL DEFAULT '0',
                LastFullSyncAt TEXT NULL,
                ServerMessageCount INTEGER NULL,
                CONSTRAINT UQ_Folders_Account_Name UNIQUE (AccountId, FullName)
            );

            CREATE TABLE IF NOT EXISTS Messages (
                Id INTEGER NOT NULL CONSTRAINT PK_Messages PRIMARY KEY AUTOINCREMENT,
                AccountId TEXT NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                FolderId INTEGER NOT NULL REFERENCES Folders(Id) ON DELETE CASCADE,
                Uid INTEGER NOT NULL,
                MessageId TEXT NULL,
                Subject TEXT NOT NULL DEFAULT '',
                FromName TEXT NOT NULL DEFAULT '',
                FromAddress TEXT NOT NULL DEFAULT '',
                ToAddresses TEXT NOT NULL DEFAULT '',
                CcAddresses TEXT NOT NULL DEFAULT '',
                Date TEXT NOT NULL,
                Preview TEXT NOT NULL DEFAULT '',
                IsRead INTEGER NOT NULL DEFAULT 0,
                IsFlagged INTEGER NOT NULL DEFAULT 0,
                HasAttachments INTEGER NOT NULL DEFAULT 0,
                Size INTEGER NOT NULL DEFAULT 0,
                ThreadReferences TEXT NULL,
                CONSTRAINT UQ_Messages_Folder_Uid UNIQUE (FolderId, Uid)
            );

            CREATE TABLE IF NOT EXISTS Bodies (
                MessageId INTEGER NOT NULL CONSTRAINT PK_Bodies PRIMARY KEY
                    REFERENCES Messages(Id) ON DELETE CASCADE,
                Html TEXT NULL,
                Text TEXT NULL,
                AttachmentsJson TEXT NULL,
                AttachmentsLoaded INTEGER NOT NULL DEFAULT 0,
                ReplyInfoJson TEXT NULL,
                InlineImagesLoaded INTEGER NOT NULL DEFAULT 0,
                ContentVersion INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS RecipientHistory (
                Address TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                Name TEXT NOT NULL DEFAULT '',
                SentCount INTEGER NOT NULL DEFAULT 1,
                LastSentAt TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_Messages_Folder_Date ON Messages(FolderId, Date DESC);
            CREATE INDEX IF NOT EXISTS IX_Messages_Account_Date ON Messages(AccountId, Date DESC);
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);

        // Additive migrations for databases created by earlier versions.
        await EnsureColumnAsync(connection, "Folders", "HighestModSeq", "TEXT NOT NULL DEFAULT '0'", cancellationToken);
        await EnsureColumnAsync(connection, "Folders", "LastFullSyncAt", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "Folders", "ServerMessageCount", "INTEGER NULL", cancellationToken);
        await EnsureColumnAsync(connection, "Messages", "ThreadReferences", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "Messages", "CcAddresses", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        command.CommandText = """
            CREATE INDEX IF NOT EXISTS IX_Messages_MissingThreadReferences
            ON Messages (FolderId, Uid) WHERE ThreadReferences IS NULL;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureColumnAsync(connection, "Accounts", "Signature", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, "Accounts", "SignatureRtf", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "Accounts", "MicrosoftClientId", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "Accounts", "CheckMailOnStartup", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
        await EnsureColumnAsync(connection, "Accounts", "CheckMailPeriodically", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
        await EnsureColumnAsync(connection, "Accounts", "CheckMailIntervalMinutes", "INTEGER NOT NULL DEFAULT 10", cancellationToken);
        await EnsureColumnAsync(connection, "Accounts", "UseImapIdle", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
        await EnsureColumnAsync(connection, "Bodies", "AttachmentsJson", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "Bodies", "AttachmentsLoaded", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "Bodies", "ReplyInfoJson", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "Bodies", "InlineImagesLoaded", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "Bodies", "ContentVersion", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await MigrateMessageDatesAsync(connection, cancellationToken);
        await InitializeSearchAsync(connection, cancellationToken);
    }

    private static async Task MigrateMessageDatesAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) >= 1)
        {
            return;
        }

        await using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) >= 1)
        {
            return;
        }

        // Store message dates in UTC so the existing text indexes sort by time.
        connection.CreateFunction<string, string>("message_date_utc",
            value => ToDb(FromDb(value).ToUniversalTime()), isDeterministic: true);
        command.CommandText = """
            UPDATE Messages
            SET Date = message_date_utc(Date)
            WHERE substr(Date, -6) <> '+00:00';
            PRAGMA user_version = 1;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task CleanupAttachmentsAsync()
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json_extract(a.value, '$.LocalPath')
            FROM Bodies b, json_each(b.AttachmentsJson) a WHERE b.AttachmentsJson IS NOT NULL
            UNION ALL
            SELECT p.value FROM Drafts d, json_each(d.Content, '$.AttachmentPaths') p
            UNION ALL
            SELECT p.value FROM Outbox o, json_each(o.Content, '$.AttachmentPaths') p
            """;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                if (!reader.IsDBNull(0))
                    keep.Add(Path.GetFullPath(reader.GetString(0)));
        }

        foreach (var root in new[] { AppPaths.AttachmentsDirectory, Path.Combine(AppPaths.DataDirectory, "DraftAttachments") })
        {
            var cache = new DirectoryInfo(root);
            if (!cache.Exists || cache.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            foreach (var directory in cache.EnumerateDirectories())
            {
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    !(Guid.TryParseExact(directory.Name, "N", out _) || long.TryParse(directory.Name, out _)))
                    continue;
                try
                {
                    foreach (var file in directory.EnumerateFiles())
                    {
                        if (file.LastWriteTimeUtc < cutoff && !keep.Contains(file.FullName) &&
                            !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            file.Delete();
                    }
                    if (directory.LastWriteTimeUtc < cutoff && !directory.EnumerateFileSystemInfos().Any())
                        directory.Delete();
                }
                catch (IOException) { /* In use or already removed. Retry on next startup. */ }
                catch (UnauthorizedAccessException) { /* Skip inaccessible entries. */ }
            }
        }
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            await using var reader = await info.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MailAccount>> GetAccountsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DisplayName, EmailAddress, UserName, ImapHost, ImapPort, SmtpHost, SmtpPort,
                   ImapUseSsl, SmtpUseSsl, Color, IsEnabled, CreatedAt, Signature, SignatureRtf, MicrosoftClientId,
                   CheckMailOnStartup, CheckMailPeriodically, CheckMailIntervalMinutes, UseImapIdle
            FROM Accounts
            ORDER BY CreatedAt;
            """;

        var result = new List<MailAccount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadAccount(reader, 0));
        }

        return result;
    }

    public async Task<MailAccount?> GetAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DisplayName, EmailAddress, UserName, ImapHost, ImapPort, SmtpHost, SmtpPort,
                   ImapUseSsl, SmtpUseSsl, Color, IsEnabled, CreatedAt, Signature, SignatureRtf, MicrosoftClientId,
                   CheckMailOnStartup, CheckMailPeriodically, CheckMailIntervalMinutes, UseImapIdle
            FROM Accounts
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", accountId.ToString("D"));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAccount(reader, 0) : null;
    }

    public async Task SaveAccountAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Accounts (
                Id, DisplayName, EmailAddress, UserName, ImapHost, ImapPort, SmtpHost, SmtpPort,
                ImapUseSsl, SmtpUseSsl, Color, IsEnabled, CreatedAt, Signature, SignatureRtf, MicrosoftClientId,
                   CheckMailOnStartup, CheckMailPeriodically, CheckMailIntervalMinutes, UseImapIdle)
            VALUES (
                $id, $displayName, $email, $userName, $imapHost, $imapPort, $smtpHost, $smtpPort,
                $imapSsl, $smtpSsl, $color, $enabled, $createdAt, $signature, $signatureRtf, $microsoftClientId,
                $checkMailOnStartup, $checkMailPeriodically, $checkMailIntervalMinutes, $useImapIdle)
            ON CONFLICT(Id) DO UPDATE SET
                DisplayName = excluded.DisplayName,
                EmailAddress = excluded.EmailAddress,
                UserName = excluded.UserName,
                ImapHost = excluded.ImapHost,
                ImapPort = excluded.ImapPort,
                SmtpHost = excluded.SmtpHost,
                SmtpPort = excluded.SmtpPort,
                ImapUseSsl = excluded.ImapUseSsl,
                SmtpUseSsl = excluded.SmtpUseSsl,
                Color = excluded.Color,
                IsEnabled = excluded.IsEnabled,
                Signature = excluded.Signature,
                SignatureRtf = excluded.SignatureRtf,
                MicrosoftClientId = excluded.MicrosoftClientId,
                CheckMailOnStartup = excluded.CheckMailOnStartup,
                CheckMailPeriodically = excluded.CheckMailPeriodically,
                CheckMailIntervalMinutes = excluded.CheckMailIntervalMinutes,
                UseImapIdle = excluded.UseImapIdle;
            """;
        AddAccountParameters(command, account);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Accounts WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", accountId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MailDraft>> GetDraftsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content FROM Drafts ORDER BY UpdatedAt DESC;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var drafts = new List<MailDraft>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (JsonSerializer.Deserialize<MailDraft>(reader.GetString(0)) is { } draft)
            {
                drafts.Add(draft);
            }
        }

        return drafts;
    }

    public async Task SaveDraftAsync(MailDraft draft, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Drafts (Id, AccountId, Content, UpdatedAt)
            VALUES ($id, $accountId, $content, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                AccountId = excluded.AccountId, Content = excluded.Content, UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$id", draft.Id.ToString("D"));
        command.Parameters.AddWithValue("$accountId", draft.AccountId.ToString("D"));
        command.Parameters.AddWithValue("$content", JsonSerializer.Serialize(draft));
        command.Parameters.AddWithValue("$updatedAt", ToDb(draft.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Drafts WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", draftId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MailOutboxItem>> GetOutboxAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content FROM Outbox ORDER BY QueuedAt, Id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<MailOutboxItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (JsonSerializer.Deserialize<MailOutboxItem>(reader.GetString(0)) is { } item)
            {
                items.Add(item);
            }
        }

        return items;
    }

    public async Task SaveOutboxItemAsync(MailOutboxItem item, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Outbox (Id, AccountId, Content, QueuedAt)
            VALUES ($id, $accountId, $content, $queuedAt)
            ON CONFLICT(Id) DO UPDATE SET
                AccountId = excluded.AccountId, Content = excluded.Content, QueuedAt = excluded.QueuedAt;
            """;
        command.Parameters.AddWithValue("$id", item.Id.ToString("D"));
        command.Parameters.AddWithValue("$accountId", item.AccountId.ToString("D"));
        command.Parameters.AddWithValue("$content", JsonSerializer.Serialize(item));
        command.Parameters.AddWithValue("$queuedAt", ToDb(item.QueuedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteOutboxItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Outbox WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", itemId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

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

    public async Task<MessageBody?> GetBodyAsync(long messageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MessageId, Html, Text, AttachmentsJson, AttachmentsLoaded, ReplyInfoJson, InlineImagesLoaded,
                   ContentVersion
            FROM Bodies WHERE MessageId = $id;
            """;
        command.Parameters.AddWithValue("$id", messageId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var attachments = new List<MailAttachment>();
        if (!reader.IsDBNull(3))
        {
            try
            {
                attachments = JsonSerializer.Deserialize<List<MailAttachment>>(reader.GetString(3)) ?? [];
            }
            catch (JsonException)
            {
                attachments = [];
            }
        }

        return new MessageBody
        {
            MessageId = reader.GetInt64(0),
            Html = reader.IsDBNull(1) ? null : reader.GetString(1),
            Text = reader.IsDBNull(2) ? null : reader.GetString(2),
            Attachments = attachments,
            AttachmentsLoaded = !reader.IsDBNull(4) && reader.GetInt32(4) != 0,
            ReplyInfo = ReadReplyInfo(reader),
            InlineImagesLoaded = reader.GetInt32(6) != 0,
            ContentVersion = reader.GetInt32(7),
        };
    }

    private static MailReplyInfo? ReadReplyInfo(SqliteDataReader reader)
    {
        try
        {
            return reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<MailReplyInfo>(reader.GetString(5));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task SaveBodyAsync(MessageBody body, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Bodies (MessageId, Html, Text, AttachmentsJson, AttachmentsLoaded, ReplyInfoJson,
                                InlineImagesLoaded, ContentVersion)
            VALUES ($id, $html, $text, $attachments, $loaded, $replyInfo, $inlineImagesLoaded, $contentVersion)
            ON CONFLICT(MessageId) DO UPDATE SET
                Html = excluded.Html,
                Text = excluded.Text,
                AttachmentsJson = excluded.AttachmentsJson,
                AttachmentsLoaded = excluded.AttachmentsLoaded,
                ReplyInfoJson = excluded.ReplyInfoJson,
                InlineImagesLoaded = excluded.InlineImagesLoaded,
                ContentVersion = excluded.ContentVersion;
            """;
        command.Parameters.AddWithValue("$id", body.MessageId);
        command.Parameters.AddWithValue("$html", (object?)body.Html ?? DBNull.Value);
        command.Parameters.AddWithValue("$text", (object?)body.Text ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$attachments",
            body.Attachments.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(body.Attachments));
        command.Parameters.AddWithValue("$loaded", body.AttachmentsLoaded ? 1 : 0);
        command.Parameters.AddWithValue("$replyInfo",
            body.ReplyInfo is null ? DBNull.Value : JsonSerializer.Serialize(body.ReplyInfo));
        command.Parameters.AddWithValue("$inlineImagesLoaded", body.InlineImagesLoaded ? 1 : 0);
        command.Parameters.AddWithValue("$contentVersion", body.ContentVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);

        if (body.AttachmentsLoaded)
        {
            var hasFileAttachments = body.Attachments.Any(attachment => !attachment.IsInline);
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE Messages SET HasAttachments = $has WHERE Id = $id;";
            update.Parameters.AddWithValue("$has", hasFileAttachments ? 1 : 0);
            update.Parameters.AddWithValue("$id", body.MessageId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<long> GetCachedBodySizeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(
                COALESCE(LENGTH(CAST(Html AS BLOB)), 0) +
                COALESCE(LENGTH(CAST(Text AS BLOB)), 0) +
                COALESCE(LENGTH(CAST(AttachmentsJson AS BLOB)), 0) +
                COALESCE(LENGTH(CAST(ReplyInfoJson AS BLOB)), 0)), 0)
            FROM Bodies;
            """;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    public async Task ClearCachedBodiesAsync(CancellationToken cancellationToken = default)
    {
        await using (var connection = await OpenAsync(cancellationToken))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Bodies;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException)
        {
            // The cached content is gone even if the database cannot be compacted immediately.
        }
    }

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

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static void AddAccountParameters(SqliteCommand command, MailAccount account)
    {
        command.Parameters.AddWithValue("$id", account.Id.ToString("D"));
        command.Parameters.AddWithValue("$displayName", account.DisplayName);
        command.Parameters.AddWithValue("$email", account.EmailAddress);
        command.Parameters.AddWithValue("$userName", account.UserName);
        command.Parameters.AddWithValue("$imapHost", account.ImapHost);
        command.Parameters.AddWithValue("$imapPort", account.ImapPort);
        command.Parameters.AddWithValue("$smtpHost", account.SmtpHost);
        command.Parameters.AddWithValue("$smtpPort", account.SmtpPort);
        command.Parameters.AddWithValue("$imapSsl", account.ImapUseSsl ? 1 : 0);
        command.Parameters.AddWithValue("$smtpSsl", account.SmtpUseSsl ? 1 : 0);
        command.Parameters.AddWithValue("$color", account.Color);
        command.Parameters.AddWithValue("$enabled", account.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$createdAt", ToDb(account.CreatedAt));
        command.Parameters.AddWithValue("$signature", account.Signature);
        command.Parameters.AddWithValue("$signatureRtf", (object?)account.SignatureRtf ?? DBNull.Value);
        command.Parameters.AddWithValue("$microsoftClientId", (object?)account.MicrosoftClientId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$checkMailOnStartup", account.CheckMailOnStartup);
        command.Parameters.AddWithValue("$checkMailPeriodically", account.CheckMailPeriodically);
        command.Parameters.AddWithValue("$checkMailIntervalMinutes", Math.Clamp(account.CheckMailIntervalMinutes, 1, 1440));
        command.Parameters.AddWithValue("$useImapIdle", account.UseImapIdle);
    }

    private static MailAccount ReadAccount(SqliteDataReader reader, int offset) => new()
    {
        Id = Guid.Parse(reader.GetString(offset)),
        DisplayName = reader.GetString(offset + 1),
        EmailAddress = reader.GetString(offset + 2),
        UserName = reader.GetString(offset + 3),
        ImapHost = reader.GetString(offset + 4),
        ImapPort = reader.GetInt32(offset + 5),
        SmtpHost = reader.GetString(offset + 6),
        SmtpPort = reader.GetInt32(offset + 7),
        ImapUseSsl = reader.GetInt32(offset + 8) != 0,
        SmtpUseSsl = reader.GetInt32(offset + 9) != 0,
        Color = reader.GetString(offset + 10),
        IsEnabled = reader.GetInt32(offset + 11) != 0,
        CreatedAt = FromDb(reader.GetString(offset + 12)),
        Signature = reader.GetString(offset + 13),
        SignatureRtf = reader.IsDBNull(offset + 14) ? null : reader.GetString(offset + 14),
        MicrosoftClientId = reader.IsDBNull(offset + 15) ? null : Guid.Parse(reader.GetString(offset + 15)),
        CheckMailOnStartup = reader.GetBoolean(offset + 16),
        CheckMailPeriodically = reader.GetBoolean(offset + 17),
        CheckMailIntervalMinutes = Math.Clamp(reader.GetInt32(offset + 18), 1, 1440),
        UseImapIdle = reader.GetBoolean(offset + 19),
    };

    private static MailFolder ReadFolder(SqliteDataReader reader, int offset) => new()
    {
        Id = reader.GetInt64(offset),
        AccountId = Guid.Parse(reader.GetString(offset + 1)),
        FullName = reader.GetString(offset + 2),
        DisplayName = reader.GetString(offset + 3),
        Role = (FolderRole)reader.GetInt32(offset + 4),
        UidValidity = (uint)reader.GetInt64(offset + 5),
        UidNext = (uint)reader.GetInt64(offset + 6),
        UnreadCount = reader.GetInt32(offset + 7),
        TotalCount = reader.GetInt32(offset + 8),
        LastSyncedAt = reader.IsDBNull(offset + 9) ? null : FromDb(reader.GetString(offset + 9)),
        HighestModSeq = ulong.Parse(reader.GetString(offset + 10), CultureInfo.InvariantCulture),
        LastFullSyncAt = reader.IsDBNull(offset + 11) ? null : FromDb(reader.GetString(offset + 11)),
        ServerMessageCount = reader.IsDBNull(offset + 12) ? null : reader.GetInt32(offset + 12),
    };

    private static MessageSummary ReadMessage(SqliteDataReader reader, int offset) => new()
    {
        Id = reader.GetInt64(offset),
        AccountId = Guid.Parse(reader.GetString(offset + 1)),
        FolderId = reader.GetInt64(offset + 2),
        Uid = (uint)reader.GetInt64(offset + 3),
        MessageId = reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4),
        Subject = reader.GetString(offset + 5),
        FromName = reader.GetString(offset + 6),
        FromAddress = reader.GetString(offset + 7),
        ToAddresses = reader.GetString(offset + 8),
        Date = FromDb(reader.GetString(offset + 9)),
        Preview = reader.GetString(offset + 10),
        IsRead = reader.GetInt32(offset + 11) != 0,
        IsFlagged = reader.GetInt32(offset + 12) != 0,
        HasAttachments = reader.GetInt32(offset + 13) != 0,
        Size = reader.GetInt64(offset + 14),
        ThreadReferences = reader.IsDBNull(offset + 15) ? null : reader.GetString(offset + 15),
        CcAddresses = reader.GetString(offset + 16),
    };

    private static void AddMessageQueryParameters(
        SqliteConnection connection, SqliteCommand command, string? search, MessageFilter filter)
    {
        connection.CreateFunction<string, string, string, string, string, string, bool>("contains_header",
            (subject, name, address, recipients, preview, query) =>
                subject.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                address.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                recipients.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                preview.Contains(query, StringComparison.OrdinalIgnoreCase),
            isDeterministic: true);
        connection.CreateFunction<string?, string, bool>("contains_text",
            (value, query) => value is not null && value.Contains(query, StringComparison.OrdinalIgnoreCase),
            isDeterministic: true);
        connection.CreateFunction<string?, string, bool>("contains_address",
            (value, query) => ContainsAddress(value, query), isDeterministic: true);
        connection.CreateFunction<string?, string, bool>("contains_attachment_name",
            (json, query) => ParseAttachmentNames(json).Contains(query, StringComparison.OrdinalIgnoreCase),
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, bool>(
            "contains_body_text", ContainsBodyText, isDeterministic: true);
        connection.CreateCollation("mail_address", StringComparer.OrdinalIgnoreCase.Compare);
        var query = MessageSearch.Parse(search);
        command.Parameters.AddWithValue("$sender", (object?)query.Sender ?? DBNull.Value);
        command.Parameters.AddWithValue("$recipient", (object?)query.Recipient ?? DBNull.Value);
        command.Parameters.AddWithValue("$subjectQuery", (object?)query.Subject ?? DBNull.Value);
        command.Parameters.AddWithValue("$isRead",
            query.IsRead.HasValue ? query.IsRead.Value ? 1 : 0 : DBNull.Value);
        AddSearchCandidates(command, query.Text);
        command.Parameters.AddWithValue("$search", query.Text.Length == 0 ? DBNull.Value : query.Text);
        command.Parameters.AddWithValue("$unread", filter == MessageFilter.Unread);
        command.Parameters.AddWithValue("$flagged", filter == MessageFilter.Flagged);
        command.Parameters.AddWithValue("$attachments",
            filter == MessageFilter.HasAttachments || query.HasAttachment);
    }

    private static bool ContainsBodyText(string? text, string? html, string search)
    {
        if (!string.IsNullOrEmpty(text) &&
            text.Contains(search, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            return false;
        }

        return MessageText.FromHtml(html).Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private static string ToDb(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static object ToDb(DateTimeOffset? value) =>
        value is null ? DBNull.Value : value.Value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset FromDb(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
