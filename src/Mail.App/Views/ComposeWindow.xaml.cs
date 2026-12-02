using System.ComponentModel;
using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using Mail.App.Localization;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class ComposeWindow : Wpf.Ui.Controls.FluentWindow
{
    private bool _closeRequested;
    private bool _updatingBody;
    private bool _bodyEdited;
    private bool _savingOnClose;

    public ComposeWindow(ComposeViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        var editorBody = new TextRange(BodyEditor.Document.ContentStart, BodyEditor.Document.ContentEnd);
        editorBody.Text = viewModel.Body;
        if (viewModel.DraftRichText is { } richText)
        {
            try
            {
                using var buffer = new MemoryStream(Convert.FromBase64String(richText));
                editorBody.Load(buffer, DataFormats.Rtf);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or IOException)
            {
                editorBody.Text = viewModel.Body;
            }
        }

        BodyEditor.TextChanged += (_, _) =>
        {
            if (!_updatingBody)
            {
                _bodyEdited = true;
                viewModel.Body = ReadBody();
            }
        };
        DataObject.AddPastingHandler(BodyEditor, OnPasting);
        viewModel.ReadFormatting = ReadFormatting;
        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.RequestClose += OnRequestClose;
        var initialFields = (viewModel.To, viewModel.Cc, viewModel.Bcc, viewModel.Subject);
        var initialAttachments = viewModel.Attachments.Select(item => item.FilePath).ToArray();
        Closing += (_, args) =>
        {
            if (_closeRequested)
            {
                return;
            }

            args.Cancel = viewModel.IsBusy || _savingOnClose;
            if (args.Cancel || !_bodyEdited &&
                initialFields == (viewModel.To, viewModel.Cc, viewModel.Bcc, viewModel.Subject) &&
                initialAttachments.SequenceEqual(viewModel.Attachments.Select(item => item.FilePath)))
            {
                return;
            }

            var loc = LocalizationService.Instance;
            var answer = MessageBox.Show(this, loc["UnsavedMessagePrompt"], loc["SaveDraft"],
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            args.Cancel = answer != MessageBoxResult.No;
            if (answer == MessageBoxResult.Yes)
            {
                _savingOnClose = true;
                Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await viewModel.SaveDraftCommand.ExecuteAsync(null);
                    }
                    finally
                    {
                        _savingOnClose = false;
                    }
                });
            }
        };
        Closed += (_, _) =>
        {
            viewModel.ReadFormatting = null;
            viewModel.PropertyChanged -= OnViewModelChanged;
            viewModel.RequestClose -= OnRequestClose;
        };
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e) => Close();

    private TextRange BodyRange => new(BodyEditor.Document.ContentStart, BodyEditor.Document.ContentEnd);

    private string ReadBody()
    {
        var text = BodyRange.Text.ReplaceLineEndings("\n");
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ComposeViewModel.Body) || sender is not ComposeViewModel viewModel)
        {
            return;
        }

        var previous = ReadBody();
        var next = viewModel.Body.ReplaceLineEndings("\n");
        if (previous == next)
        {
            return;
        }

        // Account changes replace the signature while leaving the surrounding document intact.
        var prefix = 0;
        while (prefix < Math.Min(previous.Length, next.Length) && previous[prefix] == next[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < Math.Min(previous.Length, next.Length) - prefix &&
               previous[^(suffix + 1)] == next[^(suffix + 1)])
        {
            suffix++;
        }

        _updatingBody = true;
        try
        {
            var start = FindTextPosition(prefix);
            var end = previous.Length == prefix + suffix ? start : FindTextPosition(previous.Length - suffix);
            new TextRange(start, end).Text = next[prefix..(next.Length - suffix)];
        }
        finally
        {
            _updatingBody = false;
        }
    }

    private TextPointer FindTextPosition(int length)
    {
        var start = BodyEditor.Document.ContentStart;
        var end = BodyEditor.Document.ContentEnd;
        var low = 0;
        var high = start.GetOffsetToPosition(end);
        while (low < high)
        {
            var middle = (low + high) / 2;
            var position = start.GetPositionAtOffset(middle)!;
            var text = new TextRange(start, position).Text.ReplaceLineEndings("\n");
            if (text.Length < length)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        var result = start.GetPositionAtOffset(low)!;
        return result.GetInsertionPosition(LogicalDirection.Forward);
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs args)
    {
        if (args.SourceDataObject.GetDataPresent(DataFormats.UnicodeText))
        {
            args.FormatToApply = DataFormats.UnicodeText;
        }
        else
        {
            args.CancelCommand();
        }
    }

    private (string? Html, string? RichText) ReadFormatting()
    {
        if (string.IsNullOrEmpty(ReadBody()))
        {
            return (null, null);
        }

        using var buffer = new MemoryStream();
        BodyRange.Save(buffer, DataFormats.Rtf);
        var html = new StringBuilder("<!doctype html><html><body>");
        AppendBlocks(html, BodyEditor.Document.Blocks);
        html.Append("</body></html>");
        return (html.ToString(), Convert.ToBase64String(buffer.ToArray()));
    }

    private static void AppendBlocks(StringBuilder html, BlockCollection blocks)
    {
        foreach (var block in blocks)
        {
            if (block is Paragraph paragraph)
            {
                html.Append("<p style=\"margin:0;white-space:pre-wrap\">");
                if (new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text.Length == 0)
                {
                    html.Append("<br>");
                }
                else
                {
                    AppendInlines(html, paragraph.Inlines);
                }
                html.Append("</p>");
            }
            else if (block is List list)
            {
                var tag = list.MarkerStyle == TextMarkerStyle.Decimal ? "ol" : "ul";
                html.Append('<').Append(tag).Append('>');
                foreach (var item in list.ListItems)
                {
                    html.Append("<li>");
                    AppendBlocks(html, item.Blocks);
                    html.Append("</li>");
                }

                html.Append("</").Append(tag).Append('>');
            }
            else if (block is Section section)
            {
                AppendBlocks(html, section.Blocks);
            }
        }
    }

    private static void AppendInlines(StringBuilder html, InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run)
            {
                var bold = run.FontWeight >= FontWeights.Bold;
                var italic = run.FontStyle == FontStyles.Italic || run.FontStyle == FontStyles.Oblique;
                var underline = run.TextDecorations.Any(decoration => decoration.Location == TextDecorationLocation.Underline);
                if (bold) html.Append("<strong>");
                if (italic) html.Append("<em>");
                if (underline) html.Append("<u>");
                html.Append(WebUtility.HtmlEncode(run.Text).ReplaceLineEndings("<br>"));
                if (underline) html.Append("</u>");
                if (italic) html.Append("</em>");
                if (bold) html.Append("</strong>");
            }
            else if (inline is Span span)
            {
                AppendInlines(html, span.Inlines);
            }
            else if (inline is LineBreak)
            {
                html.Append("<br>");
            }
        }
    }

    private void OnRequestClose(object? sender, bool result)
    {
        _closeRequested = true;
        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }
}
