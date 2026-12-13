using System.Text;
using System.Text.Json;
using Mail.Infrastructure.Mail;
using Microsoft.Data.Sqlite;

namespace Mail.Infrastructure.Data;

public sealed partial class SqliteMailStore
{
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    private static async Task InitializeSearchAsync(SqliteConnection connection, CancellationToken token)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'MessageSearchIndex';";
        if (await command.ExecuteScalarAsync(token) is not null)
            return;

        // Keep writes compatible with older clients: triggers do not call custom functions.
        command.CommandText = """
            CREATE VIRTUAL TABLE MessageSearchIndex USING fts5(
                Terms, tokenize='trigram case_sensitive 1', content='', contentless_delete=1,
                detail=none
            );
            CREATE TABLE SearchPending (Id INTEGER PRIMARY KEY);
            CREATE TABLE ThreadKeys (
                MessageRow INTEGER NOT NULL REFERENCES Messages(Id) ON DELETE CASCADE,
                ThreadKey TEXT NOT NULL,
                PRIMARY KEY (MessageRow, ThreadKey)
            ) WITHOUT ROWID;
            CREATE INDEX IX_ThreadKeys_Key ON ThreadKeys(ThreadKey, MessageRow);
            INSERT INTO SearchPending SELECT Id FROM Messages;
            CREATE TRIGGER SearchNew AFTER INSERT ON Messages BEGIN
                INSERT INTO SearchPending VALUES(new.Id) ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchHeaders AFTER UPDATE OF Subject, FromName, FromAddress, Preview, MessageId, ThreadReferences ON Messages
            WHEN old.Subject IS NOT new.Subject OR old.FromName IS NOT new.FromName
              OR old.FromAddress IS NOT new.FromAddress OR old.Preview IS NOT new.Preview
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
            CREATE TRIGGER SearchBodyRemoved AFTER DELETE ON Bodies BEGIN
                INSERT INTO SearchPending SELECT Id FROM Messages WHERE Id = old.MessageId ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER SearchRemoved AFTER DELETE ON Messages BEGIN
                DELETE FROM SearchPending WHERE Id = old.Id;
                DELETE FROM MessageSearchIndex WHERE rowid = old.Id;
            END;
            """;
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
            connection.CreateFunction<string, string, string, string, string?, string?, string>(
                "index_text", (subject, name, address, preview, text, html) =>
                {
                    var body = !string.IsNullOrWhiteSpace(text) ? text :
                        string.IsNullOrWhiteSpace(html) ? "" : MessageText.FromHtml(html);
                    return string.Join('\n', subject, name, address, preview, body).Replace('\0', ' ').ToUpperInvariant();
                });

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
                    SELECT p.Id, index_text(m.Subject, m.FromName, m.FromAddress, m.Preview, b.Text, b.Html)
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
