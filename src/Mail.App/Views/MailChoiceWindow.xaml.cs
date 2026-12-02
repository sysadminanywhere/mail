using System.Windows;
using Wpf.Ui.Controls;

namespace Mail.App.Views;

public partial class MailChoiceWindow : FluentWindow
{
    private sealed record Choice(string Label, object Value);

    public MailChoiceWindow()
    {
        InitializeComponent();
    }

    public static T? Select<T>(string title, string action, IEnumerable<T> items, Func<T, string> label)
        where T : class
    {
        var window = new MailChoiceWindow { Owner = Application.Current.MainWindow, Title = title };
        window.Options.ItemsSource = items.Select(item => new Choice(label(item), item)).ToArray();
        window.AcceptButton.Content = action;
        return window.ShowDialog() == true && window.Options.SelectedItem is Choice choice
            ? (T)choice.Value
            : null;
    }

    private void OnAccept(object sender, RoutedEventArgs e)
    {
        if (Options.SelectedItem is not null)
        {
            DialogResult = true;
        }
    }
}
