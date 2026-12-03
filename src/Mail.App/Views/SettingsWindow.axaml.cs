using Avalonia.Controls;
using Avalonia.Interactivity;
using Mail.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(MainViewModel viewModel) : this()
    {
        DataContext = viewModel;
        UpdatesPanel.DataContext = App.Services.GetRequiredService<UpdateViewModel>();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
