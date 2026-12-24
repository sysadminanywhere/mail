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
    private async Task ToggleFlagAsync(MessageListItem? item)
    {
        item ??= ReadingMessage;
        if (item is null)
        {
            return;
        }

        var next = !item.IsFlagged;
        item.SetFlagged(next);

        try
        {
            await _mailService.SetFlaggedAsync(item.Account, item.Folder, item.Message, next);
            await _store.SetMessageFlaggedAsync(item.Message.Id, next);
            if (ActiveMessageFilter == MessageFilter.Flagged)
            {
                await LoadMessagesAsync(preserveSelection: true);
            }
        }
        catch (Exception ex)
        {
            item.SetFlagged(!next);
            _logger.LogWarning(ex, "Failed to change the flagged state");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleReadAsync(MessageListItem? item)
    {
        item ??= ReadingMessage;
        if (item is null)
        {
            return;
        }

        await SetReadStateAsync(item, item.IsUnread);
        if (ActiveMessageFilter == MessageFilter.Unread)
        {
            await LoadMessagesAsync(preserveSelection: true);
        }
    }

    [RelayCommand]
    private async Task DeleteMessageAsync(MessageListItem? item)
    {
        item ??= ReadingMessage;
        if (item is null)
        {
            return;
        }

        var trash = _folders.Values.FirstOrDefault(
            f => f.AccountId == item.Account.Id && f.Role == FolderRole.Trash && f.Id != item.Folder.Id);
        if (trash is not null)
        {
            await MoveToFolderAsync(item, trash, "MessageDeleted");
            return;
        }

        if (await RemoveMessageAsync(item, () => _mailService.DeleteMessageAsync(item.Account, item.Folder, null, item.Message)))
        {
            ClearUndo();
            StatusText = LocalizationService.Instance["MessageDeleted"];
        }
    }

    [RelayCommand]
    private Task MoveMessageAsync() => ChooseFolderAsync(ReadingMessage);

    internal async Task ChooseFolderAsync(MessageListItem? item)
    {
        if (item is null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        var folders = _folders.Values
            .Where(folder => folder.AccountId == item.Account.Id && folder.Id != item.Folder.Id)
            .OrderBy(folder => folder.FullName)
            .ToArray();
        if (folders.Length == 0)
        {
            StatusText = loc["NoMoveFolders"];
            return;
        }

        var target = await MailChoiceWindow.SelectAsync(loc["MoveMessage"], loc["Move"], folders, folder => folder.FullName);
        if (target is not null)
        {
            await MoveToFolderAsync(item, target);
        }
    }

    private bool CanArchiveMessage() => ReadingMessage is { Folder.Role: not FolderRole.Archive };

    [RelayCommand(CanExecute = nameof(CanArchiveMessage))]
    private async Task ArchiveMessageAsync()
    {
        if (ReadingMessage is { } item && CanArchiveMessage())
        {
            await MoveToSpecialFolderAsync(item, FolderRole.Archive, "NoArchiveFolder");
        }
    }

    [RelayCommand]
    private async Task ToggleJunkAsync()
    {
        if (ReadingMessage is not { } item)
        {
            return;
        }

        if (item.Folder.Role == FolderRole.Junk)
        {
            await MoveToSpecialFolderAsync(item, FolderRole.Inbox, "NoInboxFolder");
        }
        else
        {
            await MoveToSpecialFolderAsync(item, FolderRole.Junk, "NoJunkFolder");
        }
    }

    internal async Task MoveToSpecialFolderAsync(MessageListItem item, FolderRole role, string missingFolderKey)
    {
        var target = _folders.Values.FirstOrDefault(folder =>
            folder.AccountId == item.Account.Id && folder.Id != item.Folder.Id && folder.Role == role);
        if (target is null)
        {
            StatusText = LocalizationService.Instance[missingFolderKey];
            return;
        }

        var statusKey = role == FolderRole.Archive ? "MessageArchived" : "MessageMoved";
        await MoveToFolderAsync(item, target, statusKey, statusKey == "MessageMoved" ? target.FullName : null);
    }

    internal Task MoveToFolderAsync(MessageListItem item, MailFolder target) =>
        MoveToFolderAsync(item, target, "MessageMoved", target.FullName);

    private async Task MoveToFolderAsync(
        MessageListItem item, MailFolder target, string statusKey, string? statusArgument = null)
    {
        var original = CloneMessage(item.Message);
        uint? destinationUid = null;
        if (!await RemoveMessageAsync(
            item, async () =>
            {
                destinationUid = await _mailService.MoveMessageAsync(
                    item.Account, item.Folder, target, item.Message);
            }))
        {
            return;
        }

        ClearUndo();
        var loc = LocalizationService.Instance;
        try
        {
            await _mailService.SyncFolderAsync(item.Account, target);
            if (await _store.GetFolderAsync(target.Id) is { } refreshed)
            {
                _folders[target.Id] = refreshed;
                UpdateBadges();
            }

            destinationUid ??= await FindMovedMessageUidAsync(target, original);
            var selection = SelectedSidebarItem;
            if (selection?.Folder?.Id == target.Id ||
                selection?.IsUnified == true && (target.Role == FolderRole.Inbox ||
                    GroupConversations && target.Role == FolderRole.Sent))
            {
                await LoadMessagesAsync(preserveSelection: true);
            }

            StatusText = statusArgument is null ? loc[statusKey] : loc.Format(statusKey, statusArgument);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Moved a message but could not sync folder {Folder}", target.FullName);
            StatusText = loc.Format("MessageMovedSyncPending", target.FullName);
        }
        finally
        {
            if (destinationUid is uint uid)
            {
                SetUndo(new PendingMessageMove(item.Account, item.Folder, target, original, uid));
            }
        }
    }

    private async Task<bool> RemoveMessageAsync(MessageListItem item, Func<Task> changeOnServer)
    {
        if (_disposed || !_movingOrDeletingMessages.Add(item.Message.Id))
        {
            return false;
        }

        try
        {
            var wasUnread = item.IsUnread;
            await changeOnServer();
            await _store.DeleteMessageAsync(item.Message.Id);

            var reloadConversation = GroupConversations && SelectedSidebarItem?.IsUnified == true;
            if (!reloadConversation)
            {
                if (SelectedMessage?.Message.Id == item.Message.Id)
                    SelectedMessage = null;

                if (Messages.FirstOrDefault(message => message.Message.Id == item.Message.Id) is { } visible)
                    Messages.Remove(visible);
                HasMessages = Messages.Count > 0;
            }

            if (_folders.TryGetValue(item.Message.FolderId, out var folder))
            {
                folder.TotalCount = Math.Max(0, folder.TotalCount - 1);
                if (wasUnread)
                {
                    folder.UnreadCount = Math.Max(0, folder.UnreadCount - 1);
                }
            }

            UpdateBadges();
            UpdateFolderSubtitle();
            if (reloadConversation)
                await LoadMessagesAsync(preserveSelection: true, removedMessageId: item.Message.Id);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove a message from its folder");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
            return false;
        }
        finally
        {
            _movingOrDeletingMessages.Remove(item.Message.Id);
        }
    }
    [RelayCommand]
    private async Task ShowMessageSourceAsync()
    {
        var item = ReadingMessage;
        if (item is null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        try
        {
            StatusText = loc["LoadingMessageSource"];
            using var buffer = new MemoryStream();
            await _mailService.DownloadMessageAsync(item.Account, item.Folder, item.Message, buffer);
            if (!ReferenceEquals(ReadingMessage, item))
            {
                return;
            }

            var parsed = MessageSourceText.Parse(buffer.ToArray());
            StatusText = string.Empty;
            await _messageViewer.ShowMessageSourceAsync(loc["MessageSource"], parsed.Headers, parsed.Source);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the source for message {MessageId}", item.Message.Id);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
    }

    private bool CanPrintMessage() => ReadingMessage is not null && !IsLoadingMessage;

    [RelayCommand(CanExecute = nameof(CanPrintMessage))]
    private void PrintMessage() => PrintRequested?.Invoke(this, EventArgs.Empty);

}
