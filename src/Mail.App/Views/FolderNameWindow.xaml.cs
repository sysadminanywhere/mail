using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace Mail.App.Views;

public partial class FolderNameWindow : FluentWindow
{
    public FolderNameWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            FolderNameInput.Focus();
            FolderNameInput.SelectAll();
        };
    }

    public static string? Prompt(string title, string action, string initialName = "")
    {
        var window = new FolderNameWindow { Owner = Application.Current.MainWindow, Title = title };
        window.AcceptButton.Content = action;
        window.FolderNameInput.Text = initialName;
        return window.ShowDialog() == true ? window.FolderNameInput.Text.Trim() : null;
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        if (AcceptButton is not null)
        {
            AcceptButton.IsEnabled = !string.IsNullOrWhiteSpace(FolderNameInput.Text);
        }
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
