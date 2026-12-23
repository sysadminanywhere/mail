using System.ComponentModel;
using System.Globalization;
using System.Text;
using AvRichTextBox;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using Mail.App.Controls;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class ComposeWindow : Window
{
    private readonly ComposeViewModel _viewModel = null!;
    private string _initialBodyRtf = string.Empty;
    private bool _waitingForInitialAccount;
    private bool _canClose;
    private bool _prompting;

    public ComposeWindow() => InitializeComponent();

    public ComposeWindow(ComposeViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        BodyEditor.ApplyBlackOnWhite();
        LoadBody(viewModel);
        BodyEditor.FlowDocument.SelectionChanged += OnEditorSelectionChanged;
        BodyEditor.AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        RefreshFormatting();
        _initialBodyRtf = BodyEditor.SaveRtf();
        _waitingForInitialAccount = viewModel.SelectedAccount is null;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnAttachmentDragOver, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, OnAttachmentDrop, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            // The editor resolves its default font when attached to the window.
            _initialBodyRtf = BodyEditor.SaveRtf();
            if (string.IsNullOrWhiteSpace(viewModel.To))
                ToInput.Focus();
            else
                BodyEditor.Focus();
        };
        var initial = Snapshot();
        var last = initial;
        string? savedRtf = null;
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += async (_, _) =>
        {
            if (_prompting || viewModel.IsBusy || _canClose)
                return;

            var current = Snapshot();
            var rtf = BodyEditor.SaveRtf();
            if (current == last && rtf == (savedRtf ?? _initialBodyRtf))
                return;

            if (await viewModel.AutoSaveAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(rtf))))
            {
                last = current;
                savedRtf = rtf;
            }
        };
        Opened += (_, _) => timer.Start();
        viewModel.ReadBody = GetBody;
        viewModel.ReadHtml = () => RichTextEditing.ExportHtml(BodyEditor);
        viewModel.ReadRichText = () => Convert.ToBase64String(Encoding.UTF8.GetBytes(BodyEditor.SaveRtf()));
        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.RequestClose += OnRequestClose;
        Closing += async (_, args) =>
        {
            if (_canClose)
                return;

            args.Cancel = viewModel.IsBusy || _prompting || initial != Snapshot() ||
                _initialBodyRtf != BodyEditor.SaveRtf();
            if (!args.Cancel && viewModel.HasAutoSave)
            {
                args.Cancel = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                {
                    if (await viewModel.DiscardChangesAsync())
                        OnRequestClose(this, false);
                });
                return;
            }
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
                        if (await viewModel.DiscardChangesAsync())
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
            timer.Stop();
            BodyEditor.FlowDocument.SelectionChanged -= OnEditorSelectionChanged;
            viewModel.RequestClose -= OnRequestClose;
            viewModel.PropertyChanged -= OnViewModelChanged;
            viewModel.ReadBody = null;
            viewModel.ReadHtml = null;
            viewModel.ReadRichText = null;
        };
    }

    private (string, string, string, string, string) Snapshot() =>
        (_viewModel.To, _viewModel.Cc, _viewModel.Bcc, _viewModel.Subject,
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

    private async void OnInsertLink(object? sender, RoutedEventArgs e) =>
        await RichTextEditing.InsertLinkAsync(this, BodyEditor);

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

        if (!string.IsNullOrWhiteSpace(viewModel.InitialHtml) &&
            RichTextEditing.TryLoadHtml(BodyEditor, viewModel.InitialHtml))
        {
            return;
        }

        if (viewModel.AutomaticSignature is { } signature)
        {
            LoadPlainText(viewModel.Body.Remove(signature.Start, signature.Text.Length));
            ApplyAutomaticSignature(initial: true);
            return;
        }

        LoadPlainText(viewModel.Body);
    }

    private void LoadPlainText(string text) => RichTextEditing.LoadPlainText(BodyEditor, text);

    private string GetBody() => RichTextEditing.ReadText(BodyEditor);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ComposeViewModel.IsBusy))
            BodyEditor.IsReadOnly = _viewModel.IsBusy;
        if (args.PropertyName == nameof(ComposeViewModel.AutomaticSignature))
        {
            var initializingBody = _waitingForInitialAccount && _initialBodyRtf == BodyEditor.SaveRtf();
            _waitingForInitialAccount = false;
            ApplyAutomaticSignature();
            if (initializingBody)
                _initialBodyRtf = BodyEditor.SaveRtf();
        }
    }

    private void ApplyAutomaticSignature(bool initial = false)
    {
        if (_viewModel.AutomaticSignature is not { } signature ||
            (signature.PreviousLength == 0 && signature.Text.Length == 0))
            return;

        var body = TryBuildSignatureBody(signature.Start, signature.PreviousLength, signature.Text, signature.Rtf);
        if (body is null && signature.Rtf is not null)
            body = TryBuildSignatureBody(signature.Start, signature.PreviousLength, signature.Text, null);

        if (body is not null)
            BodyEditor.LoadRtf(body);
        else if (initial)
            LoadPlainText(_viewModel.Body);
        else
            _viewModel.KeepEditedSignature();
    }

    private string? TryBuildSignatureBody(int start, int previousLength, string text, string? formattedSignature)
    {
        try
        {
            var document = new FlowDocument();
            document.LoadRtfHeadless(BodyEditor.SaveRtf());
            var position = 0;
            var first = -1;
            var last = -1;
            for (var index = 0; index < document.Blocks.Count; index++)
            {
                position += document.Blocks[index].Text.ReplaceLineEndings("\n").Length;
                if (position - 1 == start)
                    first = index;
                if (position - 1 == start + previousLength)
                    last = index;
            }

            // The automatic signature begins at the end of the preceding paragraph.
            if (first < 0 || last < first)
                return null;

            for (var index = last; index > first; index--)
                document.RemoveBlockAt(index);

            if (text.Length > 0)
            {
                var replacement = new FlowDocument();
                if (string.IsNullOrEmpty(formattedSignature))
                    replacement.LoadRtfHeadless(RichTextEditing.EncodePlainText(text[1..]));
                else
                {
                    replacement.LoadRtfHeadless(formattedSignature);
                    var separator = new FlowDocument();
                    separator.LoadRtfHeadless(RichTextEditing.EncodePlainText("\n-- "));
                    foreach (var block in separator.Blocks)
                        document.InsertBlockAt(++first, block);
                }

                foreach (var block in replacement.Blocks)
                    document.InsertBlockAt(++first, block);
            }
            return RichTextEditing.ReadText(document) == _viewModel.Body ? document.SaveRtfHeadless() : null;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private void OnFormatClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action })
            ApplyEditorFormat(action);
    }

    private void ApplyEditorFormat(string action)
    {
        RichTextEditing.ApplyFormat(BodyEditor, action);
        BodyEditor.Focus();
        RefreshFormatting();
    }

    private void OnAlignmentClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<TextAlignment>(tag, out var alignment))
            return;

        foreach (var paragraph in RichTextEditing.GetEditingParagraphs(BodyEditor.FlowDocument))
            paragraph.TextAlignment = alignment;

        BodyEditor.Focus();
    }

    private void OnFontSizeClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Header: string value } ||
            !int.TryParse(value, CultureInfo.InvariantCulture, out var points))
            return;

        BodyEditor.FlowDocument.ApplyFormattingOrTypingFormat(Inline.FontSizeProperty, points * 96d / 72d);
        BodyEditor.Focus();
        RefreshFormatting();
    }

    private async void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        var shortcutModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (_viewModel.IsBusy || e.KeyModifiers != shortcutModifier)
            return;

        if (e.Key == Key.K)
        {
            e.Handled = true;
            await RichTextEditing.InsertLinkAsync(this, BodyEditor);
            return;
        }

        var action = e.Key switch
        {
            Key.B => "ToggleBold",
            Key.I => "ToggleItalic",
            Key.U => "ToggleUnderline",
            _ => null,
        };
        if (action is null)
            return;

        e.Handled = true;
        ApplyEditorFormat(action);
    }

    private void OnEditorSelectionChanged(AvRichTextBox.TextRange selection) => RefreshFormatting();

    private void RefreshFormatting()
    {
        var document = BodyEditor.FlowDocument;
        object? Format(AvaloniaProperty property) => document.Selection.Length == 0
            ? document.GetCaretFormat(property)
            : document.Selection.GetFormatting(property);

        var decorations = Format(Inline.TextDecorationsProperty);
        BoldButton.Classes.Set("active", Format(Inline.FontWeightProperty) is FontWeight.Bold);
        ItalicButton.Classes.Set("active", Format(Inline.FontStyleProperty) is FontStyle.Italic);
        UnderlineButton.Classes.Set("active", HasDecoration(decorations, TextDecorationLocation.Underline));
        StrikeButton.Classes.Set("active", HasDecoration(decorations, TextDecorationLocation.Strikethrough));
        SizeLabel.Text = Format(Inline.FontSizeProperty) is double size
            ? Math.Round(size * 72 / 96).ToString(CultureInfo.CurrentCulture)
            : "11";
    }

    private static bool HasDecoration(object? decorations, TextDecorationLocation location) =>
        decorations is TextDecorationLocation pending && pending == location ||
        decorations is TextDecorationCollection collection && collection.Any(item => item.Location == location);
}
