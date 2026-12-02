using System.Reflection;
using System.Windows;
using Mail.App.ViewModels;
using Wpf.Ui.Controls;

namespace Mail.App.Views;

public partial class SettingsWindow : FluentWindow
{
    public static string AppVersion { get; } = typeof(SettingsWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
        .InformationalVersion.Split('+', 2)[0];

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
