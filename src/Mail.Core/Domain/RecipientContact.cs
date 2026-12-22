using System.Text;

namespace Mail.Core.Domain;

public sealed record RecipientContact(string Name, string Address)
{
    public string Display
    {
        get
        {
            var name = Name?.Trim() ?? string.Empty;
            if (name.Length == 0 || string.Equals(name, Address, StringComparison.OrdinalIgnoreCase))
                return Address;

            if (name.IndexOfAny([',', ';', '<', '>', '"', '\\', '(', ')', ':']) < 0)
                return $"{name} <{Address}>";

            var escaped = name.Replace("\\", "\\\\").Replace("\"", "\\\"");
            return $"\"{escaped}\" <{Address}>";
        }
    }

    public bool HasName => !string.IsNullOrWhiteSpace(Name) &&
        !string.Equals(Name.Trim(), Address, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => Display;
}

public sealed record RecipientParseResult(IReadOnlyList<RecipientContact> Contacts, string? InvalidValue)
{
    public bool IsValid => InvalidValue is null;
}

public static class RecipientAddress
{
    private const string LocalSpecials = ".!#$%&'*+-/=?^_`{|}~";

    public static RecipientParseResult ParseList(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return new RecipientParseResult([], null);

        var contacts = new List<RecipientContact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in Split(input))
        {
            if (!TryParseContact(part, out var contact))
                return new RecipientParseResult(contacts, part);
            if (seen.Add(contact.Address))
                contacts.Add(contact);
        }

        return new RecipientParseResult(contacts, null);
    }

    public static IReadOnlyList<RecipientContact> ParseContacts(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return [];

        var contacts = new List<RecipientContact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in Split(input))
        {
            if (TryParseContact(part, out var contact) && seen.Add(contact.Address))
                contacts.Add(contact);
        }

        return contacts;
    }

    public static bool IsValidAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;

        if (address.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
            return false;

        var at = address.IndexOf('@');
        if (at <= 0 || at != address.LastIndexOf('@') || at == address.Length - 1)
            return false;

        var local = address[..at];
        var domain = address[(at + 1)..];
        if (local.Length > 64 || domain.Length > 253)
            return false;
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal))
            return false;
        if (local.Any(character =>
                !char.IsLetterOrDigit(character) && !LocalSpecials.Contains(character)))
            return false;

        if (domain[0] == '.' || domain[^1] == '.' || domain.Contains("..", StringComparison.Ordinal))
            return false;

        var labels = domain.Split('.');
        if (labels.Length < 2)
            return false;

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            if (label.Any(character => !char.IsLetterOrDigit(character) && character != '-'))
                return false;
        }

        return true;
    }

    public static string CurrentSegment(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        return text[CurrentSegmentStart(text)..].Trim();
    }

    public static string QueryFromSegment(string? segment)
    {
        var text = segment?.Trim() ?? string.Empty;
        var open = text.LastIndexOf('<');
        if (open >= 0)
            text = text[(open + 1)..].Trim().TrimEnd('>');
        if (text.Length > 0 && text[0] == '"')
            text = text[1..];
        return text.Trim();
    }

    public static string CompleteSegment(string? text, RecipientContact contact)
    {
        var source = text ?? string.Empty;
        var prefix = source[..CurrentSegmentStart(source)].Trim().TrimEnd(',', ';').TrimEnd();
        return prefix.Length == 0 ? contact.Display : $"{prefix}, {contact.Display}";
    }

    public static string FormatList(IReadOnlyList<RecipientContact> contacts) =>
        string.Join(", ", contacts.Select(contact => contact.Display));

    public static bool Matches(RecipientContact contact, string? query)
    {
        var search = query?.Trim() ?? string.Empty;
        if (search.Length == 0)
            return true;

        var display = contact.Display;
        foreach (var term in search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!contact.Address.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !contact.Name.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !display.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static int MatchRank(RecipientContact contact, string? query)
    {
        var search = query?.Trim() ?? string.Empty;
        if (search.Length == 0)
            return 0;

        if (contact.Address.Equals(search, StringComparison.OrdinalIgnoreCase) ||
            contact.Name.Equals(search, StringComparison.OrdinalIgnoreCase) ||
            contact.Display.Equals(search, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (contact.Address.StartsWith(search, StringComparison.OrdinalIgnoreCase) ||
            contact.Name.StartsWith(search, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        foreach (var word in contact.Display.Split(
                     [' ', '\t', '<', '>', '"', '(', ')'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.StartsWith(search, StringComparison.OrdinalIgnoreCase))
                return 2;
        }

        return 3;
    }

    private static bool TryParseContact(string value, out RecipientContact contact)
    {
        contact = null!;
        var text = value.Trim();
        if (text.Length == 0)
            return false;

        var open = text.LastIndexOf('<');
        var close = text.LastIndexOf('>');
        string address;
        var name = string.Empty;
        if (open >= 0 || close >= 0)
        {
            if (open <= 0 || close != text.Length - 1 || close <= open + 1)
                return false;

            address = text[(open + 1)..close].Trim();
            name = Unquote(text[..open].Trim());
        }
        else
        {
            address = text;
        }

        if (!IsValidAddress(address))
            return false;

        contact = new RecipientContact(name, address);
        return true;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];
        return value.Replace("\\\"", "\"").Replace("\\\\", "\\").Trim();
    }

    private static IEnumerable<string> Split(string input)
    {
        var start = 0;
        var quoted = false;
        var angled = false;
        for (var index = 0; index < input.Length; index++)
        {
            var character = input[index];
            if (character == '"' && !angled)
            {
                if (quoted && index + 1 < input.Length && input[index + 1] == '"')
                {
                    index++;
                    continue;
                }

                quoted = !quoted;
            }
            else if (character == '<' && !quoted)
            {
                angled = true;
            }
            else if (character == '>' && !quoted)
            {
                angled = false;
            }
            else if (!quoted && !angled &&
                     character is ',' or ';' or '\r' or '\n')
            {
                var part = input[start..index].Trim();
                if (part.Length > 0)
                    yield return part;
                start = index + 1;
            }
        }

        var last = input[start..].Trim();
        if (last.Length > 0)
            yield return last;
    }

    private static int CurrentSegmentStart(string text)
    {
        var start = 0;
        var quoted = false;
        var angled = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '"' && !angled)
            {
                if (quoted && index + 1 < text.Length && text[index + 1] == '"')
                {
                    index++;
                    continue;
                }

                quoted = !quoted;
            }
            else if (character == '<' && !quoted)
            {
                angled = true;
            }
            else if (character == '>' && !quoted)
            {
                angled = false;
            }
            else if (!quoted && !angled && character is ',' or ';' or '\r' or '\n')
            {
                start = index + 1;
            }
        }

        return start;
    }
}
