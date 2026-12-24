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
    public async Task SetReadAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        await SetFlagAsync(account, folder, message, MessageFlags.Seen, isRead, cancellationToken);
    }

    public async Task SetFlaggedAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        bool isFlagged,
        CancellationToken cancellationToken = default)
    {
        await SetFlagAsync(account, folder, message, MessageFlags.Flagged, isFlagged, cancellationToken);
    }

    public async Task DeleteMessageAsync(
        MailAccount account,
        MailFolder folder,
        MailFolder? trashFolder,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        if (trashFolder is not null &&
            !string.Equals(trashFolder.FullName, folder.FullName, StringComparison.OrdinalIgnoreCase))
        {
            await MoveMessageAsync(account, folder, trashFolder, message, cancellationToken);
            return;
        }


        using var client = await ConnectImapAsync(account, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);

        try
        {
            EnsureCurrentUidValidity(folder, source);
            var uid = new UniqueId(message.Uid);
            await source.AddFlagsAsync(uid, MessageFlags.Deleted, true, cancellationToken);
            if (client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
            {
                await source.ExpungeAsync([uid], cancellationToken);
            }
        }
        finally
        {
            await source.CloseAsync(expunge: false, cancellationToken);
        }
    }

    public async Task<uint?> MoveMessageAsync(
        MailAccount account,
        MailFolder source,
        MailFolder destination,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        var uidMap = await MoveMessagesAsync(account, source, destination, [message], cancellationToken);
        return uidMap.TryGetValue(message.Uid, out var destinationUid) ? destinationUid : null;
    }

    public async Task<IReadOnlyDictionary<uint, uint>> MoveMessagesAsync(MailAccount account, MailFolder source,
        MailFolder destination, IReadOnlyList<MessageSummary> messages, CancellationToken cancellationToken = default)
    {
        if (source.AccountId != account.Id || destination.AccountId != account.Id ||
            messages.Count == 0 || messages.Any(message => message.AccountId != account.Id || message.FolderId != source.Id) ||
            string.Equals(source.FullName, destination.FullName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Select a different folder in the same account.");
        }

        using var client = await ConnectImapAsync(account, cancellationToken);
        var sourceFolder = client.GetFolder(source.FullName);
        var destinationFolder = client.GetFolder(destination.FullName);
        if (destinationFolder.Attributes.HasFlag(FolderAttributes.NoSelect))
        {
            throw new InvalidOperationException("The selected folder cannot contain messages.");
        }

        await sourceFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        EnsureCurrentUidValidity(source, sourceFolder);
        var uids = messages.Select(message => new UniqueId(message.Uid)).ToArray();
        var moved = await sourceFolder.MoveToAsync(uids, destinationFolder, cancellationToken);
        var mapping = new Dictionary<uint, uint>();
        for (var index = 0; index < moved.Count && index < moved.Source.Count && index < moved.Destination.Count; index++)
        {
            mapping[moved.Source[index].Id] = moved.Destination[index].Id;
        }

        return mapping;
    }

    private static void EnsureCurrentUidValidity(MailFolder cached, IMailFolder server)
    {
        if (cached.UidValidity != 0 && cached.UidValidity != server.UidValidity)
        {
            throw new InvalidOperationException("The folder changed on the server. Refresh it and try again.");
        }
    }

    private async Task SetFlagAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        MessageFlags flag,
        bool value,
        CancellationToken cancellationToken)
    {
        await SetFlagsAsync(account, folder, [new UniqueId(message.Uid)], flag, value, cancellationToken);
    }

    public Task ChangeStateAsync(MailAccount account, MailFolder folder, IReadOnlyList<uint> uids,
        MessageStateChange change, CancellationToken cancellationToken = default)
    {
        var flag = change is MessageStateChange.MarkRead or MessageStateChange.MarkUnread
            ? MessageFlags.Seen : MessageFlags.Flagged;
        return SetFlagsAsync(account, folder, uids.Select(uid => new UniqueId(uid)).ToArray(), flag,
            change is MessageStateChange.MarkRead or MessageStateChange.Flag, cancellationToken);
    }

    private async Task SetFlagsAsync(MailAccount account, MailFolder folder, IList<UniqueId> uids,
        MessageFlags flag, bool value, CancellationToken cancellationToken)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        await serverFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        EnsureCurrentUidValidity(folder, serverFolder);
        if (value)
            await serverFolder.AddFlagsAsync(uids, flag, silent: true, cancellationToken);
        else
            await serverFolder.RemoveFlagsAsync(uids, flag, silent: true, cancellationToken);
    }

}
