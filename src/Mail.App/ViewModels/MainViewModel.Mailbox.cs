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
    partial void OnSelectedSidebarItemChanged(SidebarItem? value)
    {
        OnPropertyChanged(nameof(IsSpecialFolderSelected));
        OnPropertyChanged(nameof(EmptyFolderLabel));
        OnPropertyChanged(nameof(IsFolderSelected));
        if (_suppressSelection || value is not { IsSelectable: true })
        {
            return;
        }

        _ = LoadMessagesAsync();
    }

    partial void OnSelectedMessageChanged(MessageListItem? oldValue, MessageListItem? newValue)
    {
        if (_suppressMessageSelection)
        {
            return;
        }

        SetReadingSelection(newValue, newValue);

        if (oldValue is not null)
        {
            // Defer removal until the list finishes changing the list selection.
            _ = Dispatcher.UIThread.InvokeAsync(() => RemoveReadMessageFromUnreadList(oldValue));
        }
    }

    private void SetReadingSelection(MessageListItem? row, MessageListItem? message)
    {
        var members = row?.Conversation ?? [];
        // Ignore selection events while the picker switches to another conversation.
        _suppressMessageSelection = true;
        ConversationMessages = members;
        HasConversation = members.Count > 1;
        _suppressMessageSelection = false;

        if (ReferenceEquals(ReadingMessage, message))
        {
            if (message is null)
                ResetReadingPane();
            return;
        }

        ReadingMessage = message;
    }

    internal void SelectConversationMessage(MessageListItem message)
    {
        if (!_suppressMessageSelection && ConversationMessages.Contains(message))
            ReadingMessage = message;
    }

    [RelayCommand]
    private async Task MarkConversationReadAsync()
    {
        var conversation = ConversationMessages;
        if (conversation.Count < 2)
            return;

        foreach (var member in conversation.Where(member => member.IsUnread))
            await SetReadStateAsync(member, isRead: true);

        if (ActiveMessageFilter == MessageFilter.Unread && ReferenceEquals(conversation, ConversationMessages))
            await LoadMessagesAsync(preserveSelection: true);
    }

    private int ConversationMessageIndex
    {
        get
        {
            for (var index = 0; index < ConversationMessages.Count; index++)
            {
                if (ReferenceEquals(ConversationMessages[index], ReadingMessage))
                    return index;
            }

            return -1;
        }
    }

    private bool CanReadOlderMessage()
    {
        var index = ConversationMessageIndex;
        return index >= 0 && index < ConversationMessages.Count - 1;
    }

    private bool CanReadNewerMessage() => ConversationMessageIndex > 0;

    [RelayCommand(CanExecute = nameof(CanReadOlderMessage))]
    private void ReadOlderMessage()
    {
        var index = ConversationMessageIndex;
        if (index >= 0 && index < ConversationMessages.Count - 1)
            SelectConversationMessage(ConversationMessages[index + 1]);
    }

    [RelayCommand(CanExecute = nameof(CanReadNewerMessage))]
    private void ReadNewerMessage()
    {
        var index = ConversationMessageIndex;
        if (index > 0)
            SelectConversationMessage(ConversationMessages[index - 1]);
    }

    partial void OnReadingMessageChanged(MessageListItem? value)
    {
        if (_suppressMessageSelection)
            return;

        ResetReadingPane();
        if (value is not null)
        {
            HasSelectedMessage = true;
            _ = OpenMessageAsync(value);
        }
    }

    private void ResetReadingPane()
    {
        CancelRemoteImageLoad();
        _readingBody = null;
        _remoteImageSources.Clear();
        _remoteImageData.Clear();
        HasRemoteImages = false;
        RemoteImagesLoaded = false;
        RemoteImageSenderTrusted = false;
        RemoteImageStatus = string.Empty;

        HasSelectedMessage = false;
        IsLoadingMessage = false;
        MessageHtml = string.Empty;
        ClearAttachments();
    }

    [RelayCommand]
    private void ToggleAccountFolders(SidebarItem? header)
    {
        if (header is not { Kind: SidebarItemKind.Account, Account: { } account })
        {
            return;
        }

        var collapsed = AppSettings.Current.CollapsedAccountIds;
        var isExpanded = collapsed.Remove(account.Id);
        if (!isExpanded)
        {
            collapsed.Add(account.Id);
            if (SelectedSidebarItem?.Folder?.AccountId == account.Id)
            {
                SelectedSidebarItem = SidebarItems.First(item => item.IsUnified);
            }
        }

        header.IsExpanded = isExpanded;
        foreach (var item in SidebarItems.Where(item => item.Folder?.AccountId == account.Id))
        {
            item.IsVisible = isExpanded;
        }

        AppSettings.Save();
    }

    private async Task ReloadSidebarAsync(
        bool selectUnified,
        long? selectFolderId = null,
        Guid? selectAccountId = null)
    {
        var accounts = await _store.GetAccountsAsync();
        _accounts.Clear();
        _folders.Clear();

        var built = new List<SidebarItem>();
        var unreadByAccount = new Dictionary<Guid, int>();
        var loaded = new List<(MailAccount Account, List<MailFolder> Folders)>();

        foreach (var account in accounts)
        {
            _accounts[account.Id] = account;
            var folders = await _store.GetFoldersAsync(account.Id);
            foreach (var folder in folders)
            {
                _folders[folder.Id] = folder;
            }

            loaded.Add((account, folders.ToList()));
            unreadByAccount[account.Id] = folders.Where(f => f.Role == FolderRole.Inbox).Sum(f => f.UnreadCount);
        }

        UnreadInboxCount = accounts.Where(account => account.IsEnabled).Sum(account => unreadByAccount[account.Id]);
        built.Add(SidebarItem.CreateUnified(UnreadInboxCount));

        foreach (var (account, folders) in loaded)
        {
            var isExpanded = !AppSettings.Current.CollapsedAccountIds.Contains(account.Id);
            var header = SidebarItem.CreateAccount(account, unreadByAccount[account.Id]);
            header.IsExpanded = isExpanded;
            if (_accountErrors.TryGetValue(account.Id, out var accountError))
            {
                header.HasError = true;
                header.ErrorText = accountError;
            }
            built.Add(header);
            var duplicateRoles = folders
                .Where(folder => folder.Role != FolderRole.Other)
                .GroupBy(folder => folder.Role)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet();
            foreach (var folder in folders)
            {
                var item = SidebarItem.CreateFolder(account, folder, duplicateRoles.Contains(folder.Role));
                item.IsVisible = isExpanded;
                built.Add(item);
            }
        }

        _suppressSelection = true;
        SidebarItems.Clear();
        foreach (var item in built)
        {
            SidebarItems.Add(item);
        }

        SidebarItem? target = null;
        if (selectAccountId is { } accountId)
        {
            target = built.FirstOrDefault(i => i.IsVisible && i.Folder?.AccountId == accountId && i.Folder.Role == FolderRole.Inbox);
        }
        else if (selectFolderId is { } folderId)
        {
            target = built.FirstOrDefault(i => i.IsVisible && i.Folder?.Id == folderId);
        }
        else if (selectUnified)
        {
            target = built.FirstOrDefault(i => i.IsUnified);
        }

        target ??= built.FirstOrDefault(i => i.IsUnified) ?? built.FirstOrDefault(i => i.IsSelectable);
        SelectedSidebarItem = target;
        _suppressSelection = false;

        HasAccounts = accounts.Count > 0;
        ShowWelcome = !HasAccounts;
        var settingsAccountId = SettingsAccount?.Id ?? selectAccountId;
        SettingsAccounts = accounts;
        SettingsAccount = accounts.FirstOrDefault(account => account.Id == settingsAccountId) ?? accounts.FirstOrDefault();
    }

    private async Task LoadMessagesAsync(bool preserveSelection = false, long? removedMessageId = null)
    {
        var item = SelectedSidebarItem;
        if (item is not { IsSelectable: true })
        {
            return;
        }

        _loadCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var cancellationToken = cancellation.Token;

        try
        {
            var search = _appliedSearch;
            var filter = ActiveMessageFilter;
            var sort = MessageSort;
            var group = GroupConversations && item.IsUnified;
            var comparer = StringComparer.Create(LocalizationService.Instance.Culture, ignoreCase: true);
            // SQLite reads synchronously. Keep large folders off the dispatcher.
            var messages = await Task.Run(async () =>
            {
                IEnumerable<MessageListItem> rows = [];
                if (item.IsUnified)
                {
                    if (group)
                    {
                        var matches = search is null && filter == MessageFilter.All
                            ? null
                            : await _store.GetUnifiedInboxAsync(search, cancellationToken, filter, includeSent: search is not null);
                        // A broad result is cheaper to group in one pass than to expand recursively.
                        var seeds = matches is { Count: <= 5000 } ? matches.Select(row => row.Message.Id).ToArray() : null;
                        var context = await _store.GetUnifiedInboxAsync(null, cancellationToken,
                            includeSent: true, conversationSeeds: seeds);
                        rows = MessageConversations.Group(context, matches, cancellationToken);
                    }
                    else
                    {
                        var unified = await _store.GetUnifiedInboxAsync(search, cancellationToken, filter);
                        rows = unified.Select(u => new MessageListItem(u.Message, u.Account, u.Folder, isUnified: true));
                    }
                }
                else if (item.Folder is { } folder && item.Account is { } account)
                {
                    var summaries = await _store.GetMessagesAsync(folder.Id, search, cancellationToken, filter);
                    rows = summaries.Select(m => new MessageListItem(m, account, folder, isUnified: false));
                }

                var ordered = sort switch
                {
                    MessageSortOrder.OldestFirst => rows.OrderBy(row => row.Message.Date).ThenBy(row => row.Message.Id),
                    MessageSortOrder.SenderAscending => rows.OrderBy(row => row.SenderText, comparer),
                    MessageSortOrder.SenderDescending => rows.OrderByDescending(row => row.SenderText, comparer),
                    MessageSortOrder.SubjectAscending => rows.OrderBy(row => row.SubjectText, comparer),
                    MessageSortOrder.SubjectDescending => rows.OrderByDescending(row => row.SubjectText, comparer),
                    _ => rows.OrderByDescending(row => row.Message.Date).ThenByDescending(row => row.Message.Id),
                };
                if (sort is not (MessageSortOrder.NewestFirst or MessageSortOrder.OldestFirst))
                    ordered = ordered.ThenByDescending(row => row.Message.Date).ThenByDescending(row => row.Message.Id);

                return new ObservableCollection<MessageListItem>(ordered);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            FolderTitle = item.IsUnified ? LocalizationService.Instance["UnifiedInbox"] : item.Title;
            var previous = preserveSelection ? ReadingMessage : null;
            var readingId = previous?.Message.Id;
            var selection = previous is null ? null : messages.FirstOrDefault(row => row.ContainsMessage(previous.Message.Id));
            var removedIndex = removedMessageId is not null && readingId == removedMessageId
                ? ConversationMessageIndex : -1;
            if (selection is null && removedIndex >= 0)
            {
                var neighbors = ConversationMessages.Skip(removedIndex + 1).Concat(ConversationMessages.Take(removedIndex).Reverse());
                foreach (var neighbor in neighbors)
                {
                    selection = messages.FirstOrDefault(row => row.ContainsMessage(neighbor.Message.Id));
                    if (selection is not null)
                    {
                        readingId = neighbor.Message.Id;
                        break;
                    }
                }
            }

            if (preserveSelection && selection is null && SelectedMessage is { } oldRow)
                selection = messages.FirstOrDefault(row => row.ContainsMessage(oldRow.Message.Id));

            if (selection is not null && selection.Conversation.Count == 0 &&
                previous is { Conversation.Count: 0 } && previous.Message.Id == selection.Message.Id)
            {
                previous.RefreshFrom(selection);
                messages[messages.IndexOf(selection)] = previous;
                selection = previous;
            }

            _suppressMessageSelection = true;
            SelectedMessage = null;
            if (IsSelecting)
                EndSelection();
            Messages = messages;
            SelectedMessage = selection;
            _suppressMessageSelection = false;

            var reading = selection?.Conversation.FirstOrDefault(member => member.Message.Id == readingId)
                ?? selection;
            SetReadingSelection(selection, reading);
            HasMessages = Messages.Count > 0;
            IsMessageListFiltered = search is not null || filter != MessageFilter.All;
            UpdateFolderSubtitle();
        }
        catch (OperationCanceledException)
        {
            // A newer view was requested.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load messages");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _loadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private async Task<MessageBody> GetMessageBodyAsync(MessageListItem item)
    {
        var body = await _store.GetBodyAsync(item.Message.Id);
        var needsInlineImages = body is { InlineImagesLoaded: false, Html: { } html } &&
                                html.Contains("cid:", StringComparison.OrdinalIgnoreCase);
        var needsAttachmentRefresh = body is not null && item.Message.HasAttachments && !body.AttachmentsLoaded;
        var needsContentRefresh = body is null || body.ContentVersion < MessageBody.CurrentContentVersion;
        if (needsContentRefresh || needsAttachmentRefresh || needsInlineImages)
        {
            try
            {
                var refreshed = await _mailService.FetchBodyAsync(item.Account, item.Folder, item.Message);
                await _store.SaveBodyAsync(refreshed);
                if (refreshed.AttachmentsLoaded)
                {
                    item.Message.HasAttachments = refreshed.Attachments.Any(attachment => !attachment.IsInline);
                }
                ScheduleIndexUpdate();
                return refreshed;
            }
            catch (Exception ex) when (body is not null)
            {
                _logger.LogDebug(ex, "Could not refresh cached content for message {MessageId}", item.Message.Id);
            }
        }

        return body!;
    }

    private async Task OpenMessageAsync(MessageListItem item)
    {
        IsLoadingMessage = true;

        try
        {
            var body = await GetMessageBodyAsync(item);

            if (!ReferenceEquals(ReadingMessage, item))
            {
                return;
            }

            UpdateAttachments(body.Attachments);
            _readingBody = body;
            MessageHtml = MessageHtmlRenderer.Render(body, IsDarkTheme, remoteSources: _remoteImageSources);
            HasRemoteImages = _remoteImageSources.Count > 0;
            RemoteImageStatus = LocalizationService.Instance["RemoteImagesBlocked"];
            RemoteImageSenderTrusted = AppSettings.Current.RemoteImageSenders.Contains(item.Message.FromAddress.Trim());
            HasSelectedMessage = true;
            if (HasRemoteImages && RemoteImageSenderTrusted)
            {
                _ = ShowRemoteImagesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open a message");

            if (ReferenceEquals(ReadingMessage, item))
            {
                ClearAttachments();
                MessageHtml = MessageHtmlRenderer.RenderError(
                    $"{LocalizationService.Instance["MessageLoadError"]}\n\n{ex.Message}",
                    IsDarkTheme);
                HasSelectedMessage = true;
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(ReadingMessage, item))
            {
                IsLoadingMessage = false;
            }
        }

        // Updating the server flag may take longer than opening a cached message.
        if (item.IsUnread && ReferenceEquals(ReadingMessage, item))
            await SetReadStateAsync(item, true);
    }

    private async Task SetReadStateAsync(MessageListItem item, bool isRead)
    {
        if (item.Message.IsRead == isRead || !_updatingReadState.Add(item.Message.Id))
        {
            return;
        }

        try
        {
            var unreadCount = await _store.SetMessageReadAsync(item.Message.Id, isRead);
            if (unreadCount is null)
            {
                return;
            }

            item.SetRead(isRead);
            RemoveReadMessageFromUnreadList(item);
            if (_folders.TryGetValue(item.Message.FolderId, out var folder))
            {
                folder.UnreadCount = unreadCount.Value;
            }

            UpdateBadges();
            await _mailService.SetReadAsync(item.Account, item.Folder, item.Message, isRead);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update the read state for message {MessageId}", item.Message.Id);
            StatusText = LocalizationService.Instance["ReadStateUpdateError"];
        }
        finally
        {
            _updatingReadState.Remove(item.Message.Id);
        }
    }

    private void RemoveReadMessageFromUnreadList(MessageListItem item)
    {
        if (ActiveMessageFilter == MessageFilter.Unread && !item.HasUnreadMatch &&
            !ReferenceEquals(SelectedMessage, item) && Messages.Remove(item))
        {
            HasMessages = Messages.Count > 0;
            UpdateFolderSubtitle();
        }
    }
}
