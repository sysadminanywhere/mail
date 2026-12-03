using Avalonia.Controls;
using Avalonia.Interactivity;
using Mail.App.Services;

namespace Mail.App.Views;

public partial class MailChoiceWindow : Window
{
    private sealed record Choice(string Label, object? Value);

    public MailChoiceWindow() => InitializeComponent();

    public static async Task<T?> SelectAsync<T>(string title, string action, IEnumerable<T> items, Func<T, string> label)
    {
        var window = new MailChoiceWindow { Title = title };
        window.Options.ItemsSource = items.Select(item => new Choice(label(item), item)).ToArray();
        window.Options.SelectedIndex = 0;
        window.AcceptButton.Content = action;
        return await window.ShowDialog<object?>(DesktopDialogs.Owner) is T choice ? choice : default;
    }

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        if (Options.SelectedItem is Choice choice)
            Close(choice.Value);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
