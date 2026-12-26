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
    private void ConfigureMailChecking(MailAccount account)
    {
        StopMailChecking(account.Id);
        if (_disposed || !account.IsEnabled)
            return;

        ScheduleNextMailCheck(account);
        if (!account.UseImapIdle)
            return;

        var cancellation = new CancellationTokenSource();
        _idleWatchers.Add(account.Id, cancellation);
        _ = Task.Run(() => MonitorInboxAsync(account, cancellation));
    }

    private void StopMailChecking(Guid accountId)
    {
        _nextMailChecks.Remove(accountId);
        _idleMailPending.Remove(accountId);
        if (_idleWatchers.Remove(accountId, out var cancellation))
            cancellation.Cancel();
    }

    private void ScheduleNextMailCheck(MailAccount account)
    {
        if (account.IsEnabled && account.CheckMailPeriodically)
            _nextMailChecks[account.Id] = DateTimeOffset.UtcNow.AddMinutes(account.CheckMailIntervalMinutes);
        else
            _nextMailChecks.Remove(account.Id);
    }

    private async Task MonitorInboxAsync(MailAccount account, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            var catchUp = account.CheckMailOnStartup;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _mailService.WatchInboxAsync(account, reconcileInbox =>
                        Dispatcher.UIThread.Post(async () =>
                        {
                            if (!token.IsCancellationRequested && !_disposed)
                            {
                                _idleMailPending[account.Id] = reconcileInbox ||
                                    _idleMailPending.GetValueOrDefault(account.Id);
                                await SyncDueAccountsAsync();
                            }
                        }), catchUp, token);
                    return;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "IMAP IDLE disconnected for account {AccountId}", account.Id);
                }

                catchUp = true;
                await Task.Delay(TimeSpan.FromMinutes(1), token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // The account was edited, removed, or the application closed.
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_idleWatchers.TryGetValue(account.Id, out var current) && ReferenceEquals(current, cancellation))
                    _idleWatchers.Remove(account.Id);
                cancellation.Dispose();
            });
        }
    }

    private Task SyncDueAccountsAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var due = _accounts.Values.Where(account => account.IsEnabled &&
            (_idleMailPending.ContainsKey(account.Id) ||
             _nextMailChecks.TryGetValue(account.Id, out var nextCheck) && nextCheck <= now)).ToArray();
        return SyncAllAsync(accounts: due);
    }

    private async Task SyncAllAsync(bool forceFullSync = false, IReadOnlyList<MailAccount>? accounts = null)
    {
        if (_disposed || IsSyncing)
            return;

        accounts ??= _accounts.Values.Where(account => account.IsEnabled).ToArray();
        if (accounts.Count == 0)
            return;

        IsSyncing = true;

        try
        {
            var errors = new List<string>();
            var newUnreadCount = 0;

            foreach (var account in accounts)
            {
                _idleMailPending.Remove(account.Id, out var reconcileInbox);
                StatusText = $"{LocalizationService.Instance["Syncing"]} {account.EmailAddress}";

                try
                {
                    if (account.MicrosoftClientId is null && await _credentials.GetPasswordAsync(account.Id) is null)
                    {
                        ClearAccountError(account.Id);
                        continue;
                    }

                    var progress = new Progress<SyncProgress>(UpdateSyncStatus);

                    var result = await _mailService.SyncAccountAsync(account, progress, forceFullSync: forceFullSync, reconcileInbox: reconcileInbox);
                    newUnreadCount += result.NewUnreadCount;
                    if (result.FailedFolders.Count > 0)
                    {
                        var detail = string.Join(", ", result.FailedFolders);
                        errors.Add($"{account.EmailAddress}: {detail}");
                        SetAccountError(account.Id, $"{LocalizationService.Instance["SyncFailed"]}: {detail}");
                    }
                    else
                    {
                        ClearAccountError(account.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to sync {Account}", account.EmailAddress);
                    errors.Add($"{account.EmailAddress}: {ex.Message}");
                    SetAccountError(account.Id, $"{LocalizationService.Instance["SyncFailed"]}: {ex.Message}");
                }
                finally
                {
                    if (!_disposed && _accounts.TryGetValue(account.Id, out var currentAccount))
                        ScheduleNextMailCheck(currentAccount);
                }
            }

            if (newUnreadCount > 0)
            {
                NewMailReceived?.Invoke(this, newUnreadCount);
            }

            var current = SelectedSidebarItem;
            await ReloadSidebarAsync(current?.IsUnified == true, current?.Folder?.Id);
            await LoadMessagesAsync(preserveSelection: true);

            StatusText = errors.Count == 0
                ? $"{LocalizationService.Instance["SyncDone"]} {DateTime.Now:HH:mm}"
                : $"{LocalizationService.Instance["SyncFailed"]}: {string.Join("; ", errors)}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh the mailbox after synchronization");
            StatusText = $"{LocalizationService.Instance["SyncFailed"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private void UpdateSyncStatus(SyncProgress progress)
    {
        if (!IsSyncing || string.IsNullOrEmpty(progress.FolderName))
            return;

        var loc = LocalizationService.Instance;
        StatusText = progress.MessagesTotal > 0
            ? loc.Format(progress.CheckingFlags ? "SyncCheckingFlags" : "SyncDownloadingMessages",
                progress.FolderName, progress.MessagesDone, progress.MessagesTotal)
            : $"{loc["Syncing"]} {progress.FolderName}";
    }

    private async Task SyncSingleAccountAsync(MailAccount account)
    {
        if (IsSyncing || !account.IsEnabled)
        {
            return;
        }

        IsSyncing = true;

        try
        {
            var loc = LocalizationService.Instance;
            StatusText = $"{loc["Syncing"]} {account.EmailAddress}";
            var progress = new Progress<SyncProgress>(UpdateSyncStatus);
            var result = await _mailService.SyncAccountAsync(account, progress);
            if (result.NewUnreadCount > 0)
            {
                NewMailReceived?.Invoke(this, result.NewUnreadCount);
            }
            if (result.FailedFolders.Count == 0)
            {
                ClearAccountError(account.Id);
                StatusText = $"{loc["SyncDone"]} {DateTime.Now:HH:mm}";
            }
            else
            {
                var detail = string.Join(", ", result.FailedFolders);
                SetAccountError(account.Id, $"{loc["SyncFailed"]}: {detail}");
                StatusText = $"{loc["SyncFailed"]}: {detail}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sync {Account}", account.EmailAddress);
            SetAccountError(account.Id, $"{LocalizationService.Instance["SyncFailed"]}: {ex.Message}");
            StatusText = $"{LocalizationService.Instance["SyncFailed"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private void SetAccountError(Guid accountId, string message)
    {
        _accountErrors[accountId] = NormalizeStatusText(message);
        UpdateSidebarErrorMarkers();
    }

    private void ClearAccountError(Guid accountId)
    {
        if (_accountErrors.Remove(accountId))
        {
            UpdateSidebarErrorMarkers();
        }
    }

    private void UpdateSidebarErrorMarkers()
    {
        foreach (var item in SidebarItems)
        {
            if (item.Kind != SidebarItemKind.Account || item.Account is null)
                continue;

            var hasError = _accountErrors.TryGetValue(item.Account.Id, out var error);
            item.HasError = hasError;
            item.ErrorText = hasError ? error! : string.Empty;
        }
    }

}
