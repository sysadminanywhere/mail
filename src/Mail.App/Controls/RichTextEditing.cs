using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using AvRichTextBox;
using HtmlAgilityPack;
using Mail.App.Localization;

namespace Mail.App.Controls;

internal static class RichTextEditing
{
    public static void LoadPlainText(RichTextBox editor, string text) => editor.LoadRtf(EncodePlainText(text));

    public static string EncodePlainText(string text)
    {
        var rtf = new StringBuilder(@"{\rtf1\ansi\uc1{\fonttbl{\f0 Arial;}}\deff0\f0\fs22\margl0\margr0\margt0\margb0 ");
        foreach (var character in text.ReplaceLineEndings("\n"))
        {
            switch (character)
            {
                case '\n': rtf.Append(@"\par "); break;
                case '\t': rtf.Append(@"\tab "); break;
                case '\\' or '{' or '}': rtf.Append('\\').Append(character); break;
                case > '\x7e':
                    rtf.Append(@"\u").Append(((short)character).ToString(CultureInfo.InvariantCulture)).Append('?');
                    break;
                default: rtf.Append(character); break;
            }
        }

        return rtf.Append('}').ToString();
    }

    public static string ReadText(RichTextBox editor) => ReadText(editor.FlowDocument);

    public static string ReadText(FlowDocument document)
    {
        var text = document.Text.ReplaceLineEndings("\n");
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    public static string ExportHtml(RichTextBox editor)
    {
        string html;
        var culture = CultureInfo.CurrentCulture;
        try
        {
            // The component writes CSS numbers using the current culture.
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            html = editor.SaveHtml();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        var blocks = editor.FlowDocument.Blocks;
        if (!blocks.OfType<Paragraph>().Any(paragraph => paragraph.HasListMarker))
            return html;

        // The RTF editor exports list paragraphs as ordinary HTML paragraphs.
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var body = document.DocumentNode.SelectSingleNode("/html/body");
        var nodes = body?.ChildNodes.Where(node => node.Name is "p" or "table").ToArray();
        var exportedBlocks = blocks.Where(block => block is Paragraph or Table).ToArray();
        if (body is null || nodes is null || nodes.Length != exportedBlocks.Length)
            return html;

        HtmlNode? list = null;
        for (var index = 0; index < nodes.Length; index++)
        {
            if (exportedBlocks[index] is not Paragraph { HasListMarker: true } paragraph)
            {
                list = null;
                continue;
            }

            var numbered = int.TryParse(paragraph.ListMarker.TrimEnd('.'), NumberStyles.None,
                CultureInfo.InvariantCulture, out var number);
            var listTag = numbered ? "ol" : "ul";
            var node = nodes[index];
            if (list?.Name != listTag)
            {
                list = document.CreateElement(listTag);
                body.InsertBefore(list, node);
            }

            var item = document.CreateElement("li");
            if (numbered)
                item.SetAttributeValue("value", number.ToString(CultureInfo.InvariantCulture));
            body.RemoveChild(node);
            item.AppendChild(node);
            list.AppendChild(item);
        }

        return document.DocumentNode.OuterHtml;
    }

    public static bool TryLoadHtml(RichTextBox editor, string html)
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            editor.LoadHtml(html);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    public static void ApplyFormat(RichTextBox editor, string action)
    {
        var document = editor.FlowDocument;
        switch (action)
        {
            case "ToggleBold":
                document.ApplyFormattingOrTypingFormat(Inline.FontWeightProperty, FontWeight.Bold);
                break;
            case "ToggleItalic":
                document.ApplyFormattingOrTypingFormat(Inline.FontStyleProperty, FontStyle.Italic);
                break;
            case "ToggleUnderline":
                document.ApplyFormattingOrTypingFormat(Inline.TextDecorationsProperty, TextDecorationLocation.Underline);
                break;
            case "ToggleStrikethrough":
                document.ApplyFormattingOrTypingFormat(Inline.TextDecorationsProperty, TextDecorationLocation.Strikethrough);
                break;
            case "ToggleBullets":
            case "ToggleNumbering":
                var paragraphs = GetEditingParagraphs(document);
                var numbered = action == "ToggleNumbering";
                var remove = paragraphs.Count > 0 && paragraphs.All(p => p.HasListMarker &&
                    (numbered ? p.ListMarker.EndsWith('.') : p.ListMarker == "•"));
                for (var index = 0; index < paragraphs.Count; index++)
                {
                    paragraphs[index].ListMarker = remove ? "" : numbered ? $"{index + 1}." : "•";
                    paragraphs[index].LeftIndent = remove ? 0 : 24;
                    paragraphs[index].FirstLineIndent = remove ? 0 : -20;
                }
                break;
        }
    }

    public static List<Paragraph> GetEditingParagraphs(FlowDocument document)
    {
        var paragraphs = document.GetSelectedParagraphs;
        if (paragraphs.Count == 0 && document.Selection.Length == 0)
        {
            var caret = document.Selection.Start;
            var paragraph = document.Blocks.OfType<Paragraph>()
                .FirstOrDefault(block => block.GetStartInDoc <= caret && caret <= block.GetEndInDoc)
                ?? document.Selection.GetStartPar();
            if (paragraph is not null)
                paragraphs.Add(paragraph);
        }

        return paragraphs;
    }

    public static async Task InsertLinkAsync(Window owner, RichTextBox editorControl)
    {
        var loc = LocalizationService.Instance;
        var document = editorControl.FlowDocument;
        var selection = document.Selection;
        var start = selection.Start;
        var length = selection.Length;
        var existingLink = length == 0 ? FindLinkAtCaret(document) : null;
        var label = new TextBox
        {
            Text = existingLink?.LinkDisplayText ?? selection.Text.Trim(),
            PlaceholderText = loc["LinkDisplayText"],
        };
        var address = new TextBox { Text = existingLink?.NavigateUri, PlaceholderText = loc["LinkAddress"] };
        var insert = new Button
        {
            Content = loc[existingLink is null ? "InsertLinkConfirm" : "Save"],
            IsDefault = true, IsEnabled = ParseLink(address.Text) is not null, Classes = { "primary" },
        };
        var cancel = new Button { Content = loc["Cancel"], IsCancel = true, Classes = { "secondary" } };
        var editor = new Window
        {
            Title = loc[existingLink is null ? "InsertLink" : "EditLink"],
            Classes = { "mailDialog" },
            Width = 430,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        editor.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 8,
            Children =
            {
                label,
                address,
                new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { cancel, insert },
                },
            },
        };

        address.TextChanged += (_, _) => insert.IsEnabled = ParseLink(address.Text) is not null;
        insert.Click += (_, _) => editor.Close(ParseLink(address.Text));
        cancel.Click += (_, _) => editor.Close();
        editor.Opened += (_, _) => address.Focus();
        if (await editor.ShowDialog<Uri?>(owner) is { } uri)
        {
            editorControl.Focus();
            document.Select(start, length);
            var display = label.Text?.Trim();
            var linkText = string.IsNullOrWhiteSpace(display) ? uri.AbsoluteUri : display;
            if (existingLink is null)
                InsertLink(document, new EditableHyperlink(linkText, uri.AbsoluteUri));
            else
                document.UpdateHyperlink(existingLink, linkText, uri.AbsoluteUri);
        }

        editorControl.Focus();
    }

    private static void InsertLink(FlowDocument document, EditableHyperlink link)
    {
        var selection = document.Selection;
        var paragraph = GetEditingParagraphs(document).FirstOrDefault();
        if (paragraph is null)
            return;

        // The component's link command cannot resolve a range at some paragraph boundaries.
        if (selection.Length == 0 && selection.Start == paragraph.GetEndInDoc)
        {
            paragraph.AddInline(link);
        }
        else if (selection.Start == paragraph.GetStartInDoc && selection.End <= paragraph.GetEndInDoc &&
            paragraph.GetInlines.All(inline => inline is EditableRun))
        {
            var remaining = selection.Length;
            foreach (var run in paragraph.GetInlines.Cast<EditableRun>())
            {
                if (remaining <= 0)
                    break;

                var consumed = Math.Min(remaining, run.InlineLength);
                run.Text = run.Text?[consumed..];
                remaining -= consumed;
            }

            paragraph.InsertInlineAt(0, link);
        }
        else
        {
            document.InsertHyperlinkAt(selection, link);
            return;
        }

        var end = selection.Start + link.LinkDisplayText.Length;
        document.SelectHeadless(end, 0);
        document.Select(end, 0);
    }

    private static EditableHyperlink? FindLinkAtCaret(FlowDocument document)
    {
        if (GetEditingParagraphs(document).FirstOrDefault() is not { } paragraph)
            return null;

        var position = paragraph.GetStartInDoc;
        foreach (var inline in paragraph.GetInlines)
        {
            var end = position + InlineLength(inline);
            if (document.Selection.Start >= position && document.Selection.Start < end)
                return inline as EditableHyperlink;
            position = end;
        }

        return null;
    }

    private static int InlineLength(IEditable inline) => inline switch
    {
        EditableRun run => run.InlineLength,
        EditableLineBreak lineBreak => lineBreak.InlineLength,
        EditableInlineUIContainer container => container.InlineLength,
        _ => 0,
    };

    private static Uri? ParseLink(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto"
            ? uri
            : null;

}
