using System.Text;

namespace Mail.Core.Domain;

public readonly record struct MessageSearch(
    string? Sender,
    string? Recipient,
    string? Subject,
    bool HasAttachment,
    bool? IsRead,
    string Text)
{
    public static MessageSearch Parse(string? input)
    {
        var query = input?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return new MessageSearch(null, null, null, false, null, string.Empty);
        }

        string? sender = null;
        string? recipient = null;
        string? subject = null;
        var hasAttachment = false;
        bool? isRead = null;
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
                }
            }

            if (text.Length > 0)
                text.Append(' ');
            text.Append(token);
        }

        return new MessageSearch(sender, recipient, subject, hasAttachment, isRead, text.ToString());
    }

    public static bool IsAddress(string address) =>
        address.IndexOf('@') > 0 && !address.EndsWith('@') && !address.Any(char.IsWhiteSpace);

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
