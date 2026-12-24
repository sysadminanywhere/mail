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
    private bool CanCreateFolder() => !IsSyncing && SelectedSidebarItem switch
    {
        { IsUnified: true } => _accounts.Values.Any(account => account.IsEnabled),
        { Account.IsEnabled: true } => true,
        _ => false,
    };

    private bool CanRenameFolder() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder.Role: FolderRole.Other };

    [RelayCommand(CanExecute = nameof(CanCreateFolder))]
    private async Task CreateFolderAsync()
    {
        if (!CanCreateFolder())
            return;

        var loc = LocalizationService.Instance;
        var account = SelectedSidebarItem?.Account;
        if (account is null)
        {
            var enabled = _accounts.Values.Where(candidate => candidate.IsEnabled).ToArray();
            account = enabled.Length == 1 ? enabled[0] : await MailChoiceWindow.SelectAsync(
                loc["SelectAccount"], loc["Select"], enabled, candidate => candidate.EmailAddress);
        }

        if (account is null || await FolderNameWindow.PromptAsync(loc["NewFolder"], loc["CreateFolder"]) is not { } name)
            return;

        await ChangeFolderAsync(() => _mailService.CreateFolderAsync(account, name), "FolderCreated", name);
    }

    [RelayCommand(CanExecute = nameof(CanRenameFolder))]
    private async Task RenameFolderAsync()
    {
        if (!CanRenameFolder() || SelectedSidebarItem is not { Folder: { } folder, Account: { } account })
            return;

        var loc = LocalizationService.Instance;
        if (await FolderNameWindow.PromptAsync(loc["RenameFolder"], loc["Rename"], folder.DisplayName) is not { } name
            || string.Equals(name, folder.DisplayName, StringComparison.Ordinal))
        {
            return;
        }

        await ChangeFolderAsync(async () =>
        {
            await _mailService.RenameFolderAsync(account, folder, name);
            return folder.Id;
        }, "FolderRenamed", name);
    }

    private bool IsDuplicateFolder(MailFolder folder) =>
        folder.Role != FolderRole.Other &&
        _folders.Values.Count(candidate =>
            candidate.AccountId == folder.AccountId && candidate.Role == folder.Role) > 1;

    private bool CanDeleteFolder() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder: { } folder } &&
        (folder.Role == FolderRole.Other || IsDuplicateFolder(folder));

    public bool IsSpecialFolderSelected =>
        SelectedSidebarItem?.Folder?.Role is FolderRole.Trash or FolderRole.Junk;

    public string EmptyFolderLabel => SelectedSidebarItem?.Folder?.Role switch
    {
        FolderRole.Trash => LocalizationService.Instance["EmptyTrash"],
        FolderRole.Junk => LocalizationService.Instance["EmptyJunk"],
        _ => string.Empty,
    };

    public bool IsFolderSelected => SelectedSidebarItem?.Folder is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteFolder))]
    private async Task DeleteFolderAsync()
    {
        if (!CanDeleteFolder() || SelectedSidebarItem is not { Account: { } account, Folder: { } folder })
            return;

        var loc = LocalizationService.Instance;
        var displayName = string.IsNullOrWhiteSpace(folder.DisplayName) ? folder.FullName : folder.DisplayName;
        if (!await _confirm(loc.Format("DeleteFolderConfirm", displayName), loc["DeleteFolder"]))
            return;

        IsSyncing = true;
        try
        {
            await _mailService.DeleteFolderAsync(account, folder);
            await _store.DeleteCachedFoldersAsync(account.Id, [folder.Id]);
            SearchText = string.Empty;
            _appliedSearch = null;
            await ReloadSidebarAsync(selectUnified: true);
            await LoadMessagesAsync();
            StatusText = loc["FolderDeleted"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete folder {Folder}", folder.FullName);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private bool CanMarkFolderRead() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder: not null };

    [RelayCommand(CanExecute = nameof(CanMarkFolderRead))]
    private async Task MarkFolderReadAsync()
    {
        if (!CanMarkFolderRead() || SelectedSidebarItem is not { Account: { } account, Folder: { } folder })
            return;

        IsSyncing = true;
        var loc = LocalizationService.Instance;
        try
        {
            await _mailService.MarkFolderReadAsync(account, folder);
            await _store.MarkFolderMessagesReadAsync(folder.Id);
            await ReloadSidebarAsync(selectUnified: false, selectFolderId: folder.Id);
            await LoadMessagesAsync(preserveSelection: true);
            StatusText = loc.Format("FolderMarkedRead", loc.GetFolderLabel(folder));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark folder {Folder} as read", folder.FullName);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private bool CanEmptyFolder() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder.Role: FolderRole.Trash or FolderRole.Junk };

    [RelayCommand(CanExecute = nameof(CanEmptyFolder))]
    private async Task EmptyFolderAsync()
    {
        if (!CanEmptyFolder() || SelectedSidebarItem is not { Account: { } account, Folder: { } folder })
            return;

        var loc = LocalizationService.Instance;
        var isJunk = folder.Role == FolderRole.Junk;
        if (!await _confirm(
                loc[isJunk ? "EmptyJunkConfirm" : "EmptyTrashConfirm"],
                loc[isJunk ? "EmptyJunk" : "EmptyTrash"]))
        {
            return;
        }

        IsSyncing = true;
        try
        {
            await _mailService.EmptyFolderAsync(account, folder);
            await _store.DeleteMessagesForFolderAsync(folder.Id);
            await _store.RefreshFolderCountsAsync(folder.Id);
            await ReloadSidebarAsync(selectUnified: false, selectFolderId: folder.Id);
            await LoadMessagesAsync();
            StatusText = loc.Format("FolderEmptied", loc.GetFolderLabel(folder));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to empty folder {Folder}", folder.FullName);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private async Task ChangeFolderAsync(Func<Task<long>> change, string successKey, string name)
    {
        if (IsSyncing)
        {
            return;
        }

        IsSyncing = true;
        var loc = LocalizationService.Instance;
        try
        {
            var folderId = await change();
            SearchText = string.Empty;
            _appliedSearch = null;
            await ReloadSidebarAsync(selectUnified: false, selectFolderId: folderId);
            await LoadMessagesAsync();
            StatusText = loc.Format(successKey, name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update a mail folder");
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

}
