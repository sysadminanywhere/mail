using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Mail.Core.Domain;

namespace Mail.App.Html;

public static class ForwardHtml
{
    private static readonly HashSet<string> InlineTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "b", "bdi", "bdo", "cite", "code", "data", "del", "dfn", "em", "font", "i",
        "ins", "kbd", "label", "mark", "q", "s", "samp", "small", "span", "strike", "strong",
        "sub", "sup", "time", "u", "var", "wbr",
    };

    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);

    public static string Build(string header, MessageBody message)
    {
        var source = string.IsNullOrWhiteSpace(message.Html)
            ? PlainTextToHtml(message.Text ?? string.Empty)
            : message.Html;
        var document = new HtmlDocument();
        document.LoadHtml(source);
        ResolveInlineImages(document, message.Attachments);

        var body = document.DocumentNode.SelectSingleNode("//body") ?? document.DocumentNode;
        var blocks = new List<string>();
        CollectBlocks(body, blocks);

        var headerHtml = BuildHeader(header);
        if (headerHtml.Length > 0)
        {
            blocks.Insert(0, $"<p>{headerHtml}</p>");
        }

        return "<!doctype html><html><head><meta charset=\"utf-8\"></head><body>" +
               string.Concat(blocks) + "</body></html>";
    }

    private static string BuildHeader(string header)
    {
        var lines = header.ReplaceLineEndings("\n").Split('\n');
        return string.Join("<br>", lines.Select(line => WebUtility.HtmlEncode(line)));
    }

    private static string PlainTextToHtml(string text)
    {
        var html = new StringBuilder();
        var paragraph = new StringBuilder();
        void Flush()
        {
            if (paragraph.Length > 0)
            {
                html.Append("<p>").Append(paragraph).Append("</p>");
                paragraph.Clear();
            }
        }

        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                Flush();
                continue;
            }

            if (paragraph.Length > 0)
            {
                paragraph.Append("<br>");
            }
            paragraph.Append(WebUtility.HtmlEncode(line));
        }
        Flush();
        return html.Length == 0 ? "<p></p>" : html.ToString();
    }

    private static void ResolveInlineImages(HtmlDocument document, IEnumerable<MailAttachment> attachments)
    {
        var images = document.DocumentNode.SelectNodes("//img");
        if (images is null)
        {
            return;
        }

        var byContentId = attachments
            .Where(attachment => !string.IsNullOrWhiteSpace(attachment.ContentId))
            .GroupBy(attachment => attachment.ContentId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var image in images.ToArray())
        {
            var source = image.GetAttributeValue("src", string.Empty);
            if (!source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
            {
                if (!source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    image.Remove();
                }
                continue;
            }

            var contentId = Uri.UnescapeDataString(source[4..]).Trim('<', '>');
            var dataUrl = byContentId.TryGetValue(contentId, out var attachment)
                ? MessageHtmlRenderer.InlineImageDataUrl(attachment)
                : null;
            if (dataUrl is null)
            {
                image.Remove();
                continue;
            }

            image.SetAttributeValue("src", dataUrl);
            image.Attributes.Remove("srcset");
        }
    }

    private static void CollectBlocks(HtmlNode parent, List<string> blocks)
    {
        var inline = new StringBuilder();
        void Flush()
        {
            var html = inline.ToString();
            inline.Clear();
            if (HasVisibleContent(html))
            {
                blocks.Add($"<p>{html}</p>");
            }
        }

        foreach (var child in parent.ChildNodes)
        {
            if (child.NodeType == HtmlNodeType.Text)
            {
                inline.Append(child.OuterHtml);
                continue;
            }
            if (child.NodeType != HtmlNodeType.Element)
            {
                continue;
            }

            var name = child.Name.ToLowerInvariant();
            if (name is "script" or "style" or "head" or "meta" or "link" or "title" or "noscript")
            {
                continue;
            }
            if (name == "br")
            {
                inline.Append("<br>");
                continue;
            }
            if (name == "img" || InlineTags.Contains(name))
            {
                inline.Append(child.OuterHtml);
                continue;
            }
            if (name == "p")
            {
                Flush();
                if (HasVisibleContent(child.InnerHtml))
                {
                    blocks.Add($"<p>{child.InnerHtml}</p>");
                }
                continue;
            }
            if (name == "table")
            {
                Flush();
                blocks.Add(NormalizeTable(child));
                continue;
            }
            if (name is "ul" or "ol")
            {
                Flush();
                var index = 0;
                foreach (var item in child.ChildNodes.Where(node =>
                             node.NodeType == HtmlNodeType.Element && node.Name.Equals("li", StringComparison.OrdinalIgnoreCase)))
                {
                    index++;
                    var prefix = name == "ol" ? $"{index}. " : "\u2022 ";
                    var inner = item.InnerHtml;
                    if (HasVisibleContent(inner))
                    {
                        blocks.Add($"<p>{prefix}{inner}</p>");
                    }
                }
                continue;
            }
            if (name == "li")
            {
                Flush();
                if (HasVisibleContent(child.InnerHtml))
                {
                    blocks.Add($"<p>\u2022 {child.InnerHtml}</p>");
                }
                continue;
            }

            // Containers such as div, blockquote, section and headings become paragraphs.
            Flush();
            CollectBlocks(child, blocks);
        }

        Flush();
    }

    private static string NormalizeTable(HtmlNode table)
    {
        var rows = table.SelectNodes("./tr|./tbody/tr|./thead/tr|./tfoot/tr")?.ToArray() ?? [];
        if (rows.Length == 0)
        {
            return string.Empty;
        }

        var columns = rows
            .Select(row => row.SelectNodes("./td|./th")?.Count ?? 0)
            .DefaultIfEmpty(0)
            .Max();
        if (columns == 0)
        {
            return string.Empty;
        }

        var html = new StringBuilder("<table><colgroup>");
        for (var column = 0; column < columns; column++)
        {
            html.Append("<col>");
        }
        html.Append("</colgroup>");

        foreach (var row in rows)
        {
            html.Append("<tr>");
            var cells = row.SelectNodes("./td|./th");
            if (cells is not null)
            {
                foreach (var cell in cells)
                {
                    var cellBlocks = new List<string>();
                    CollectBlocks(cell, cellBlocks);
                    var content = cellBlocks.Count > 0 ? string.Concat(cellBlocks) : "<p></p>";
                    html.Append("<td>").Append(content).Append("</td>");
                }
            }
            html.Append("</tr>");
        }

        return html.Append("</table>").ToString();
    }

    private static bool HasVisibleContent(string html)
    {
        if (html.Contains("<img", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var text = WebUtility.HtmlDecode(Tags.Replace(html, string.Empty))
            .Replace("\u00a0", " ", StringComparison.Ordinal);
        return !string.IsNullOrWhiteSpace(text);
    }
}
