using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Mail.App.Views;

public partial class MainWindow : Window
{
    private void OnConversationMessageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel && e.AddedItems.Count == 1 &&
            e.AddedItems[0] is MessageListItem message)
            viewModel.SelectConversationMessage(message);
    }

    public MainWindow()
    {
        InitializeComponent();
        ConfigureMessageInput();
    }

    public MainWindow(MainViewModel viewModel, UpdateViewModel? updates = null,
        ILogger<MainWindow>? logger = null) : this()
    {
        DataContext = viewModel;
        var notifications = new WindowNotificationManager(this) { Position = NotificationPosition.BottomRight };
        var loc = LocalizationService.Instance;
        var closed = false;
        void UpdateTitle()
        {
            var title = loc["AppTitle"];
            Title = viewModel.UnreadInboxCount > 0 ? $"({viewModel.UnreadInboxCount}) {title}" : title;
        }

        viewModel.NewMailReceived += OnNewMail;
        viewModel.PrintRequested += OnPrintRequested;
        viewModel.PropertyChanged += OnViewModelChanged;
        loc.LanguageChanged += OnLanguageChanged;
        if (OperatingSystem.IsWindows())
            Win32Properties.AddWndProcHookCallback(this, OnWindowMessage);
        Closed += (_, _) =>
        {
            closed = true;
            if (OperatingSystem.IsWindows())
                Win32Properties.RemoveWndProcHookCallback(this, OnWindowMessage);
            viewModel.NewMailReceived -= OnNewMail;
            viewModel.PrintRequested -= OnPrintRequested;
            viewModel.PropertyChanged -= OnViewModelChanged;
            loc.LanguageChanged -= OnLanguageChanged;
        };
        Opened += async (_, _) =>
        {
            UpdateTaskbarBadge();
            await viewModel.InitializeAsync();
        };
        if (updates is not null)
        {
            Opened += async (_, _) =>
            {
                if (await updates.CheckOnStartupAsync() is { } update && IsVisible)
                    ShowUpdateNotification(update.Version.DisplayName);
            };
        }
        UpdateTitle();

        void OnLanguageChanged(object? sender, EventArgs args)
        {
            UpdateTitle();
            UpdateTaskbarBadge();
        }

        void OnPrintRequested(object? sender, EventArgs args) => MessageHtmlView.Print();

        void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainViewModel.UnreadInboxCount))
                OnLanguageChanged(sender, EventArgs.Empty);
        }

        nint OnWindowMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
        {
            if (OperatingSystem.IsWindows() && message == WindowsMailIndicators.TaskbarButtonCreated)
                Dispatcher.UIThread.Post(UpdateTaskbarBadge);
            return 0;
        }

        void UpdateTaskbarBadge()
        {
            if (!OperatingSystem.IsWindows() || closed || TryGetPlatformHandle() is not { Handle: var window })
                return;

            var count = viewModel.UnreadInboxCount;
            try
            {
                WindowsMailIndicators.SetUnreadCount(window, count, loc.Format("UnreadInboxBadge", count));
            }
            catch (Exception ex) when (ex is COMException or Win32Exception or InvalidCastException)
            {
                logger?.LogWarning(ex, "Could not update the Windows taskbar badge");
            }
        }

        async void OnNewMail(object? sender, int count)
        {
            var title = loc["NewMailNotificationTitle"];
            var message = loc.Format("NewMailNotification", count);
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    await WindowsMailIndicators.ShowNewMailAsync(title, message);
                    return;
                }
                catch (Exception ex) when (ex is COMException or Win32Exception or InvalidCastException)
                {
                    logger?.LogWarning(ex, "Could not show a Windows new mail notification");
                }
            }

            if (!closed)
                notifications.Show(new Notification(title, message));
        }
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
