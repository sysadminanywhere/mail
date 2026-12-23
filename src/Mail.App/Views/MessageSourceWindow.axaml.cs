using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Mail.App.Views;

public partial class MessageSourceWindow : Window
{
    public MessageSourceWindow() => InitializeComponent();

    public MessageSourceWindow(string title, string headers, string source) : this()
    {
        Title = title;
        HeadersText.Text = headers;
        SourceText.Text = source;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
