using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using Mail.Core.Domain;
using MimeKit.Text;

namespace Mail.App.Html;

public static class MessageHtmlRenderer
{
    internal const string ContentPolicy =
        "default-src 'none'; img-src data:; style-src 'unsafe-inline'; font-src data:; " +
        "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private const string DocumentStart = "<!doctype html>";
    private static readonly Regex BackgroundUrl = new(
        """(?<prefix>(?:^|[;{])\s*background(?:-image)?\s*:\s*[^;{}]*?)url\(\s*(?:"(?<url>[^"]*)"|'(?<url>[^']*)'|(?<url>[^\s()]+))\s*\)""",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private const string HtmlDefaults = """
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <style>
        :where(html) { color-scheme: only light; background: white; color: #242424; }
        :where(body) { margin: 16px; }
        @media print {
        :where(html) { background: white !important; color: #242424 !important; }
        :where(body) { margin: 0; }
        }
        </style>
        """;

    public static string Render(MessageBody message, bool dark,
        ISet<Uri>? remoteSources = null, IReadOnlyDictionary<Uri, string>? remoteImages = null)
    {
        if (string.IsNullOrWhiteSpace(message.Html))
        {
            return RenderPlainText(message.Text ?? string.Empty, dark);
        }

        using var reader = new StringReader(message.Html);
        using var writer = new StringWriter();
        var tokenizer = new HtmlTokenizer(reader) { DecodeCharacterReferences = false };
        var defaultsWritten = false;
        var inStyle = false;
        var inPicture = false;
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
                if (tag.Id == HtmlTagId.Style)
                {
                    inStyle = !tag.IsEndTag;
                }
                if (tag.Name.Equals("picture", StringComparison.OrdinalIgnoreCase))
                {
                    inPicture = !tag.IsEndTag;
                }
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

                if (tag.Id is HtmlTagId.Base or HtmlTagId.Meta or HtmlTagId.Link ||
                    tag.Name.Equals("iframe", StringComparison.OrdinalIgnoreCase) ||
                    tag.Name.Equals("object", StringComparison.OrdinalIgnoreCase) ||
                    tag.Name.Equals("embed", StringComparison.OrdinalIgnoreCase))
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

            if (inStyle && token is HtmlDataToken css)
            {
                writer.Write(RewriteBackgrounds(css.Data, remoteSources, remoteImages));
                continue;
            }

            if (token is HtmlTagToken { IsEndTag: false } element)
            {
                var attributes = element.Attributes.Where(attribute =>
                    !attribute.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) &&
                    !attribute.Name.Equals("ping", StringComparison.OrdinalIgnoreCase) &&
                    !attribute.Name.Equals("download", StringComparison.OrdinalIgnoreCase)).Select(attribute =>
                {
                    if (attribute.Name.Equals("style", StringComparison.OrdinalIgnoreCase))
                    {
                        var decoded = WebUtility.HtmlDecode(attribute.Value ?? string.Empty);
                        var style = RewriteBackgrounds(decoded, remoteSources, remoteImages);
                        return style == decoded ? attribute : new HtmlAttribute(attribute.Name, style);
                    }

                    if (attribute.Name.Equals("background", StringComparison.OrdinalIgnoreCase) &&
                        ResolveRemote(attribute.Value, remoteSources, remoteImages) is { } background)
                    {
                        return new HtmlAttribute(attribute.Name, background);
                    }

                    return attribute;
                }).ToList();

                if ((element.Id == HtmlTagId.A || element.Name.Equals("area", StringComparison.OrdinalIgnoreCase)) &&
                    attributes.FirstOrDefault(attribute => attribute.Name.Equals("href", StringComparison.OrdinalIgnoreCase))?.Value is { } href &&
                    Uri.TryCreate(WebUtility.HtmlDecode(href), UriKind.Absolute, out var link) &&
                    link.Scheme is "http" or "https" or "mailto")
                {
                    // Send external links to NewWindowRequested without navigating the message preview.
                    attributes.RemoveAll(attribute => attribute.Name.Equals("target", StringComparison.OrdinalIgnoreCase));
                    attributes.Add(new HtmlAttribute("target", "_blank"));
                }

                if (element.Id == HtmlTagId.Image || inPicture && element.Id == HtmlTagId.Source)
                {
                    var source = attributes.FirstOrDefault(attribute => attribute.Id == HtmlAttributeId.Src)?.Value;
                    var srcset = attributes.FirstOrDefault(attribute =>
                        attribute.Name.Equals("srcset", StringComparison.OrdinalIgnoreCase));
                    var dataUrl = ResolveRemote(source, remoteSources, remoteImages);
                    if (element.Id == HtmlTagId.Image && source?.StartsWith("cid:", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        var contentId = Uri.UnescapeDataString(source[4..]).Trim('<', '>');
                        if (!inlineImages.TryGetValue(contentId, out dataUrl) &&
                            GetInlineImage(message.Attachments, contentId) is { } imageUrl)
                        {
                            dataUrl = imageUrl;
                            inlineImages.Add(contentId, imageUrl);
                        }
                    }
                    else if (dataUrl is null && srcset?.Value is { } candidates &&
                             RemoteMessageImages.ParseSource(source ?? string.Empty) is null)
                    {
                        var candidate = FirstRemoteSource(candidates);
                        dataUrl = ResolveRemote(candidate, remoteSources, remoteImages);
                    }

                    if (dataUrl is not null)
                    {
                        attributes.RemoveAll(attribute => attribute == srcset || attribute.Id == HtmlAttributeId.Src);
                        attributes.Add(element.Id == HtmlTagId.Image
                            ? new HtmlAttribute(HtmlAttributeId.Src, dataUrl)
                            : new HtmlAttribute("srcset", dataUrl));
                    }
                }

                if (!attributes.SequenceEqual(element.Attributes))
                {
                    new HtmlTagToken(element.Name, attributes, element.IsEmptyElement).WriteTo(writer);
                    continue;
                }
            }

            token.WriteTo(writer);
        }

        return writer.ToString();
    }

    private static string RewriteBackgrounds(string style, ISet<Uri>? sources, IReadOnlyDictionary<Uri, string>? images) =>
        BackgroundUrl.Replace(style, match =>
            ResolveRemote(match.Groups["url"].Value, sources, images) is { } dataUrl
                ? $"{match.Groups["prefix"].Value}url(\"{dataUrl}\")"
                : match.Value);

    private static string? ResolveRemote(string? source, ISet<Uri>? sources, IReadOnlyDictionary<Uri, string>? images)
    {
        if (source is null || RemoteMessageImages.ParseSource(source) is not { } uri)
        {
            return null;
        }

        if (sources is { Count: < RemoteMessageImages.MaxImages })
        {
            sources.Add(uri);
        }
        return images?.GetValueOrDefault(uri);
    }

    private static string? FirstRemoteSource(string srcset)
    {
        var remaining = WebUtility.HtmlDecode(srcset).AsSpan();
        while (!remaining.IsEmpty)
        {
            remaining = remaining.TrimStart().TrimStart(',').TrimStart();
            var space = remaining.IndexOfAny(" \t\r\n\f");
            var url = space < 0 ? remaining : remaining[..space];
            var candidate = url.TrimEnd(',').ToString();
            if (RemoteMessageImages.ParseSource(candidate) is not null)
            {
                return candidate;
            }

            if (space < 0)
            {
                break;
            }

            var separator = url.EndsWith(",") ? space : remaining[space..].IndexOf(',') + space;
            if (separator < space)
            {
                break;
            }
            remaining = remaining[(separator + 1)..];
        }

        return null;
    }

    private static string? GetInlineImage(IEnumerable<MailAttachment> attachments, string contentId) =>
        InlineImageDataUrl(attachments.FirstOrDefault(attachment => attachment.ContentId == contentId));

    internal static string? InlineImageDataUrl(MailAttachment? image)
    {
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
            @media print {
                html { background: #fff !important; color: #242424 !important; }
                body { margin: 0; }
            }
            </style>
            </head>
            <body>{{WebUtility.HtmlEncode(text)}}</body>
            </html>
            """;
    }
}
