using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.Views;
using Mail.Core.Domain;
using Microsoft.Extensions.Logging;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel
{
    private MessageListItem? _selectionAnchor;

    [ObservableProperty]
    private bool isSelecting;

    [ObservableProperty]
    private bool changingSelection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckedMessages))]
    private int checkedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllChecked))]
    private int checkedRows;

    public bool AllChecked => CheckedRows > 0 && CheckedRows == Messages.Count;

    public bool HasCheckedMessages => CheckedCount > 0;

    [RelayCommand]
    private void StartSelection() => IsSelecting = true;

    [RelayCommand]
    private void EndSelection()
    {
        _selectionAnchor = null;
        if (CheckedCount != 0)
            foreach (var row in Messages)
                row.IsChecked = false;
        CheckedRows = 0;
        CheckedCount = 0;
        IsSelecting = false;
    }

    [RelayCommand]
    private void CheckRow(MessageListItem row)
    {
        if (!IsSelecting || ChangingSelection) return;
        _selectionAnchor = row;
        SetRowChecked(row, !row.IsChecked);
    }

    [RelayCommand]
    private void CheckRange(MessageListItem row)
    {
        if (!IsSelecting || ChangingSelection) return;
        var index = Messages.IndexOf(row);
        if (index < 0) return;

        var anchor = _selectionAnchor ?? SelectedMessage ?? row;
        var start = Messages.IndexOf(anchor);
        if (start < 0)
        {
            anchor = row;
            start = index;
        }

        _selectionAnchor = anchor;
        for (var i = Math.Min(start, index); i <= Math.Max(start, index); i++)
            SetRowChecked(Messages[i], true);
    }

    private void SetRowChecked(MessageListItem row, bool check)
    {
        if (row.IsChecked == check) return;
        row.IsChecked = check;
        CheckedRows += check ? 1 : -1;
        CheckedCount += check ? row.BatchCount : -row.BatchCount;
    }

    [RelayCommand]
    private void CheckAll()
    {
        if (!IsSelecting || ChangingSelection) return;
        var check = !AllChecked;
        var count = 0;
        foreach (var row in Messages)
        {
            row.IsChecked = check;
            if (check) count += row.BatchCount;
        }
        CheckedRows = check ? Messages.Count : 0;
        CheckedCount = count;
    }

    [RelayCommand]
    private Task ApplySelectionAsync(MessageStateChange change) => RunBatchAsync(change, null);

    [RelayCommand]
    private Task MoveSelectionAsync(FolderRole destination) => RunBatchAsync(null, destination);

    private async Task<Dictionary<Guid, MailFolder>?> ChooseDestinationsAsync(
        IEnumerable<MessageListItem> sources, FolderRole role, int total)
    {
        var loc = LocalizationService.Instance;
        var targets = new Dictionary<Guid, MailFolder>();
        foreach (var group in sources.GroupBy(item => item.Account.Id))
        {
            var account = group.First().Account;
            var excluded = group.Select(item => item.Folder.Id).ToHashSet();
            var options = _folders.Values.Where(folder => folder.AccountId == account.Id &&
                !excluded.Contains(folder.Id) && (role == FolderRole.Other || folder.Role == role))
                .OrderBy(folder => folder.FullName).ToArray();
            if (options.Length == 0)
            {
                var key = role switch
                {
                    FolderRole.Trash => "BatchNoTrash",
                    FolderRole.Archive => "NoArchiveFolder",
                    _ => "NoMoveFolders"
                };
                StatusText = $"{account.EmailAddress} - {loc[key]}";
                return null;
            }

            var target = role == FolderRole.Other
                ? await MailChoiceWindow.SelectAsync($"{loc["MoveMessage"]} - {account.EmailAddress}",
                    loc["Move"], options, folder => folder.FullName)
                : options[0];
            if (target is null) return null;
            targets.Add(account.Id, target);
        }

        if (role == FolderRole.Trash &&
            !await DesktopDialogs.ConfirmAsync(loc.Format("BatchTrashConfirm", total), loc["Delete"]))
            return null;
        return targets;
    }

    private async Task RefreshBatchFolderAsync(long id)
    {
        if (await _store.GetFolderAsync(id) is { } updated && _folders.TryGetValue(id, out var cached))
        {
            cached.UnreadCount = updated.UnreadCount;
            cached.TotalCount = updated.TotalCount;
        }
    }

    private async Task<IReadOnlyList<PendingMessageMove>> ResolveBatchUndoAsync(
        IReadOnlyList<PendingBatchMove> batches)
    {
        var resolved = new List<PendingMessageMove>();
        var targetCache = new Dictionary<long, IReadOnlyList<MessageSummary>>();
        var usedByTarget = new Dictionary<long, HashSet<uint>>();
        foreach (var batch in batches)
        {
            if (!usedByTarget.TryGetValue(batch.Destination.Id, out var used))
            {
                used = [];
                usedByTarget[batch.Destination.Id] = used;
            }

            var destinationUids = new uint?[batch.Messages.Count];
            for (var index = 0; index < batch.Messages.Count; index++)
            {
                var original = batch.Messages[index];
                if (batch.DestinationUids.TryGetValue(original.Uid, out var mapped) && mapped != 0 && used.Add(mapped))
                {
                    destinationUids[index] = mapped;
                }
            }

            if (destinationUids.Any(uid => uid is null))
            {
                if (!targetCache.TryGetValue(batch.Destination.Id, out var candidates))
                {
                    candidates = await _store.GetMessagesAsync(batch.Destination.Id, null);
                    targetCache[batch.Destination.Id] = candidates;
                }

                for (var index = 0; index < batch.Messages.Count; index++)
                {
                    if (destinationUids[index] is not null)
                    {
                        continue;
                    }

                    var match = FindMatchingMessage(
                        candidates.Where(candidate => !used.Contains(candidate.Uid)), batch.Messages[index]);
                    if (match is null)
                    {
                        destinationUids[index] = null;
                        break;
                    }

                    used.Add(match.Uid);
                    destinationUids[index] = match.Uid;
                }
            }

            if (destinationUids.Any(uid => uid is null))
            {
                continue;
            }

            for (var index = 0; index < batch.Messages.Count; index++)
            {
                resolved.Add(new PendingMessageMove(
                    batch.Account, batch.Source, batch.Destination, batch.Messages[index], destinationUids[index]!.Value));
            }
        }

        return resolved;
    }

    private async Task RunBatchAsync(MessageStateChange? change, FolderRole? destination)
    {
        if (!IsSelecting || ChangingSelection || !HasCheckedMessages) return;
        ChangingSelection = true;
        var completed = 0;
        var total = CheckedCount;
        var loc = LocalizationService.Instance;
        try
        {
            // Snapshot only matching members, never unrelated replies included for context.
            var batches = Messages.Where(row => row.IsChecked).SelectMany(row => row.BatchMembers)
                .GroupBy(item => (Account: item.Account.Id, Folder: item.Folder.Id, item.Folder.UidValidity)).ToArray();
            var targets = destination is { } role
                ? await ChooseDestinationsAsync(batches.Select(batch => batch.First()), role, total)
                : null;
            if (destination.HasValue && (targets is null || !IsSelecting || _disposed)) return;

            ClearUndo();

            var movedTo = new Dictionary<long, (MailAccount Account, MailFolder Folder)>();
            var pendingBatches = new List<PendingBatchMove>();
            foreach (var batch in batches)
            {
                var first = batch.First();
                try
                {
                    var ids = batch.Select(item => item.Message.Id).ToArray();
                    if (targets is not null)
                    {
                        var target = targets[first.Account.Id];
                        var messages = batch.Select(item => item.Message).ToArray();
                        var snapshots = batch.Select(item => CloneMessage(item.Message)).ToArray();
                        var moved = await _mailService.MoveMessagesAsync(first.Account, first.Folder, target, messages);
                        movedTo[target.Id] = (first.Account, target);
                        completed += await Task.Run(() => _store.RemoveMovedMessagesAsync(first.Folder, ids));
                        pendingBatches.Add(new PendingBatchMove(first.Account, first.Folder, target, snapshots, moved));
                    }
                    else if (change is { } state)
                    {
                        var uids = batch.Select(item => item.Message.Uid).ToArray();
                        await _mailService.ChangeStateAsync(first.Account, first.Folder, uids, state);
                        completed += await Task.Run(() => _store.ChangeStateAsync(first.Folder, ids, state));
                    }
                    await RefreshBatchFolderAsync(first.Folder.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to update selected messages in folder {FolderId}", first.Folder.Id);
                }
            }

            var syncPending = false;
            foreach (var (account, folder) in movedTo.Values)
            {
                try
                {
                    await _mailService.SyncFolderAsync(account, folder);
                    await RefreshBatchFolderAsync(folder.Id);
                }
                catch (Exception ex)
                {
                    syncPending = true;
                    _logger.LogWarning(ex, "Destination folder sync pending for {FolderId}", folder.Id);
                }
            }
            if (movedTo.Count > 0)
            {
                ScheduleIndexUpdate();
                try
                {
                    var pendingMoves = await ResolveBatchUndoAsync(pendingBatches);
                    if (pendingMoves.Count > 0)
                    {
                        SetUndo(pendingMoves);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not prepare undo for the batch action");
                }
            }
            UpdateBadges();
            EndSelection();
            StatusText = loc.Format(completed == total ? "BatchDone" : "BatchPartial", completed, total);
            if (syncPending) StatusText += " " + loc["BatchSyncPending"];
            await LoadMessagesAsync(preserveSelection: true);
        }
        finally
        {
            ChangingSelection = false;
        }
    }
}
