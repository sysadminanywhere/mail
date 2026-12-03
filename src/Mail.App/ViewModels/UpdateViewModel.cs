using System.Diagnostics;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Localization;
using Mail.App.Services;
using Microsoft.Extensions.Logging;

namespace Mail.App.ViewModels;

public sealed partial class UpdateViewModel(ReleaseUpdates releases, ILogger<UpdateViewModel> logger) : ObservableObject
{
    private readonly string? _installerSuffix = ReleaseUpdates.InstallerSuffix();

    public string CurrentVersion => UpdateVersion.Current.DisplayName;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private ReleaseUpdate? availableUpdate;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private bool isBusy;

    [ObservableProperty]
    private string? status;

    [ObservableProperty]
    private int downloadProgress;

    [ObservableProperty]
    private bool isDownloading;

    [ObservableProperty]
    private string? installerPath;

    public async Task<ReleaseUpdate?> CheckOnStartupAsync()
    {
        if (!CanCheck())
            return null;

        await CheckCoreAsync(showStatus: false);
        return AvailableUpdate;
    }

    private bool CanCheck() => !IsBusy;

    private bool CanInstall() => !IsBusy && AvailableUpdate is not null;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckAsync() => CheckCoreAsync(showStatus: true);

    private async Task CheckCoreAsync(bool showStatus)
    {
        var loc = LocalizationService.Instance;
        if (_installerSuffix is null)
        {
            if (showStatus)
                Status = loc["UpdatesUnsupported"];
            return;
        }

        IsBusy = true;
        if (showStatus)
            Status = loc["UpdatesChecking"];

        try
        {
            AvailableUpdate = await releases.CheckAsync(UpdateVersion.Current, _installerSuffix, CancellationToken.None);
            Status = AvailableUpdate is { } update
                ? loc.Format("UpdatesAvailable", update.Version.DisplayName)
                : showStatus ? loc["UpdatesCurrent"] : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "Unable to check for Mail updates");
            if (showStatus)
                Status = loc["UpdatesCheckFailed"];
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstall), IncludeCancelCommand = true)]
    private async Task InstallAsync(CancellationToken cancellationToken)
    {
        if (AvailableUpdate is not { } update)
            return;

        var loc = LocalizationService.Instance;
        IsBusy = true;
        try
        {
            if (!await DesktopDialogs.ConfirmAsync(loc.Format("UpdatesInstallConfirm", update.Version.DisplayName),
                    loc["UpdatesInstall"]))
                return;

            InstallerPath = null;
            DownloadProgress = 0;
            IsDownloading = true;
            Status = loc["UpdatesDownloading"];
            var progress = new Progress<int>(value => DownloadProgress = value);
            var installer = await releases.DownloadAsync(update, progress, cancellationToken);
            IsDownloading = false;
            cancellationToken.ThrowIfCancellationRequested();

            InstallerPath = installer.FullName;
            bool launched;
            if (OperatingSystem.IsWindows())
            {
                using var process = Process.Start(new ProcessStartInfo(installer.FullName) { UseShellExecute = true });
                launched = process is not null;
            }
            else
            {
                launched = await DesktopDialogs.Owner.Launcher.LaunchFileInfoAsync(installer);
            }

            Status = loc[launched ? "UpdatesInstallerOpened" : "UpdatesOpenManually"];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Status = loc["UpdatesCanceled"];
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or HttpRequestException or
                                   OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(ex, "Unable to install Mail update {Version}, build {Build}", update.Version.Version, update.Version.Build);
            Status = loc[InstallerPath is null ? "UpdatesDownloadFailed" : "UpdatesOpenManually"];
        }
        finally
        {
            IsDownloading = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenInstallerFolderAsync()
    {
        if (InstallerPath is { } path && Path.GetDirectoryName(path) is { } folder)
            await DesktopDialogs.Owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
    }
}
