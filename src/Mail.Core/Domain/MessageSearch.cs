namespace Mail.Core.Domain;

public readonly record struct MessageSearch(string? Sender, string Text)
{
    public static MessageSearch Parse(string? input)
    {
        var query = input?.Trim() ?? string.Empty;
        if (query.StartsWith("from:", StringComparison.OrdinalIgnoreCase))
        {
            var end = 5;
            while (end < query.Length && !char.IsWhiteSpace(query[end]))
                end++;
            var address = query[5..end];
            if (IsAddress(address))
                return new(address, query[end..].TrimStart());
        }
        return new(null, query);
    }

    public static bool IsAddress(string address) =>
        address.IndexOf('@') > 0 && !address.EndsWith('@') && !address.Any(char.IsWhiteSpace);
}
