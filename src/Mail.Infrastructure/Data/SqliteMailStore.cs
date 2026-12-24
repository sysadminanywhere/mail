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
        command.Parameters.AddWithValue("$isFlagged",
            query.IsFlagged.HasValue ? query.IsFlagged.Value ? 1 : 0 : DBNull.Value);
        command.Parameters.AddWithValue("$after", query.After is null ? DBNull.Value : ToDb(query.After.Value));
        command.Parameters.AddWithValue("$before", query.Before is null ? DBNull.Value : ToDb(query.Before.Value));
        command.Parameters.AddWithValue("$largerThan", query.LargerThan.HasValue ? query.LargerThan.Value : DBNull.Value);
        command.Parameters.AddWithValue("$smallerThan", query.SmallerThan.HasValue ? query.SmallerThan.Value : DBNull.Value);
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
