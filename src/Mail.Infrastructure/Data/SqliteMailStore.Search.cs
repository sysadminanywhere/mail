using System.Globalization;
using System.Text;
using System.Text.Json;
using Mail.Core.Domain;
using Mail.Infrastructure.Mail;
using Microsoft.Data.Sqlite;

namespace Mail.Infrastructure.Data;

public sealed partial class SqliteMailStore
{
    private const int CurrentSearchSchemaVersion = 3;
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    private static async Task InitializeSearchAsync(SqliteConnection connection, CancellationToken token)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var schemaVersion = Convert.ToInt32(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'MessageSearchIndex';";
        var indexExists = await command.ExecuteScalarAsync(token) is not null;
        if (indexExists && schemaVersion >= CurrentSearchSchemaVersion)
            return;

        if (indexExists)
        {
            // Rebuild an index created before recipients and attachment names were searchable.
            command.CommandText = """
                DROP TRIGGER IF EXISTS SearchNew;
                DROP TRIGGER IF EXISTS SearchHeaders;
                DROP TRIGGER IF EXISTS SearchBodyNew;
                DROP TRIGGER IF EXISTS SearchBodyChanged;
                DROP TRIGGER IF EXISTS SearchBodyAttachments;
                DROP TRIGGER IF EXISTS SearchBodyRemoved;
                DROP TRIGGER IF EXISTS SearchRemoved;
                DROP TABLE IF EXISTS MessageSearchIndex;
                DROP TABLE IF EXISTS SearchPending;
                """;
            await command.ExecuteNonQueryAsync(token);
        }

        // Keep writes compatible with older clients: triggers do not call custom functions.
        command.CommandText = """
            CREATE VIRTUAL TABLE MessageSearchIndex USING fts5(
                Terms, tokenize='trigram case_sensitive 1', content='', contentless_delete=1,
                detail=none
            );
            CREATE TABLE SearchPending (Id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS ThreadKeys (
                MessageRow INTEGER NOT NULL REFERENCES Messages(Id) ON DELETE CASCADE,
                ThreadKey TEXT NOT NULL,
                PRIMARY KEY (MessageRow, ThreadKey)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS IX_ThreadKeys_Key ON ThreadKeys(ThreadKey, MessageRow);
            INSERT INTO SearchPending SELECT Id FROM Messages;
            CREATE TRIGGER SearchNew AFTER INSERT ON Messages BEGIN
                INSERT INTO SearchPending VALUES(new.Id) ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchHeaders AFTER UPDATE OF Subject, FromName, FromAddress, ToAddresses, CcAddresses, Preview, MessageId, ThreadReferences ON Messages
            WHEN old.Subject IS NOT new.Subject OR old.FromName IS NOT new.FromName
              OR old.FromAddress IS NOT new.FromAddress OR old.ToAddresses IS NOT new.ToAddresses
              OR old.CcAddresses IS NOT new.CcAddresses
              OR old.Preview IS NOT new.Preview
              OR old.MessageId IS NOT new.MessageId OR old.ThreadReferences IS NOT new.ThreadReferences BEGIN
                INSERT INTO SearchPending VALUES(new.Id) ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchBodyNew AFTER INSERT ON Bodies BEGIN
                INSERT INTO SearchPending VALUES(new.MessageId) ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchBodyChanged AFTER UPDATE OF Text, Html ON Bodies
            WHEN old.Text IS NOT new.Text OR old.Html IS NOT new.Html BEGIN
                INSERT INTO SearchPending VALUES(new.MessageId) ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchBodyAttachments AFTER UPDATE OF AttachmentsJson ON Bodies
            WHEN old.AttachmentsJson IS NOT new.AttachmentsJson BEGIN
                INSERT INTO SearchPending VALUES(new.MessageId) ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchBodyRemoved AFTER DELETE ON Bodies BEGIN
                INSERT INTO SearchPending SELECT Id FROM Messages WHERE Id = old.MessageId ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchRemoved AFTER DELETE ON Messages BEGIN
                DELETE FROM SearchPending WHERE Id = old.Id;
                DELETE FROM MessageSearchIndex WHERE rowid = old.Id;
            END;
            """;
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = $"PRAGMA user_version = {CurrentSearchSchemaVersion};";
        await command.ExecuteNonQueryAsync(token);
        transaction.Commit();
    }

    public async Task UpdateSearchIndexAsync(CancellationToken cancellationToken = default)
    {
        if (!await _indexLock.WaitAsync(0, cancellationToken)) return;
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            connection.CreateFunction<string?, string?, string>("thread_keys", (id, references) =>
                JsonSerializer.Serialize((references?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [])
                    .Append(id).Where(key => !string.IsNullOrWhiteSpace(key))));
            connection.CreateFunction<string?, string, bool>("contains_text",
                (value, query) => value is not null && value.Contains(query, StringComparison.OrdinalIgnoreCase),
                isDeterministic: true);
            connection.CreateFunction<string?, string, bool>("contains_address",
                (value, query) => ContainsAddress(value, query), isDeterministic: true);
            connection.CreateFunction<string?, string, bool>("contains_attachment_name",
                (json, query) => ParseAttachmentNames(json).Contains(query, StringComparison.OrdinalIgnoreCase),
                isDeterministic: true);
            connection.CreateFunction<string?, string>("attachment_names", ParseAttachmentNames,
                isDeterministic: true);
            connection.CreateFunction<string, string, string, string, string, string, string?, string?, string>(
                "index_text", (subject, name, address, recipients, preview, attachments, text, html) =>
                {
                    var body = string.Join('\n', text ?? string.Empty,
                        string.IsNullOrWhiteSpace(html) ? string.Empty : MessageText.FromHtml(html));
                    return string.Join('\n', subject, name, address, recipients, preview, attachments, body)
                        .Replace('\0', ' ').ToUpperInvariant();
                }, isDeterministic: true);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SELECT max(Id) FROM (SELECT Id FROM SearchPending ORDER BY Id LIMIT 256);";
                if (await command.ExecuteScalarAsync(cancellationToken) is not long last)
                    return;
                // Keep the pending queue first. Reversing this join rescans all earlier messages per batch.
                command.Parameters.AddWithValue("$last", last);
                command.CommandText = """
                    INSERT OR REPLACE INTO MessageSearchIndex(rowid, Terms)
                    SELECT p.Id, index_text(m.Subject, m.FromName, m.FromAddress,
                                           m.ToAddresses || char(10) || m.CcAddresses, m.Preview,
                                           attachment_names(b.AttachmentsJson), b.Text, b.Html)
                    FROM SearchPending p CROSS JOIN Messages m ON m.Id = p.Id
                    LEFT JOIN Bodies b ON b.MessageId = p.Id WHERE p.Id <= $last;
                    DELETE FROM ThreadKeys WHERE MessageRow IN (SELECT Id FROM SearchPending WHERE Id <= $last);
                    INSERT OR IGNORE INTO ThreadKeys(MessageRow, ThreadKey)
                    SELECT p.Id, k.value FROM SearchPending p CROSS JOIN Messages m ON m.Id = p.Id
                    CROSS JOIN json_each(thread_keys(m.MessageId, m.ThreadReferences)) k
                    WHERE p.Id <= $last;
                    DELETE FROM SearchPending WHERE Id <= $last;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                transaction.Commit();
            }
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private static async Task RestrictToConversationsAsync(SqliteConnection connection, SqliteCommand command,
        IReadOnlyList<long> seeds, CancellationToken token)
    {
        // Until backfill completes, grouping the full inbox preserves links through pending messages.
        using var check = connection.CreateCommand();
        check.Transaction = command.Transaction;
        check.CommandText = "SELECT 1 FROM SearchPending LIMIT 1";
        if (await check.ExecuteScalarAsync(token) is not null) return;

        command.Parameters.AddWithValue("$seeds", JsonSerializer.Serialize(seeds));
        command.CommandText = command.CommandText.Replace("/* conversation scope */", """
            AND m.Id IN (
                -- Visit each key once per account, even for long threads with many shared references.
                -- CROSS JOIN keeps the recursive step on indexed lookups instead of scanning an account.
                WITH RECURSIVE linked(Id, ThreadKey, AccountId) AS (
                    SELECT seed.Id, NULL, seed.AccountId FROM json_each($seeds) ids
                    CROSS JOIN Messages seed ON seed.Id = ids.value
                    UNION
                    SELECT NULL, origin.ThreadKey, linked.AccountId FROM linked
                    CROSS JOIN ThreadKeys origin ON origin.MessageRow = linked.Id
                    UNION
                    SELECT peer.Id, NULL, peer.AccountId FROM linked
                    CROSS JOIN ThreadKeys sibling ON sibling.ThreadKey = linked.ThreadKey
                    CROSS JOIN Messages peer ON peer.Id = sibling.MessageRow AND peer.AccountId = linked.AccountId
                    CROSS JOIN Folders pf ON pf.Id = peer.FolderId AND pf.Role IN ($inbox, $sent)
                )
                SELECT Id FROM linked WHERE Id IS NOT NULL
            )
            """);
    }

    private static string ParseAttachmentNames(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.Empty;

        try
        {
            var attachments = JsonSerializer.Deserialize<List<MailAttachment>>(json);
            return attachments is null
                ? string.Empty
                : string.Join('\n', attachments.Select(attachment => attachment.FileName));
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static bool ContainsAddress(string? addresses, string query)
    {
        if (string.IsNullOrWhiteSpace(addresses))
            return false;

        foreach (var raw in addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Equals(query, StringComparison.OrdinalIgnoreCase))
                return true;
            var open = raw.LastIndexOf('<');
            var close = raw.LastIndexOf('>');
            if (open >= 0 && close > open &&
                raw[(open + 1)..close].Trim().Equals(query, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void AddSearchCandidates(SqliteCommand command, string text)
    {
        if (text.Length < 3 || text.Contains('\0')) return;
        // The compact index stores no positions. Verify exact substrings on the candidates,
        // including new or modified messages still waiting for the background indexer.
        var letters = text.ToUpperInvariant().EnumerateRunes().Take(24).ToArray();
        if (letters.Length < 3) return;
        var terms = new HashSet<string>();
        for (var i = 0; i + 2 < letters.Length; i += 3)
        {
            var term = $"{letters[i]}{letters[i + 1]}{letters[i + 2]}";
            terms.Add("\"" + term.Replace("\"", "\"\"") + "\"");
        }
        command.CommandText = command.CommandText.Replace("/* search candidates */", """
            AND m.Id IN (SELECT rowid FROM MessageSearchIndex WHERE MessageSearchIndex MATCH $terms
                         UNION ALL SELECT Id FROM SearchPending)
            """);
        command.Parameters.AddWithValue("$terms", string.Join(" AND ", terms));
    }
}
