using Mail.Core.Domain;
using Microsoft.Data.Sqlite;

namespace Mail.Infrastructure.Data;

public sealed partial class SqliteMailStore
{
    public async Task<IReadOnlyList<RecipientContact>> GetRecipientContactsAsync(
        string? query = null,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            return [];

        await using var connection = await OpenAsync(cancellationToken);
        var candidates = new Dictionary<string, RecipientCandidate>(StringComparer.OrdinalIgnoreCase);

        await using (var history = connection.CreateCommand())
        {
            history.CommandText = """
                SELECT Address, Name, SentCount, LastSentAt
                FROM RecipientHistory
                ORDER BY LastSentAt DESC
                LIMIT 2000;
                """;
            await using var reader = await history.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sent = reader.GetInt64(2);
                AddCandidate(candidates, reader.GetString(1), reader.GetString(0),
                    100_000 + Math.Min(sent, 1000) * 100, FromDb(reader.GetString(3)));
            }
        }

        var accountIds = new List<Guid>();
        await using (var accounts = connection.CreateCommand())
        {
            accounts.CommandText = "SELECT Id FROM Accounts;";
            await using var reader = await accounts.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (Guid.TryParse(reader.GetString(0), out var id))
                    accountIds.Add(id);
            }
        }

        foreach (var accountId in accountIds)
        {
            await using var messages = connection.CreateCommand();
            messages.CommandText = """
                SELECT FromName, FromAddress, ToAddresses, CcAddresses, Date
                FROM Messages
                WHERE AccountId = $accountId
                  AND (FromAddress <> '' OR ToAddresses <> '' OR CcAddresses <> '')
                ORDER BY Date DESC
                LIMIT 500;
                """;
            messages.Parameters.AddWithValue("$accountId", accountId.ToString("D"));
            await using var reader = await messages.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var date = FromDb(reader.GetString(4));
                var fromAddress = reader.GetString(1);
                if (fromAddress.Length > 0)
                    AddCandidate(candidates, reader.GetString(0), fromAddress, 1, date);

                var to = reader.GetString(2);
                if (to.Length > 0)
                {
                    foreach (var contact in RecipientAddress.ParseContacts(to))
                        AddCandidate(candidates, contact.Name, contact.Address, 1, date);
                }

                var cc = reader.GetString(3);
                if (cc.Length > 0)
                {
                    foreach (var contact in RecipientAddress.ParseContacts(cc))
                        AddCandidate(candidates, contact.Name, contact.Address, 1, date);
                }
            }
        }

        var search = query?.Trim() ?? string.Empty;
        return candidates.Values
            .Where(candidate => search.Length == 0 || RecipientAddress.Matches(candidate.Contact, search))
            .OrderBy(candidate => search.Length == 0 ? 0 : RecipientAddress.MatchRank(candidate.Contact, search))
            .ThenByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.LastSeen)
            .ThenBy(candidate => candidate.Contact.Address, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(candidate => candidate.Contact)
            .ToArray();
    }

    public async Task RecordSentRecipientsAsync(
        IReadOnlyList<RecipientContact> recipients,
        CancellationToken cancellationToken = default)
    {
        var normalized = recipients
            .Where(recipient => RecipientAddress.IsValidAddress(recipient.Address))
            .GroupBy(recipient => recipient.Address.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(recipient => recipient.HasName).First())
            .ToArray();
        if (normalized.Length == 0)
            return;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO RecipientHistory (Address, Name, SentCount, LastSentAt)
            VALUES ($address, $name, 1, $lastSentAt)
            ON CONFLICT(Address) DO UPDATE SET
                Name = CASE WHEN excluded.Name <> '' THEN excluded.Name ELSE RecipientHistory.Name END,
                SentCount = RecipientHistory.SentCount + 1,
                LastSentAt = excluded.LastSentAt;
            """;
        var address = command.Parameters.Add("$address", SqliteType.Text);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var lastSentAt = command.Parameters.Add("$lastSentAt", SqliteType.Text);
        lastSentAt.Value = ToDb(DateTimeOffset.UtcNow);
        foreach (var recipient in normalized)
        {
            cancellationToken.ThrowIfCancellationRequested();
            address.Value = recipient.Address.Trim();
            name.Value = recipient.HasName ? recipient.Name.Trim() : string.Empty;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void AddCandidate(
        Dictionary<string, RecipientCandidate> candidates,
        string? name,
        string? address,
        long score,
        DateTimeOffset lastSeen)
    {
        if (!RecipientAddress.IsValidAddress(address))
            return;

        var trimmedAddress = address!.Trim();
        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.Equals(trimmedName, trimmedAddress, StringComparison.OrdinalIgnoreCase))
            trimmedName = string.Empty;

        if (!candidates.TryGetValue(trimmedAddress, out var existing))
        {
            candidates.Add(trimmedAddress, new RecipientCandidate(trimmedName, trimmedAddress, score, lastSeen));
            return;
        }

        existing.Score += score;
        if (lastSeen > existing.LastSeen)
        {
            existing.LastSeen = lastSeen;
            if (trimmedName.Length > 0)
                existing.Name = trimmedName;
        }
        else if (existing.Name.Length == 0 && trimmedName.Length > 0)
        {
            existing.Name = trimmedName;
        }
    }

    private sealed class RecipientCandidate(string name, string address, long score, DateTimeOffset lastSeen)
    {
        public string Name { get; set; } = name;
        public string Address { get; } = address;
        public long Score { get; set; } = score;
        public DateTimeOffset LastSeen { get; set; } = lastSeen;
        public RecipientContact Contact => new(Name, Address);
    }
}
