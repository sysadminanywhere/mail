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
    [RelayCommand]
    private async Task ShowRemoteImagesAsync()
    {
        if (!HasRemoteImages || IsLoadingRemoteImages || RemoteImagesLoaded)
        {
            return;
        }

        var sources = _remoteImageSources.Where(source => !_remoteImageData.ContainsKey(source)).ToArray();
        using var cancellation = new CancellationTokenSource();
        _remoteImageCancellation = cancellation;
        IsLoadingRemoteImages = true;
        RemoteImageStatus = LocalizationService.Instance["RemoteImagesLoading"];
        try
        {
            var images = await RemoteMessageImages.LoadAsync(sources, cancellation.Token);
            if (!ReferenceEquals(_remoteImageCancellation, cancellation))
            {
                return;
            }

            foreach (var (source, dataUrl) in images)
            {
                _remoteImageData[source] = dataUrl;
            }

            RemoteImagesLoaded = _remoteImageData.Count == _remoteImageSources.Count;
            RemoteImageStatus = LocalizationService.Instance[
                RemoteImagesLoaded ? "RemoteImagesShown" : "RemoteImagesUnavailable"];
            if (images.Count > 0)
            {
                RenderReadingBody();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The message changed or the user revoked permission.
        }
        finally
        {
            if (ReferenceEquals(_remoteImageCancellation, cancellation))
            {
                _remoteImageCancellation = null;
                IsLoadingRemoteImages = false;
            }
        }
    }

    [RelayCommand]
    private Task AlwaysShowRemoteImagesAsync()
    {
        if (!HasRemoteImages || !CanAlwaysShowRemoteImages || ReadingMessage is not { } item)
        {
            return Task.CompletedTask;
        }

        var sender = item.Message.FromAddress.Trim();
        AppSettings.Current.RemoteImageSenders.Add(sender);
        AppSettings.Save();
        if (!TrustedRemoteImageSenders.Contains(sender, StringComparer.OrdinalIgnoreCase))
        {
            TrustedRemoteImageSenders.Add(sender);
            OnPropertyChanged(nameof(HasTrustedRemoteImageSenders));
        }
        RemoteImageSenderTrusted = true;
        return ShowRemoteImagesAsync();
    }

    [RelayCommand]
    private void BlockRemoteImageSender()
    {
        if (ReadingMessage is not { } item || !AppSettings.Current.RemoteImageSenders.Remove(item.Message.FromAddress.Trim()))
        {
            return;
        }

        AppSettings.Save();
        var sender = item.Message.FromAddress.Trim();
        var trusted = TrustedRemoteImageSenders.FirstOrDefault(s => string.Equals(s, sender, StringComparison.OrdinalIgnoreCase));
        if (trusted is not null)
        {
            TrustedRemoteImageSenders.Remove(trusted);
            OnPropertyChanged(nameof(HasTrustedRemoteImageSenders));
        }
        CancelRemoteImageLoad();
        _remoteImageData.Clear();
        RemoteImageSenderTrusted = false;
        RemoteImagesLoaded = false;
        RemoteImageStatus = LocalizationService.Instance["RemoteImagesBlocked"];
        RenderReadingBody();
    }

    private void CancelRemoteImageLoad()
    {
        _remoteImageCancellation?.Cancel();
        _remoteImageCancellation = null;
        IsLoadingRemoteImages = false;
    }
}
