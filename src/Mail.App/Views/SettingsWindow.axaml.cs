using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mail.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.App.Views;

public partial class SettingsWindow : Window
{
    private readonly Border[] _pages;

    public SettingsWindow()
    {
        InitializeComponent();
        _pages = [PageAccounts, PageAppearance, PageInterface, PageImages, PageDiagnostics];
        tabNav.SelectionChanged += OnNavSelectionChanged;
        ShowPage(tabNav.SelectedIndex);
    }

    public SettingsWindow(MainViewModel viewModel, bool showUpdates = false) : this()
    {
        DataContext = viewModel;
        PageDiagnostics.DataContext = App.Services.GetRequiredService<UpdateViewModel>();
        // Diagnostics page shows both the main view model (cache) and the update view model.
        // Bind the cache controls explicitly; update controls bind to this page's DataContext.
        CacheSizeTextBlock.DataContext = viewModel;
        CacheButtonsPanel.DataContext = viewModel;
        if (showUpdates)
        {
            Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                tabNav.SelectedIndex = 4;
                CheckUpdatesButton.Focus();
            }, DispatcherPriority.Background);
        }
    }

    private void OnNavSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox list)
        {
            ShowPage(list.SelectedIndex);
        }
    }

    private void ShowPage(int index)
    {
        if (_pages is null)
        {
            return;
        }

        for (var i = 0; i < _pages.Length; i++)
        {
            _pages[i].IsVisible = i == index;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
