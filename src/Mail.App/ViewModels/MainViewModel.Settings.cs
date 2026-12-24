using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.Views;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<string> TrustedRemoteImageSenders { get; } = [];

    public bool HasTrustedRemoteImageSenders => TrustedRemoteImageSenders.Count > 0;

    [RelayCommand]
    private void RemoveTrustedRemoteImageSender(string? sender)
    {
        if (string.IsNullOrWhiteSpace(sender))
        {
            return;
        }

        if (!AppSettings.Current.RemoteImageSenders.Remove(sender.Trim()))
        {
            return;
        }

        AppSettings.Save();
        TrustedRemoteImageSenders.Remove(sender);
        OnPropertyChanged(nameof(HasTrustedRemoteImageSenders));
        if (ReadingMessage is { } item &&
            string.Equals(item.Message.FromAddress.Trim(), sender.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            CancelRemoteImageLoad();
            _remoteImageData.Clear();
            RemoteImageSenderTrusted = false;
            RemoteImagesLoaded = false;
            RemoteImageStatus = LocalizationService.Instance["RemoteImagesBlocked"];
            RenderReadingBody();
        }
    }

    private void RefreshTrustedRemoteImageSenders()
    {
        TrustedRemoteImageSenders.Clear();
        foreach (var sender in AppSettings.Current.RemoteImageSenders.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
        {
            TrustedRemoteImageSenders.Add(sender);
        }
        OnPropertyChanged(nameof(HasTrustedRemoteImageSenders));
    }

    [RelayCommand]
    private Task OpenSettingsAsync() => ShowSettingsAsync(showUpdates: false);

    internal Task OpenUpdateSettingsAsync() => ShowSettingsAsync(showUpdates: true);

    private async Task ShowSettingsAsync(bool showUpdates)
    {
        SettingsAccount = SettingsAccounts.FirstOrDefault(account => account.Id == GetCurrentAccount()?.Id)
                          ?? SettingsAccounts.FirstOrDefault();
        RefreshTrustedRemoteImageSenders();
        await RefreshCacheSizeAsync();
        await new SettingsWindow(this, showUpdates).ShowDialog(App.MainWindow);
    }

    [RelayCommand]
    private async Task RefreshCacheAsync()
    {
        await RefreshCacheSizeAsync();
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        var loc = LocalizationService.Instance;
        if (!await _confirm(loc["ClearCacheConfirm"], loc["ClearCache"]))
            return;

        try
        {
            var before = await GetCacheSizeAsync();
            await _store.ClearCachedBodiesAsync();
            CacheStorage.ClearFileCache(AppPaths.DataDirectory);
            var after = await GetCacheSizeAsync();
            foreach (var attachment in Attachments)
                attachment.Refresh();
            CacheSizeText = FormatCacheSize(after);
            StatusText = loc.Format("CacheCleared", FileSizeFormatter.Format(Math.Max(0, before - after)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clear the local cache");
            StatusText = loc.Format("CacheClearFailed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task OpenLogsFolderAsync()
    {
        if (await DesktopDialogs.OpenFolderAsync(AppPaths.LogsDirectory))
            return;

        StatusText = LocalizationService.Instance.Format("LogsOpenFailed", AppPaths.LogsDirectory);
    }

    private async Task<long> GetCacheSizeAsync()
    {
        var fileSize = await Task.Run(() => CacheStorage.GetFileCacheSize(AppPaths.DataDirectory));
        long bodySize = 0;
        try
        {
            bodySize = await _store.GetCachedBodySizeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not measure cached message bodies");
        }

        return fileSize + bodySize;
    }

    private async Task RefreshCacheSizeAsync()
    {
        try
        {
            CacheSizeText = FormatCacheSize(await GetCacheSizeAsync());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not measure the local cache size");
        }
    }

    private static string FormatCacheSize(long bytes) =>
        LocalizationService.Instance.Format("CacheUsage", FileSizeFormatter.Format(bytes));

    partial void OnSettingsThemeChanged(string value)
    {
        if (value is not ("System" or "Light" or "Dark"))
        {
            return;
        }

        AppSettings.Current.Theme = value;
        AppSettings.Save();
        ThemeService.Apply(value);
        IsDarkTheme = ThemeService.IsDark;
        RenderReadingBody();
    }

    partial void OnSettingsLanguageChanged(string value)
    {
        if (value is "ru" or "en")
        {
            LocalizationService.Instance.SetLanguage(value);
        }
    }

}
