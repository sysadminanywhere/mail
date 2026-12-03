using System.ComponentModel;
using System.Globalization;
using System.Text;
using AvRichTextBox;
using Avalonia;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Media;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class ComposeWindow : Window
{
    private readonly ComposeViewModel _viewModel = null!;
    private bool _canClose;
    private bool _prompting;

    public ComposeWindow() => InitializeComponent();

    public ComposeWindow(ComposeViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        BodyEditor.ApplyBlackOnWhite();
        LoadBody(viewModel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnAttachmentDragOver, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, OnAttachmentDrop, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(viewModel.To))
                ToInput.Focus();
            else
                BodyEditor.Focus();
        };
        var initial = Snapshot();
        viewModel.ReadBody = GetBody;
        viewModel.ReadFormatting = () => (BodyEditor.SaveHtml(), Convert.ToBase64String(Encoding.UTF8.GetBytes(BodyEditor.SaveRtf())));
        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.RequestClose += OnRequestClose;
        Closing += async (_, args) =>
        {
            if (_canClose)
                return;

            args.Cancel = viewModel.IsBusy || _prompting || initial != Snapshot();
            if (!args.Cancel || viewModel.IsBusy || _prompting)
                return;

            _prompting = true;
            try
            {
                var loc = LocalizationService.Instance;
                switch (await DesktopDialogs.PickActionAsync(this, loc["UnsavedMessagePrompt"], loc["SaveDraft"], "SaveDraft", "DiscardDraft", "Cancel"))
                {
                    case "SaveDraft":
                        await viewModel.SaveDraftCommand.ExecuteAsync(null);
                        break;
                    case "DiscardDraft":
                        OnRequestClose(this, false);
                        break;
                }
            }
            finally
            {
                _prompting = false;
            }
        };
        Closed += (_, _) =>
        {
            viewModel.RequestClose -= OnRequestClose;
            viewModel.PropertyChanged -= OnViewModelChanged;
            viewModel.ReadBody = null;
            viewModel.ReadFormatting = null;
        };
    }

    private (string, string, string, string, string, string) Snapshot() =>
        (_viewModel.To, _viewModel.Cc, _viewModel.Bcc, _viewModel.Subject, BodyEditor.SaveRtf(),
            string.Join('\n', _viewModel.Attachments.Select(item => item.FilePath)));

    private void OnRequestClose(object? sender, bool result)
    {
        _canClose = true;
        Close();
    }

    private void OnShowCc(object? sender, RoutedEventArgs e)
    {
        _viewModel.IsCcVisible = true;
        CcInput.Focus();
    }

    private void OnShowBcc(object? sender, RoutedEventArgs e)
    {
        _viewModel.IsBccVisible = true;
        BccInput.Focus();
    }

    private void OnAttachmentDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
            return;

        e.DragEffects = _viewModel.IsBusy ? DragDropEffects.None : e.DragEffects & DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnAttachmentDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is not { } items)
            return;

        _viewModel.AddAttachments(items.OfType<IStorageFile>().Select(file => file.TryGetLocalPath()).OfType<string>());
        e.Handled = true;
    }

    private async void OnInsertLink(object? sender, RoutedEventArgs e)
    {
        var loc = LocalizationService.Instance;
        var document = BodyEditor.FlowDocument;
        var selection = document.Selection;
        var start = selection.Start;
        var length = selection.Length;
        var label = new TextBox
        {
            Text = selection.Text.Trim(),
            PlaceholderText = loc["LinkDisplayText"],
        };
        var address = new TextBox { PlaceholderText = loc["LinkAddress"] };
        var insert = new Button { Content = loc["InsertLinkConfirm"], IsDefault = true, IsEnabled = false, Classes = { "primary" } };
        var cancel = new Button { Content = loc["Cancel"], IsCancel = true, Classes = { "secondary" } };
        var editor = new Window
        {
            Title = loc["InsertLink"],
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
        if (await editor.ShowDialog<Uri?>(this) is { } uri)
        {
            document.SelectHeadless(start, length);
            var display = label.Text?.Trim();
            document.InsertHyperlinkAt(document.Selection, new EditableHyperlink(
                string.IsNullOrWhiteSpace(display) ? uri.AbsoluteUri : display, uri.AbsoluteUri));
            BodyEditor.Focus();
        }
    }

    private static Uri? ParseLink(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto"
            ? uri
            : null;

    private void LoadBody(ComposeViewModel viewModel)
    {
        if (viewModel.DraftRichText is { } stored)
        {
            try
            {
                BodyEditor.LoadRtf(Encoding.UTF8.GetString(Convert.FromBase64String(stored)));
                return;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or IOException)
            {
                // Older drafts also contain a plain-text copy.
            }
        }

        LoadPlainText(viewModel.Body);
    }

    private void LoadPlainText(string text)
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

        BodyEditor.LoadRtf(rtf.Append('}').ToString());
    }

    private string GetBody()
    {
        var text = BodyEditor.FlowDocument.Text.ReplaceLineEndings("\n");
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ComposeViewModel.IsBusy))
            BodyEditor.IsReadOnly = _viewModel.IsBusy;
        if (args.PropertyName != nameof(ComposeViewModel.Body))
            return;

        var oldText = GetBody();
        var newText = _viewModel.Body;
        if (oldText == newText)
            return;

        var prefix = 0;
        var suffix = 0;
        while (prefix < Math.Min(oldText.Length, newText.Length) && oldText[prefix] == newText[prefix])
            prefix++;
        while (prefix + suffix < Math.Min(oldText.Length, newText.Length) && oldText[^(suffix + 1)] == newText[^(suffix + 1)])
            suffix++;

        var document = BodyEditor.FlowDocument;
        var position = oldText[..prefix].ReplaceLineEndings("\r\n").Length;
        var removed = oldText[prefix..(oldText.Length - suffix)].ReplaceLineEndings("\r\n").Length;
        document.SelectHeadless(position, removed);
        if (!document.ReplaceSelectionWithText(newText[prefix..(newText.Length - suffix)].ReplaceLineEndings("\r\n")))
            LoadPlainText(newText);
    }

    private void OnFormatClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action })
            return;

        var document = BodyEditor.FlowDocument;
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
            case "ToggleBullets":
            case "ToggleNumbering":
                var paragraphs = document.GetSelectedParagraphs;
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
}
