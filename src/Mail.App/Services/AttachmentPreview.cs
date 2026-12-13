using System.IO;
using System.Runtime.Versioning;
using PDFtoImage;
using SkiaSharp;

namespace Mail.App.Services;

public static class AttachmentPreview
{
    [SupportedOSPlatformGuard("windows")]
    [SupportedOSPlatformGuard("linux")]
    [SupportedOSPlatformGuard("macos")]
    private static bool PdfSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public static bool Supports(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".pdf" or ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp";

    public static (byte[] Png, int Count) Render(string path, string name, int page)
    {
        if (!Supports(name))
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

    private static byte[] Encode(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
