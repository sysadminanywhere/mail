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

    private sealed record PendingBatchMove(
        MailAccount Account,
        MailFolder Source,
        MailFolder Destination,
        IReadOnlyList<MessageSummary> Messages,
        IReadOnlyDictionary<uint, uint> DestinationUids);

    private IReadOnlyList<PendingMessageMove>? _pendingMessageMoves;
    private readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoMessageActionCommand))]
    private bool canUndoMessageAction;

    private void SetUndo(PendingMessageMove pending) => SetUndo([pending]);

    private void SetUndo(IReadOnlyList<PendingMessageMove> moves)
    {
        if (moves.Count == 0)
        {
            return;
        }

        _pendingMessageMoves = moves.ToArray();
        _undoTimer.Stop();
        _undoTimer.Start();
        CanUndoMessageAction = true;
    }

    private void ClearUndo()
    {
        _undoTimer.Stop();
        _pendingMessageMoves = null;
        CanUndoMessageAction = false;
    }

    private bool CanUndo() => _pendingMessageMoves is { Count: > 0 };

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoMessageActionAsync()
    {
        var pending = _pendingMessageMoves;
        if (pending is null || pending.Count == 0)
        {
            return;
        }

        ClearUndo();
        var loc = LocalizationService.Instance;
        var touchedFolders = new HashSet<long>();
        var failed = false;
        var notFound = false;
        var restoredAny = false;
        Exception? lastError = null;
        try
        {
            foreach (var group in pending.GroupBy(move => (move.Account.Id, move.Destination.Id, move.Source.Id)))
            {
                var items = group.ToArray();
                var first = items[0];
                var moving = items.Select(item =>
                {
                    var clone = CloneMessage(item.Original);
                    clone.Id = 0;
                    clone.FolderId = item.Destination.Id;
                    clone.Uid = item.DestinationUid;
                    return clone;
                }).ToArray();

                IReadOnlyDictionary<uint, uint> restoredMap;
                try
                {
                    restoredMap = await MoveBackAsync(first, moving);
                }
                catch (Exception ex)
                {
                    failed = true;
                    lastError = ex;
                    _logger.LogWarning(ex, "Failed to undo a message move from {Source} to {Destination}",
                        first.Destination.FullName, first.Source.FullName);
                    continue;
                }

                touchedFolders.Add(first.Source.Id);
                touchedFolders.Add(first.Destination.Id);

                try
                {
                    var usedIds = new HashSet<long>();
                    var missing = new List<PendingMessageMove>();
                    foreach (var item in items)
                    {
                        if (restoredMap.TryGetValue(item.DestinationUid, out var uid) && uid != 0)
                        {
                            var restored = CloneMessage(item.Original);
                            restored.Id = 0;
                            restored.FolderId = item.Source.Id;
                            restored.Uid = uid;
                            await _store.UpsertMessageAsync(restored);
                            usedIds.Add(restored.Id);
                            restoredAny = true;
                        }
                        else
                        {
                            missing.Add(item);
                        }
                    }

                    if (missing.Count > 0)
                    {
                        await _mailService.SyncFolderAsync(first.Account, first.Source);
                        var candidates = await _store.GetMessagesAsync(first.Source.Id, null);
                        foreach (var item in missing)
                        {
                            var match = FindMatchingMessage(
                                candidates.Where(candidate => !usedIds.Contains(candidate.Id)), item.Original);
                            if (match is null)
                            {
                                notFound = true;
                                continue;
                            }

                            usedIds.Add(match.Id);
                            restoredAny = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed = true;
                    lastError = ex;
                    _logger.LogWarning(ex, "Restored messages on the server but could not update the local cache");
                }
                finally
                {
                    try
                    {
                        await _store.DeleteCachedMessagesAsync(first.Destination.Id,
                            items.Select(item => item.DestinationUid).Distinct().ToArray());
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        lastError = ex;
                        _logger.LogWarning(ex, "Could not remove restored messages from the destination cache");
                    }
                }
            }

            if (touchedFolders.Count > 0)
            {
                foreach (var folderId in touchedFolders)
                {
                    await _store.RefreshFolderCountsAsync(folderId);
                }

                var current = SelectedSidebarItem;
                await ReloadSidebarAsync(current?.IsUnified == true, current?.Folder?.Id);
                await LoadMessagesAsync(preserveSelection: true);
                ScheduleIndexUpdate();
            }

            if (!restoredAny && (failed || notFound))
            {
                StatusText = failed && lastError is not null
                    ? $"{loc["ErrorTitle"]}: {lastError.Message}"
                    : $"{loc["ErrorTitle"]}: {loc["UndoMessageNotFound"]}";
            }
            else if (failed || notFound)
            {
                StatusText = loc["UndoPartial"];
            }
            else
            {
                StatusText = loc["MessageRestored"];
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to undo the last message action");
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
    }

    private async Task<IReadOnlyDictionary<uint, uint>> MoveBackAsync(
        PendingMessageMove first, IReadOnlyList<MessageSummary> moving)
    {
        if (moving.Count == 1)
        {
            var uid = await _mailService.MoveMessageAsync(
                first.Account, first.Destination, first.Source, moving[0]);
            return uid is uint restoredUid
                ? new Dictionary<uint, uint> { [first.DestinationUid] = restoredUid }
                : new Dictionary<uint, uint>();
        }

        return await _mailService.MoveMessagesAsync(
            first.Account, first.Destination, first.Source, moving);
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
}
