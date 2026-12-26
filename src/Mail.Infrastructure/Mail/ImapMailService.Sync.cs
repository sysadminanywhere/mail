using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Security;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;
using IMailService = Mail.Core.Abstractions.IMailService;
using IMailStore = Mail.Core.Abstractions.IMailStore;
using MailFolder = Mail.Core.Domain.MailFolder;
using MessageSummary = Mail.Core.Domain.MessageSummary;

namespace Mail.Infrastructure.Mail;

public sealed partial class ImapMailService
{
    public async Task SyncFolderAsync(
        MailAccount account,
        MailFolder folder,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {

        using var client = await ConnectImapAsync(account, cancellationToken);
        var quickResync = await TryEnableQuickResyncAsync(client, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        progress?.Report(new SyncProgress(account.Id, folder.DisplayName, 0, 1, 0));
        await SyncFolderCoreAsync(account, folder, serverFolder, progress, cancellationToken, false, quickResync, false);
        progress?.Report(new SyncProgress(account.Id, folder.DisplayName, 1, 1, 0));
    }

    private async Task<bool> TryEnableQuickResyncAsync(ImapClient client, CancellationToken cancellationToken)
    {
        if (!client.Capabilities.Contains(ImapCapability.QuickResync))
            return false;

        try
        {
            await client.EnableAsync(ImapFeatures.QuickResync, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is ImapCommandException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "IMAP server rejected enabling QRESYNC");
            return false;
        }
    }

    private async Task<int> SyncFolderCoreAsync(
        MailAccount account,
        MailFolder entity,
        IMailFolder serverFolder,
        IProgress<SyncProgress>? progress,
        CancellationToken cancellationToken,
        bool forceFullSync,
        bool quickResync,
        bool forceUidReconciliation)
    {
        await _folderSyncGate.WaitAsync(cancellationToken);
        try
        {
            var checkpoint = await _store.GetFolderAsync(entity.Id, cancellationToken)
                ?? throw new InvalidOperationException("The selected folder is no longer available.");
            if (!string.Equals(checkpoint.FullName, serverFolder.FullName, StringComparison.Ordinal))
                throw new InvalidOperationException("The folder was renamed during synchronization.");

            if (serverFolder.IsOpen)
                await serverFolder.CloseAsync(expunge: false, cancellationToken);
            await serverFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

            try
            {
                return await SyncOpenFolderAsync(account, checkpoint, serverFolder, progress, forceFullSync, quickResync, forceUidReconciliation, cancellationToken);
            }
            finally
            {
                if (serverFolder.IsOpen && !cancellationToken.IsCancellationRequested)
                    await serverFolder.CloseAsync(expunge: false, cancellationToken);
            }
        }
        finally
        {
            _folderSyncGate.Release();
        }
    }

    private async Task<int> SyncOpenFolderAsync(
        MailAccount account,
        MailFolder checkpoint,
        IMailFolder serverFolder,
        IProgress<SyncProgress>? progress,
        bool forceFullSync,
        bool quickResync,
        bool forceUidReconciliation,
        CancellationToken cancellationToken)
    {
        // Only checkpoint the state observed when opening the folder. Later changes can be replayed.
        var uidValidity = serverFolder.UidValidity;
        var serverMessageCount = serverFolder.Count;
        var uidNext = serverFolder.UidNext?.Id ?? 0;
        var modSeq = serverFolder.Supports(FolderFeature.ModSequences) ? serverFolder.HighestModSeq : 0;
        var reset = checkpoint.UidValidity != 0 && checkpoint.UidValidity != uidValidity;
        var sameGeneration = checkpoint.UidValidity == uidValidity && uidValidity != 0;
        var firstNewUid = account.IsEnabled && checkpoint.Role == FolderRole.Inbox && sameGeneration
            ? checkpoint.UidNext : 0;
        var now = DateTimeOffset.UtcNow;
        var interval = quickResync && modSeq > 0 && checkpoint.HighestModSeq > 0
            ? QuickResyncFullSyncInterval : FullSyncInterval;
        var periodicFullSync = checkpoint.LastFullSyncAt is not { } lastFull || now - lastFull >= interval;
        var fullSync = forceFullSync || !sameGeneration || checkpoint.UidNext == 0 ||
            uidNext < checkpoint.UidNext || modSeq < checkpoint.HighestModSeq ||
            (modSeq > 0 && checkpoint.HighestModSeq == 0) || periodicFullSync;

        var reconcileUids = fullSync || forceUidReconciliation || checkpoint.ServerMessageCount is null ||
            serverMessageCount < checkpoint.ServerMessageCount;

        var missingReferences = sameGeneration && checkpoint.Role is (FolderRole.Inbox or FolderRole.Sent)
            ? (await _store.GetCachedMessageUidsAsync(checkpoint.Id, cancellationToken, missingThreadReferences: true)).ToHashSet()
            : [];
        if (!reconcileUids && modSeq == checkpoint.HighestModSeq && uidNext == checkpoint.UidNext && missingReferences.Count == 0)
            return 0;

        var stored = (await _store.GetCachedMessageUidsAsync(checkpoint.Id, cancellationToken)).ToHashSet();
        if (reset || (checkpoint.UidValidity == 0 && stored.Count == 0))
        {
            await _store.PrepareFolderSyncAsync(checkpoint.Id, uidValidity, reset, cancellationToken);
            if (reset)
                stored.Clear();
        }

        // Old interrupted syncs can have messages without a known UID validity. Revalidate them once.
        var cached = sameGeneration ? stored : [];

        HashSet<uint> removed = [];
        HashSet<UniqueId> pending = [];
        if (reconcileUids)
        {
            var allUids = await serverFolder.SearchAsync(SearchQuery.NotDeleted, cancellationToken);
            var serverUids = allUids.Select(uid => uid.Id).ToHashSet();
            removed.UnionWith(stored.Where(uid => !serverUids.Contains(uid)));
            pending.UnionWith(allUids.Where(uid => !cached.Contains(uid.Id)));

            if (fullSync)
            {
                var existing = allUids.Where(uid => cached.Contains(uid.Id)).ToArray();
                await RefreshCachedFlagsAsync(account, checkpoint, serverFolder, uidValidity, existing, missingReferences, removed, progress, cancellationToken);
            }
        }

        if (!fullSync)
        {
            if (modSeq > checkpoint.HighestModSeq && checkpoint.HighestModSeq > 0 && checkpoint.UidNext > 1)
            {
                var oldUids = new UniqueIdRange(UniqueId.MinValue, new UniqueId(checkpoint.UidNext - 1));
                var request = new FetchRequest(MessageSummaryItems.Flags) { ChangedSince = checkpoint.HighestModSeq };
                IList<IMessageSummary>? changed = null;
                serverFolder.MessagesVanished += OnVanished;
                try
                {
                    changed = await serverFolder.FetchAsync(oldUids, request, cancellationToken);
                }
                catch (ImapCommandException ex)
                {
                    _logger.LogDebug(ex, "IMAP server rejected requesting changed flags for {Folder}", checkpoint.FullName);
                }
                finally
                {
                    serverFolder.MessagesVanished -= OnVanished;
                }

                if (changed is null)
                    return await SyncOpenFolderAsync(account, checkpoint, serverFolder, progress, true, quickResync, forceUidReconciliation, cancellationToken);

                var updates = new List<(uint Uid, bool? IsRead, bool? IsFlagged, string? ThreadReferences)>();
                foreach (var summary in changed)
                {
                    if (!summary.UniqueId.IsValid || summary.UniqueId.Id >= checkpoint.UidNext || summary.Flags is not { } flags)
                        continue;

                    var uid = summary.UniqueId.Id;
                    if (flags.HasFlag(MessageFlags.Deleted))
                        removed.Add(uid);
                    else if (!cached.Contains(uid))
                        pending.Add(summary.UniqueId);
                    else
                        updates.Add((uid, flags.HasFlag(MessageFlags.Seen), flags.HasFlag(MessageFlags.Flagged), null));
                }

                await _store.UpdateCachedMessagesAsync(checkpoint.Id, uidValidity, updates, cancellationToken);
            }

            if (!reconcileUids && uidNext > checkpoint.UidNext)
            {
                var newRange = new UniqueIdRange(new UniqueId(checkpoint.UidNext), new UniqueId(uidNext - 1));
                var newUids = await serverFolder.SearchAsync(SearchQuery.NotDeleted.And(SearchQuery.Uids(newRange)), cancellationToken);
                pending.UnionWith(newUids);
                var live = newUids.Select(uid => uid.Id).ToHashSet();
                removed.UnionWith(stored.Where(uid => uid >= checkpoint.UidNext && uid < uidNext && !live.Contains(uid)));
            }

            // A partial header response is retried independently of flag changes.
            var needHeaders = missingReferences.Where(uid => !removed.Contains(uid)).Select(uid => new UniqueId(uid)).ToArray();
            await RefreshCachedFlagsAsync(account, checkpoint, serverFolder, uidValidity, needHeaders, missingReferences, removed, progress, cancellationToken);
        }

        var newUnreadCount = await FetchPendingMessagesAsync(account, checkpoint, serverFolder,
            pending.Where(uid => !removed.Contains(uid.Id)).OrderBy(uid => uid.Id).ToArray(),
            firstNewUid, stored, removed, progress, cancellationToken);

        var removedCached = removed.Where(stored.Contains).ToArray();
        if (removedCached.Length > 0)
            await _store.DeleteCachedMessagesAsync(checkpoint.Id, removedCached, cancellationToken);

        await _store.RefreshFolderCountsAsync(checkpoint.Id, cancellationToken);
        await _store.UpdateFolderSyncStateAsync(checkpoint.Id, uidValidity, uidNext, modSeq, now, fullSync, serverMessageCount, cancellationToken);
        return newUnreadCount;

        void OnVanished(object? sender, MessagesVanishedEventArgs args) =>
            removed.UnionWith(args.UniqueIds.Select(uid => uid.Id));
    }

    private async Task RefreshCachedFlagsAsync(
        MailAccount account,
        MailFolder folder,
        IMailFolder serverFolder,
        uint uidValidity,
        IReadOnlyList<UniqueId> existing,
        HashSet<uint> missingReferences,
        HashSet<uint> removed,
        IProgress<SyncProgress>? progress,
        CancellationToken cancellationToken)
    {
        var updates = new List<(uint Uid, bool? IsRead, bool? IsFlagged, string? ThreadReferences)>();
        var checkedCount = 0;
        foreach (var group in existing.GroupBy(uid => missingReferences.Contains(uid.Id)))
        {
            var updateRequest = group.Key
                ? new FetchRequest(MessageSummaryItems.Flags, [HeaderId.InReplyTo, HeaderId.References])
                : new FetchRequest(MessageSummaryItems.Flags);
            foreach (var chunk in group.Chunk(FetchChunkSize))
            {
                progress?.Report(new SyncProgress(account.Id, folder.DisplayName, 0, 1, checkedCount, existing.Count, CheckingFlags: true));
                var requested = chunk.ToHashSet();
                var summaries = await serverFolder.FetchAsync(chunk, updateRequest, cancellationToken);
                var complete = summaries.Where(summary => requested.Contains(summary.UniqueId) && summary.Flags.HasValue).ToArray();
                await ReconcileMissingUidsAsync(serverFolder, chunk, complete.Select(summary => summary.UniqueId),
                    removed, cancellationToken);
                foreach (var summary in complete)
                {
                    if (summary.Flags.GetValueOrDefault().HasFlag(MessageFlags.Deleted))
                    {
                        removed.Add(summary.UniqueId.Id);
                        continue;
                    }

                    updates.Add((summary.UniqueId.Id, summary.Flags?.HasFlag(MessageFlags.Seen),
                        summary.Flags?.HasFlag(MessageFlags.Flagged),
                        group.Key && summary.Headers is { } headers ? GetThreadReferences(headers) : null));
                }
                checkedCount += chunk.Length;
            }
        }

        await _store.UpdateCachedMessagesAsync(folder.Id, uidValidity, updates, cancellationToken);
    }

    private async Task<int> FetchPendingMessagesAsync(
        MailAccount account,
        MailFolder folder,
        IMailFolder serverFolder,
        IReadOnlyList<UniqueId> pending,
        uint firstNewUid,
        HashSet<uint> stored,
        HashSet<uint> removed,
        IProgress<SyncProgress>? progress,
        CancellationToken cancellationToken)
    {
        var request = new FetchRequest(
            MessageSummaryItems.Envelope
            | MessageSummaryItems.Flags
            | MessageSummaryItems.Size
            | MessageSummaryItems.BodyStructure
            | MessageSummaryItems.PreviewText
            | MessageSummaryItems.References);

        var fetched = 0;
        var newUnreadCount = 0;
        if (pending.Count > 0)
            progress?.Report(new SyncProgress(account.Id, folder.DisplayName, 0, 1, 0, pending.Count));

        foreach (var chunk in pending.Chunk(FetchChunkSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requested = chunk.ToHashSet();
            var summaries = await serverFolder.FetchAsync(chunk, request, cancellationToken);
            var complete = summaries.Where(summary => requested.Contains(summary.UniqueId) && summary.Flags.HasValue &&
                (summary.Envelope is not null || summary.Flags.Value.HasFlag(MessageFlags.Deleted))).ToArray();
            await ReconcileMissingUidsAsync(serverFolder, chunk, complete.Select(summary => summary.UniqueId),
                removed, cancellationToken);

            removed.UnionWith(complete.Where(summary => summary.Flags.GetValueOrDefault().HasFlag(MessageFlags.Deleted))
                .Select(summary => summary.UniqueId.Id));
            var messages = complete
                .Where(summary => !removed.Contains(summary.UniqueId.Id))
                .OrderBy(summary => summary.UniqueId.Id)
                .Select(summary => MapSummary(account, folder, summary)).ToArray();
            await _store.UpsertMessagesAsync(messages, cancellationToken);
            fetched += messages.Length;
            if (firstNewUid > 0)
                newUnreadCount += messages.Count(message => message.Uid >= firstNewUid &&
                    !message.IsRead && !stored.Contains(message.Uid));

            progress?.Report(new SyncProgress(account.Id, folder.DisplayName, 0, 1, fetched, pending.Count));
        }

        return newUnreadCount;
    }

    private static async Task ReconcileMissingUidsAsync(
        IMailFolder serverFolder, UniqueId[] requested, IEnumerable<UniqueId> complete, HashSet<uint> removed,
        CancellationToken cancellationToken)
    {
        var missing = requested.Except(complete).ToArray();
        if (missing.Length == 0)
            return;

        var stillPresent = await serverFolder.SearchAsync(SearchQuery.NotDeleted.And(SearchQuery.Uids(missing)), cancellationToken);
        if (stillPresent.Count > 0)
            throw new InvalidOperationException("The server returned incomplete mail summaries. Synchronization will retry.");

        removed.UnionWith(missing.Select(uid => uid.Id));
    }

    private static MessageSummary MapSummary(
        MailAccount account,
        MailFolder folder,
        IMessageSummary summary)
    {
        var envelope = summary.Envelope;
        var from = envelope?.From?.Mailboxes.FirstOrDefault();
        var to = FormatAddresses(envelope?.To);
        var cc = FormatAddresses(envelope?.Cc);

        var preview = summary.PreviewText ?? string.Empty;
        preview = Regex.Replace(preview, @"\s+", " ").Trim();

        return new MessageSummary
        {
            AccountId = account.Id,
            FolderId = folder.Id,
            Uid = summary.UniqueId.Id,
            MessageId = envelope?.MessageId,
            ThreadReferences = GetThreadReferences(summary),
            Subject = envelope?.Subject ?? string.Empty,
            FromName = from?.Name ?? string.Empty,
            FromAddress = from?.Address ?? string.Empty,
            ToAddresses = to,
            CcAddresses = cc,
            Date = envelope?.Date ?? summary.InternalDate ?? DateTimeOffset.UtcNow,
            Preview = preview,
            IsRead = summary.Flags?.HasFlag(MessageFlags.Seen) == true,
            IsFlagged = summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
            HasAttachments = HasAttachments(summary),
            Size = summary.Size ?? 0,
        };
    }

}
