using Avalonia.Controls;
using Avalonia.Interactivity;
using AvRichTextBox;
using Mail.App.Controls;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class SignatureEditorWindow : Window
{
    internal sealed record Result(string Text, string? Rtf);

    public SignatureEditorWindow()
    {
        InitializeComponent();
        Opened += (_, _) => Editor.Focus();
    }

    internal SignatureEditorWindow(AccountEditorViewModel account) : this()
    {
        Editor.ApplyBlackOnWhite();
        if (account.SignatureRtf is { Length: > 0 } rtf)
        {
            try
            {
                Editor.LoadRtf(rtf);
                return;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or IOException or InvalidOperationException)
            {
                // Older profiles also keep a plain-text copy.
            }
        }

        RichTextEditing.LoadPlainText(Editor, account.Signature);
    }

    private void OnFormatClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action })
            RichTextEditing.ApplyFormat(Editor, action);
    }

    private async void OnLinkClicked(object? sender, RoutedEventArgs e) =>
        await RichTextEditing.InsertLinkAsync(this, Editor);

    private void OnPreviewClicked(object? sender, RoutedEventArgs e)
    {
        var previewing = PreviewButton.IsChecked == true;
        Editor.IsReadOnly = previewing;
        FormatButtons.IsEnabled = !previewing;
        ClearButton.IsEnabled = !previewing;
    }

    private void OnClearClicked(object? sender, RoutedEventArgs e) =>
        RichTextEditing.LoadPlainText(Editor, string.Empty);

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        var text = RichTextEditing.ReadText(Editor);
        Close(string.IsNullOrWhiteSpace(text) ? new Result(string.Empty, null) : new Result(text, Editor.SaveRtf()));
    }
}
