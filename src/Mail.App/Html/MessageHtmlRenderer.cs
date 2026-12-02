using System.IO;
using System.Net;
using Mail.Core.Domain;
using MimeKit.Text;

namespace Mail.App.Html;

public static class MessageHtmlRenderer
{
    internal const string ContentPolicy =
        "default-src 'none'; img-src data:; style-src 'unsafe-inline'; font-src data:; " +
        "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private const string DocumentStart = "<!doctype html>";
    private const string HtmlDefaults = """
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <style>
        :where(html) { color-scheme: only light; background: white; color: #242424; }
        :where(body) { margin: 16px; }
        </style>
        """;

    public static string Render(MessageBody message, bool dark)
    {
        if (string.IsNullOrWhiteSpace(message.Html))
        {
            return RenderPlainText(message.Text ?? string.Empty, dark);
        }

        using var reader = new StringReader(message.Html);
        using var writer = new StringWriter();
        var tokenizer = new HtmlTokenizer(reader) { DecodeCharacterReferences = false };
        var defaultsWritten = false;
        var inlineImages = new Dictionary<string, string>(StringComparer.Ordinal);
        writer.Write(DocumentStart);

        while (tokenizer.ReadNextToken(out var token))
        {
            if (token.Kind == HtmlTokenKind.DocType)
            {
                continue;
            }

            if (token is HtmlTagToken tag)
            {
                if (!tag.IsEndTag && tag.Id is HtmlTagId.Html or HtmlTagId.Head && !defaultsWritten)
                {
                    tag.WriteTo(writer);
                    if (tag.Id == HtmlTagId.Head)
                    {
                        writer.Write(HtmlDefaults);
                        defaultsWritten = true;
                    }

                    continue;
                }

                if (tag.Id == HtmlTagId.Base || tag.Id == HtmlTagId.Meta &&
                    tag.Attributes.Any(attribute => attribute.Name.Equals("http-equiv", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            if (!defaultsWritten && token.Kind != HtmlTokenKind.Comment &&
                (token is not HtmlDataToken data || !string.IsNullOrWhiteSpace(data.Data)))
            {
                writer.Write(HtmlDefaults);
                defaultsWritten = true;
            }

            if (token is HtmlTagToken { Id: HtmlTagId.Image, IsEndTag: false } imageTag &&
                imageTag.Attributes.FirstOrDefault(attribute => attribute.Id == HtmlAttributeId.Src)?.Value is { } source &&
                source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
            {
                var contentId = Uri.UnescapeDataString(source[4..]).Trim('<', '>');
                if (!inlineImages.TryGetValue(contentId, out var dataUrl) &&
                    GetInlineImage(message.Attachments, contentId) is { } imageUrl)
                {
                    dataUrl = imageUrl;
                    inlineImages.Add(contentId, imageUrl);
                }

                if (dataUrl is not null)
                {
                    var attributes = imageTag.Attributes
                        .Where(attribute => !attribute.Name.Equals("srcset", StringComparison.OrdinalIgnoreCase))
                        .Select(attribute => attribute.Id == HtmlAttributeId.Src
                            ? new HtmlAttribute(HtmlAttributeId.Src, dataUrl)
                            : attribute);
                    new HtmlTagToken(imageTag.Name, attributes, imageTag.IsEmptyElement).WriteTo(writer);
                    continue;
                }
            }

            token.WriteTo(writer);
        }

        return writer.ToString();
    }

    private static string? GetInlineImage(IEnumerable<MailAttachment> attachments, string contentId)
    {
        var image = attachments.FirstOrDefault(attachment => attachment.ContentId == contentId);
        if (image?.LocalPath is not { } path)
        {
            return null;
        }

        var mediaType = image.ContentType.ToLowerInvariant();
        if (mediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif"))
        {
            return null;
        }

        try
        {
            return new FileInfo(path).Length <= 25 * 1024 * 1024
                ? $"data:{mediaType};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}"
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string RenderError(string message, bool dark) => RenderPlainText(message, dark);

    private static string RenderPlainText(string text, bool dark)
    {
        var theme = dark ? "dark" : "light";
        var background = dark ? "#1f1f1f" : "#fafafa";
        var foreground = dark ? "#ededed" : "#242424";
        return $$"""
            <!doctype html>
            <html>
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <style>
            html { color-scheme: only {{theme}}; background: {{background}}; color: {{foreground}}; }
            body {
                margin: 18px 22px 28px;
                font: 15px/1.55 "Segoe UI", Arial, sans-serif;
                white-space: pre-wrap;
                overflow-wrap: anywhere;
            }
            </style>
            </head>
            <body>{{WebUtility.HtmlEncode(text)}}</body>
            </html>
            """;
    }
}
