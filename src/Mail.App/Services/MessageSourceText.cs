using System.Text;

namespace Mail.App.Services;

public sealed record MessageSourceContent(string Headers, string Source);

public static class MessageSourceText
{
    private const int MaxSourceLength = 2_000_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static MessageSourceContent Parse(byte[] raw)
    {
        var text = Decode(raw);
        var headers = text;

        var boundary = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (boundary < 0)
        {
            boundary = text.IndexOf("\n\n", StringComparison.Ordinal);
        }
        if (boundary < 0)
        {
            boundary = text.IndexOf("\r\r", StringComparison.Ordinal);
        }
        if (boundary >= 0)
        {
            headers = text[..boundary];
        }

        if (text.Length > MaxSourceLength)
        {
            text = text[..MaxSourceLength] + "\n…";
        }

        return new MessageSourceContent(headers, text);
    }

    private static string Decode(byte[] raw)
    {
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(raw);
        }
    }
}
