using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Localization;
using Mail.Core.Domain;
using Microsoft.Extensions.Logging;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record PendingMessageMove(
        MailAccount Account,
        MailFolder Source,
        MailFolder Destination,
        MessageSummary Original,
        uint DestinationUid);

    private PendingMessageMove? _pendingMessageMove;
    private readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoMessageActionCommand))]
    private bool canUndoMessageAction;

    private void SetUndo(PendingMessageMove pending)
    {
        _pendingMessageMove = pending;
        _undoTimer.Stop();
        _undoTimer.Start();
        CanUndoMessageAction = true;
    }

    private void ClearUndo()
    {
        _undoTimer.Stop();
        _pendingMessageMove = null;
        CanUndoMessageAction = false;
    }

    private bool CanUndo() => _pendingMessageMove is not null;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoMessageActionAsync()
    {
        var pending = _pendingMessageMove;
        if (pending is null)
        {
            return;
        }

        ClearUndo();
        var loc = LocalizationService.Instance;
        try
        {
            var moving = CloneMessage(pending.Original);
            moving.Id = 0;
            moving.FolderId = pending.Destination.Id;
            moving.Uid = pending.DestinationUid;

            var restoredUid = await _mailService.MoveMessageAsync(
                pending.Account, pending.Destination, pending.Source, moving);
            if (restoredUid is uint uid)
            {
                var restored = CloneMessage(pending.Original);
                restored.Id = 0;
                restored.FolderId = pending.Source.Id;
                restored.Uid = uid;
                await _store.UpsertMessageAsync(restored);
            }
            else
            {
                await _mailService.SyncFolderAsync(pending.Account, pending.Source);
                var candidates = await _store.GetMessagesAsync(pending.Source.Id, null);
                if (FindMatchingMessage(candidates, pending.Original) is null)
                {
                    StatusText = $"{loc["ErrorTitle"]}: {loc["UndoMessageNotFound"]}";
                    return;
                }
            }

            await RemoveCachedMessageByUidAsync(pending.Destination, pending.DestinationUid);
            await _store.RefreshFolderCountsAsync(pending.Source.Id);
            await _store.RefreshFolderCountsAsync(pending.Destination.Id);
            var current = SelectedSidebarItem;
            _folders[pending.Source.Id] = await _store.GetFolderAsync(pending.Source.Id) ?? pending.Source;
            _folders[pending.Destination.Id] = await _store.GetFolderAsync(pending.Destination.Id) ?? pending.Destination;
            await ReloadSidebarAsync(current?.IsUnified == true, current?.Folder?.Id);
            await LoadMessagesAsync(preserveSelection: true);
            ScheduleIndexUpdate();
            StatusText = loc["MessageRestored"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to undo the last message action");
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
    }

    private static MessageSummary CloneMessage(MessageSummary message) => new()
    {
        Id = message.Id,
        AccountId = message.AccountId,
        FolderId = message.FolderId,
        Uid = message.Uid,
        MessageId = message.MessageId,
        ThreadReferences = message.ThreadReferences,
        Subject = message.Subject,
        FromName = message.FromName,
        FromAddress = message.FromAddress,
        ToAddresses = message.ToAddresses,
        CcAddresses = message.CcAddresses,
        Date = message.Date,
        Preview = message.Preview,
        IsRead = message.IsRead,
        IsFlagged = message.IsFlagged,
        HasAttachments = message.HasAttachments,
        Size = message.Size,
    };

    private static MessageSummary? FindMatchingMessage(
        IEnumerable<MessageSummary> candidates, MessageSummary original)
    {
        var list = candidates as IReadOnlyCollection<MessageSummary> ?? candidates.ToArray();
        if (!string.IsNullOrWhiteSpace(original.MessageId))
        {
            return list.FirstOrDefault(candidate =>
                string.Equals(candidate.MessageId?.Trim(), original.MessageId.Trim(),
                    StringComparison.OrdinalIgnoreCase));
        }

        return list.FirstOrDefault(candidate =>
            string.Equals(candidate.FromAddress, original.FromAddress, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.Subject, original.Subject, StringComparison.Ordinal) &&
            Math.Abs((candidate.Date - original.Date).TotalSeconds) < 2);
    }

    private async Task<uint?> FindMovedMessageUidAsync(MailFolder target, MessageSummary original)
    {
        var candidates = await _store.GetMessagesAsync(target.Id, null);
        return FindMatchingMessage(candidates, original)?.Uid;
    }

    private async Task RemoveCachedMessageByUidAsync(MailFolder folder, uint uid)
    {
        var cached = await _store.GetMessagesAsync(folder.Id, null);
        if (cached.FirstOrDefault(message => message.Uid == uid) is { } match)
            await _store.DeleteMessageAsync(match.Id);
    }
}
