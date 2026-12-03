using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class SettingsWindow : Window
{
    public static string AppVersion { get; } = typeof(SettingsWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
        .InformationalVersion.Split('+', 2)[0];

    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(MainViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
