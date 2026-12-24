using Avalonia;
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
        RestoreWindowLayout();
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
        Closing += (_, _) => SaveWindowLayout();
        Opened += async (_, _) =>
        {
            EnsureWindowVisible();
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
            if (!viewModel.NotificationsEnabled)
                return;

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

    private void RestoreWindowLayout()
    {
        var settings = AppSettings.Current;
        if (WindowLayout.TryGetWindowSize(settings.WindowWidth, settings.WindowHeight, MinWidth, MinHeight,
                out var width, out var height))
        {
            Width = width;
            Height = height;
        }

        if (settings.WindowLeft is int left && settings.WindowTop is int top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(left, top);
        }

        var folderWidth = WindowLayout.NormalizeFolderPaneWidth(settings.FolderPaneWidth);
        if (folderWidth > 0)
            MailContentGrid.ColumnDefinitions[0].Width = new GridLength(folderWidth, GridUnitType.Pixel);
        var messageWidth = WindowLayout.NormalizeMessagePaneWidth(settings.MessagePaneWidth);
        if (messageWidth > 0)
            MailContentGrid.ColumnDefinitions[2].Width = new GridLength(messageWidth, GridUnitType.Pixel);
        if (settings.WindowMaximized)
            WindowState = WindowState.Maximized;
    }

    private void EnsureWindowVisible()
    {
        if (WindowState != WindowState.Normal)
            return;

        IReadOnlyList<PixelRect> workingAreas;
        try
        {
            workingAreas = Screens.All.Select(screen => screen.WorkingArea).ToArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return;
        }

        var size = new PixelSize(Math.Max(1, (int)Math.Round(Bounds.Width)), Math.Max(1, (int)Math.Round(Bounds.Height)));
        if (workingAreas.Count == 0 || WindowLayout.IsPositionVisible(Position, size, workingAreas))
            return;

        var area = (Screens.Primary ?? Screens.All[0]).WorkingArea;
        Position = new PixelPoint(
            area.X + Math.Max(0, (area.Width - size.Width) / 2),
            area.Y + Math.Max(0, (area.Height - size.Height) / 2));
    }

    private void SaveWindowLayout()
    {
        var settings = AppSettings.Current;
        if (WindowState == WindowState.Normal)
        {
            var width = Bounds.Width;
            var height = Bounds.Height;
            if (width >= MinWidth && height >= MinHeight)
            {
                settings.WindowWidth = width;
                settings.WindowHeight = height;
            }

            settings.WindowLeft = Position.X;
            settings.WindowTop = Position.Y;
        }

        settings.WindowMaximized = WindowState == WindowState.Maximized;
        var folderWidth = WindowLayout.NormalizeFolderPaneWidth(MailContentGrid.ColumnDefinitions[0].ActualWidth);
        if (folderWidth > 0)
            settings.FolderPaneWidth = folderWidth;
        var messageWidth = WindowLayout.NormalizeMessagePaneWidth(MailContentGrid.ColumnDefinitions[2].ActualWidth);
        if (messageWidth > 0)
            settings.MessagePaneWidth = messageWidth;
        AppSettings.Save();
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

    private async void OnShowRemoteImages(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            await viewModel.ShowRemoteImagesCommand.ExecuteAsync(null);
    }

    private async void OnAlwaysShowRemoteImages(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            await viewModel.AlwaysShowRemoteImagesCommand.ExecuteAsync(null);
    }

    private void OnBlockRemoteImageSender(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.BlockRemoteImageSenderCommand.Execute(null);
    }

    private bool _shortcutsOpen;

    private async void OnOpenShortcuts(object? sender, RoutedEventArgs e) => await ShowShortcutsAsync();

    private async Task ShowShortcutsAsync()
    {
        if (_shortcutsOpen)
            return;

        _shortcutsOpen = true;
        try
        {
            await new ShortcutsWindow().ShowDialog(this);
        }
        finally
        {
            _shortcutsOpen = false;
        }
    }
}
