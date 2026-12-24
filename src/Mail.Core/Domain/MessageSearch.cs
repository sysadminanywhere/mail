using System.Globalization;
using System.Text;

namespace Mail.Core.Domain;

public readonly record struct MessageSearch(
    string? Sender,
    string? Recipient,
    string? Subject,
    bool HasAttachment,
    bool? IsRead,
    bool? IsFlagged,
    DateTimeOffset? After,
    DateTimeOffset? Before,
    long? LargerThan,
    long? SmallerThan,
    string Text)
{
    public static MessageSearch Parse(string? input, DateTimeOffset? now = null)
    {
        var query = input?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return new MessageSearch(null, null, null, false, null, null, null, null, null, null, string.Empty);
        }

        string? sender = null;
        string? recipient = null;
        string? subject = null;
        var hasAttachment = false;
        bool? isRead = null;
        bool? isFlagged = null;
        DateTimeOffset? after = null;
        DateTimeOffset? before = null;
        long? largerThan = null;
        long? smallerThan = null;
        var text = new StringBuilder();
        var index = 0;
        while (index < query.Length)
        {
            while (index < query.Length && char.IsWhiteSpace(query[index]))
                index++;
            if (index >= query.Length)
                break;

            var token = ReadToken(query, ref index);
            if (TryReadOperator(token, out var name, out var value))
            {
                switch (name)
                {
                    case "from" when IsAddress(value):
                        sender = value;
                        continue;
                    case "to" when IsAddress(value):
                        recipient = value;
                        continue;
                    case "subject" when value.Length > 0:
                        subject = subject is null ? value : $"{subject} {value}";
                        continue;
                    case "has" when value.Equals("attachment", StringComparison.OrdinalIgnoreCase) ||
                                        value.Equals("attachments", StringComparison.OrdinalIgnoreCase):
                        hasAttachment = true;
                        continue;
                    case "is" when value.Equals("unread", StringComparison.OrdinalIgnoreCase):
                        isRead = false;
                        continue;
                    case "is" when value.Equals("read", StringComparison.OrdinalIgnoreCase):
                        isRead = true;
                        continue;
                    case "is" when value.Equals("flagged", StringComparison.OrdinalIgnoreCase):
                        isFlagged = true;
                        continue;
                    case "is" when value.Equals("unflagged", StringComparison.OrdinalIgnoreCase):
                        isFlagged = false;
                        continue;
                    case "after" when TryParseDate(value, out var afterDate):
                        after = after is null || afterDate > after ? afterDate : after;
                        continue;
                    case "before" when TryParseDate(value, out var beforeDate):
                        before = before is null || beforeDate < before ? beforeDate : before;
                        continue;
                    case "newer" or "newer_than" when TryParseAge(value, out var newerAge):
                        var newerBound = (now ?? DateTimeOffset.UtcNow) - newerAge;
                        after = after is null || newerBound > after ? newerBound : after;
                        continue;
                    case "older" or "older_than" when TryParseAge(value, out var olderAge):
                        var olderBound = (now ?? DateTimeOffset.UtcNow) - olderAge;
                        before = before is null || olderBound < before ? olderBound : before;
                        continue;
                    case "larger" when TryParseSize(value, out var minimumSize):
                        largerThan = largerThan is null ? minimumSize : Math.Max(largerThan.Value, minimumSize);
                        continue;
                    case "smaller" when TryParseSize(value, out var maximumSize):
                        smallerThan = smallerThan is null ? maximumSize : Math.Min(smallerThan.Value, maximumSize);
                        continue;
                }
            }

            if (text.Length > 0)
                text.Append(' ');
            text.Append(token);
        }

        return new MessageSearch(
            sender, recipient, subject, hasAttachment, isRead, isFlagged,
            after, before, largerThan, smallerThan, text.ToString());
    }

    public static bool IsAddress(string address) =>
        address.IndexOf('@') > 0 && !address.EndsWith('@') && !address.Any(char.IsWhiteSpace);

    private static bool TryParseDate(string value, out DateTimeOffset result)
    {
        result = default;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return false;
        }

        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (TimeZoneInfo.Local.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        result = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime();
        return true;
    }

    private static bool TryParseAge(string value, out TimeSpan result)
    {
        result = default;
        if (value.Length < 2)
        {
            return false;
        }

        if (!long.TryParse(value[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var amount) ||
            amount <= 0 || amount > 10_000_000)
        {
            return false;
        }

        var days = char.ToLowerInvariant(value[^1]) switch
        {
            'd' => amount,
            'w' => amount * 7,
            'm' => amount * 30,
            'y' => amount * 365,
            _ => 0,
        };
        if (days <= 0 || days > TimeSpan.MaxValue.TotalDays)
        {
            return false;
        }

        result = TimeSpan.FromDays(days);
        return true;
    }

    private static bool TryParseSize(string value, out long result)
    {
        result = 0;
        if (value.Length == 0)
        {
            return false;
        }

        long multiplier = 1;
        var numberPart = value;
        if (char.IsLetter(value[^1]))
        {
            var lower = value.ToLowerInvariant();
            if (lower.EndsWith("kb", StringComparison.Ordinal))
            {
                multiplier = 1024;
                numberPart = value[..^2];
            }
            else if (lower.EndsWith("mb", StringComparison.Ordinal))
            {
                multiplier = 1024 * 1024;
                numberPart = value[..^2];
            }
            else if (lower.EndsWith("gb", StringComparison.Ordinal))
            {
                multiplier = 1024L * 1024 * 1024;
                numberPart = value[..^2];
            }
            else if (lower.EndsWith('k'))
            {
                multiplier = 1024;
                numberPart = value[..^1];
            }
            else if (lower.EndsWith('m'))
            {
                multiplier = 1024 * 1024;
                numberPart = value[..^1];
            }
            else if (lower.EndsWith('g'))
            {
                multiplier = 1024L * 1024 * 1024;
                numberPart = value[..^1];
            }
            else if (lower.EndsWith('b'))
            {
                numberPart = value[..^1];
            }
            else
            {
                return false;
            }
        }

        if (!long.TryParse(numberPart, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            return false;
        }

        try
        {
            result = checked(amount * multiplier);
            return result > 0;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static string ReadToken(string input, ref int index)
    {
        var start = index;
        var quoted = false;
        while (index < input.Length)
        {
            var ch = input[index];
            if (ch == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && char.IsWhiteSpace(ch))
            {
                break;
            }

            index++;
        }

        return input[start..index];
    }

    private static bool TryReadOperator(string token, out string name, out string value)
    {
        var separator = token.IndexOf(':');
        if (separator <= 0 || separator == token.Length - 1)
        {
            name = string.Empty;
            value = string.Empty;
            return false;
        }

        name = token[..separator].ToLowerInvariant();
        value = token[(separator + 1)..].Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1].Trim();
        }

        return value.Length > 0;
    }
}
