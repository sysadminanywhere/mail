using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mail.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(MainViewModel viewModel, bool showUpdates = false) : this()
    {
        DataContext = viewModel;
        UpdatesPanel.DataContext = App.Services.GetRequiredService<UpdateViewModel>();
        if (showUpdates)
        {
            Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                UpdatesPanel.BringIntoView();
                CheckUpdatesButton.Focus();
            }, DispatcherPriority.Background);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
