using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Interactivity;
using Mail.App.Localization;
using Mail.App.ViewModels;

namespace Mail.App.Views;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    public MainWindow(MainViewModel viewModel, UpdateViewModel? updates = null) : this()
    {
        DataContext = viewModel;
        var notifications = new WindowNotificationManager(this) { Position = NotificationPosition.BottomRight };
        var loc = LocalizationService.Instance;
        void UpdateTitle()
        {
            var title = loc["AppTitle"];
            Title = viewModel.UnreadInboxCount > 0 ? $"({viewModel.UnreadInboxCount}) {title}" : title;
        }

        viewModel.NewMailReceived += OnNewMail;
        viewModel.PropertyChanged += OnViewModelChanged;
        loc.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) =>
        {
            viewModel.NewMailReceived -= OnNewMail;
            viewModel.PropertyChanged -= OnViewModelChanged;
            loc.LanguageChanged -= OnLanguageChanged;
        };
        Opened += async (_, _) => await viewModel.InitializeAsync();
        if (updates is not null)
        {
            Opened += async (_, _) =>
            {
                if (await updates.CheckOnStartupAsync() is { } update && IsVisible)
                    ShowUpdateNotification(update.Version.DisplayName);
            };
        }
        UpdateTitle();

        void OnLanguageChanged(object? sender, EventArgs args) => UpdateTitle();
        void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainViewModel.UnreadInboxCount))
                UpdateTitle();
        }

        void OnNewMail(object? sender, int count) =>
            notifications.Show(new Notification(loc["AppTitle"], loc.Format("NewMailNotification", count)));
    }

    private void ShowUpdateNotification(string version)
    {
        UpdateNotificationText.Text = LocalizationService.Instance.Format("UpdatesAvailable", version);
        UpdateNotification.IsVisible = true;
    }

    private void OnCloseUpdateNotification(object? sender, RoutedEventArgs e) =>
        UpdateNotification.IsVisible = false;

    private async void OnOpenUpdateSettings(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        UpdateNotification.IsVisible = false;
        await viewModel.OpenUpdateSettingsAsync();
    }
}
