using System.IO;
using System.Runtime.Versioning;
using System.Text;
using PDFtoImage;
using SkiaSharp;

namespace Mail.App.Services;

public sealed record AttachmentTextPreview(string Text, bool Truncated);

public static class AttachmentPreview
{
    public const int MaxTextPreviewBytes = 1024 * 1024;

    private static readonly byte[] Utf32BeBom = [0x00, 0x00, 0xFE, 0xFF];
    private static readonly byte[] Utf32LeBom = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];
    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];

    [SupportedOSPlatformGuard("windows")]
    [SupportedOSPlatformGuard("linux")]
    [SupportedOSPlatformGuard("macos")]
    private static bool PdfSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public static bool Supports(string name) => SupportsVisual(name) || SupportsText(name);

    public static bool SupportsVisual(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".pdf" or ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp";

    public static bool SupportsText(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".txt" or ".csv" or ".json" or ".xml" or ".md" or ".log" or ".eml";

    public static (byte[] Png, int Count) Render(string path, string name, int page)
    {
        if (!SupportsVisual(name))
            throw new NotSupportedException();

        using var stream = File.OpenRead(path);
        if (Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            if (!PdfSupported)
                throw new PlatformNotSupportedException();

            var count = Conversion.GetPageCount(stream, leaveOpen: true);
            if (page < 0 || page >= count)
                throw new InvalidDataException();
            stream.Position = 0;
            var size = Conversion.GetPageSize(stream, page, leaveOpen: true);
            var scale = 2400d / Math.Max(size.Width, size.Height);
            if (!double.IsFinite(scale) || size.Width <= 0 || size.Height <= 0)
                throw new InvalidDataException();
            stream.Position = 0;
            var options = new RenderOptions(Width: Math.Max(1, (int)(size.Width * scale)),
                Height: Math.Max(1, (int)(size.Height * scale)));
            using var bitmap = Conversion.ToImage(stream, page, options: options);
            return (Encode(bitmap), count);
        }

        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException();
        var info = codec.Info;
        if ((long)info.Width * info.Height > 40_000_000)
            throw new InvalidDataException();
        var factor = Math.Min(1f, 3200f / Math.Max(info.Width, info.Height));
        var target = codec.GetScaledDimensions(factor);
        using var image = SKBitmap.Decode(codec, new SKImageInfo(target.Width, target.Height))
            ?? throw new InvalidDataException();
        return (Encode(image), 1);
    }

    public static AttachmentTextPreview ReadText(string path, string name, int maxBytes = MaxTextPreviewBytes)
    {
        if (!SupportsText(name))
            throw new NotSupportedException();
        if (maxBytes <= 0 || maxBytes == int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        using var stream = File.OpenRead(path);
        var length = (int)Math.Min((long)maxBytes + 1, stream.Length);
        var buffer = new byte[length];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = stream.Read(buffer, read, buffer.Length - read);
            if (count == 0)
                break;
            read += count;
        }

        var truncated = read > maxBytes;
        var bytes = buffer.AsSpan(0, Math.Min(read, maxBytes));
        return new AttachmentTextPreview(DecodeText(bytes, truncated), truncated);
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes, bool truncated)
    {
        if (bytes.IsEmpty)
            return string.Empty;

        if (bytes.StartsWith(Utf32BeBom))
            return DecodeWith(bytes[Utf32BeBom.Length..], new UTF32Encoding(true, false), truncated);
        if (bytes.StartsWith(Utf32LeBom))
            return DecodeWith(bytes[Utf32LeBom.Length..], new UTF32Encoding(false, false), truncated);
        if (bytes.StartsWith(Utf8Bom))
            return DecodeWith(bytes[Utf8Bom.Length..], new UTF8Encoding(false, false), truncated);
        if (bytes.StartsWith(Utf16BeBom))
            return DecodeWith(bytes[Utf16BeBom.Length..], new UnicodeEncoding(true, false), truncated);
        if (bytes.StartsWith(Utf16LeBom))
            return DecodeWith(bytes[Utf16LeBom.Length..], new UnicodeEncoding(false, false), truncated);

        try
        {
            return DecodeWith(bytes, new UTF8Encoding(false, true), truncated);
        }
        catch (DecoderFallbackException)
        {
            return DecodeWith(bytes, Encoding.Latin1, truncated);
        }
    }

    private static string DecodeWith(ReadOnlySpan<byte> bytes, Encoding encoding, bool truncated)
    {
        if (bytes.IsEmpty)
            return string.Empty;

        var decoder = encoding.GetDecoder();
        var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
        decoder.Convert(bytes, chars, flush: !truncated, out _, out var charsUsed, out _);
        return Sanitize(new string(chars, 0, charsUsed));
    }

    private static string Sanitize(string text)
    {
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..];

        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '\r' or '\n' or '\t' || (!char.IsControl(ch) && ch is not ('\uFFFE' or '\uFFFF')))
            {
                builder?.Append(ch);
                continue;
            }

            builder ??= new StringBuilder(text.Length).Append(text, 0, i);
            builder.Append('\uFFFD');
        }

        return builder?.ToString() ?? text;
    }

    private static byte[] Encode(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
