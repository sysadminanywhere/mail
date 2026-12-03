using Avalonia.Controls;
using Avalonia.Interactivity;
using Mail.App.Services;

namespace Mail.App.Views;

public partial class FolderNameWindow : Window
{
    public FolderNameWindow() => InitializeComponent();

    public static Task<string?> PromptAsync(string title, string action, string initialName = "")
    {
        var window = new FolderNameWindow { Title = title };
        window.FolderNameInput.Text = initialName;
        window.AcceptButton.Content = action;
        window.OnNameChanged(window.FolderNameInput, null!);
        window.Opened += (_, _) => window.FolderNameInput.Focus();
        return window.ShowDialog<string?>(DesktopDialogs.Owner);
    }

    private void OnNameChanged(object? sender, TextChangedEventArgs e) =>
        AcceptButton.IsEnabled = !string.IsNullOrWhiteSpace(FolderNameInput.Text);

    private void OnAccept(object? sender, RoutedEventArgs e) => Close(FolderNameInput.Text?.Trim());
    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
