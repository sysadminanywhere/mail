using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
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

public sealed class ImapMailService : IMailService
{
    private const int FetchChunkSize = 100;
    private const long MaxCachedAttachmentSize = 25 * 1024 * 1024;

    private readonly IMailStore _store;
    private readonly ICredentialStore _credentials;
    private readonly ILogger<ImapMailService> _logger;

    public ImapMailService(
        IMailStore store,
        ICredentialStore credentials,
        ILogger<ImapMailService> logger)
    {
        _store = store;
        _credentials = credentials;
        _logger = logger;
    }

    public async Task<long> CreateFolderAsync(MailAccount account, string name, CancellationToken cancellationToken = default)
    {
        var password = await GetPasswordAsync(account.Id, cancellationToken);
        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var root = client.GetFolder(client.PersonalNamespaces.FirstOrDefault()
            ?? throw new InvalidOperationException("The server did not provide a personal folder namespace."));
        ValidateFolderName(name, root.DirectorySeparator);
        var folder = await root.CreateAsync(name, isMessageFolder: true, cancellationToken)
            ?? throw new InvalidOperationException("The server did not return the new folder.");
        return await _store.SaveFolderAsync(new MailFolder
        {
            AccountId = account.Id,
            FullName = folder.FullName,
            DisplayName = folder.Name,
            Role = DetectRole(folder),
        }, cancellationToken);
    }

    public async Task RenameFolderAsync(MailAccount account, MailFolder folder, string name,
        CancellationToken cancellationToken = default)
    {
        if (folder.AccountId != account.Id || folder.Role != FolderRole.Other)
        {
            throw new InvalidOperationException("Select a regular folder in this account.");
        }

        var password = await GetPasswordAsync(account.Id, cancellationToken);
        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        if (DetectRole(serverFolder) != FolderRole.Other)
        {
            throw new InvalidOperationException("The server marks this folder as a special folder.");
        }

        var separator = serverFolder.DirectorySeparator;
        ValidateFolderName(name, separator);
        var oldPath = serverFolder.FullName;
        var separatorIndex = separator == '\0' ? -1 : oldPath.LastIndexOf(separator);
        var parent = serverFolder.ParentFolder
                     ?? (separatorIndex > 0
                         ? client.GetFolder(oldPath[..separatorIndex])
                         : client.GetFolder(client.PersonalNamespaces.FirstOrDefault()
                             ?? throw new InvalidOperationException("The server did not provide a personal folder namespace.")));
        await serverFolder.RenameAsync(parent, name, cancellationToken);
        await _store.RenameFolderTreeAsync(account.Id, folder.FullName, serverFolder.FullName,
            serverFolder.Name, separator, cancellationToken);
    }

    private static void ValidateFolderName(string name, char separator)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            separator != '\0' && name.Contains(separator))
        {
            throw new ArgumentException("Enter a folder name without the server's folder separator.", nameof(name));
        }
    }

    public async Task<MailConnectionTestResult> TestAccountAsync(
        MailAccount account,
        string password,
        CancellationToken cancellationToken = default)
    {
        var imapOk = false;
        var smtpOk = false;
        var errors = new List<string>();

        try
        {
            using var client = new ImapClient { Timeout = 30000 };
            await client.ConnectAsync(
                account.ImapHost,
                account.ImapPort,
                Security(account.ImapUseSsl),
                cancellationToken);
            await client.AuthenticateAsync(account.UserName, password, cancellationToken);
            await client.DisconnectAsync(quit: true, cancellationToken);
            imapOk = true;
        }
        catch (Exception ex)
        {
            errors.Add($"IMAP: {ex.Message}");
        }

        try
        {
            using var client = new SmtpClient { Timeout = 30000 };
            await client.ConnectAsync(
                account.SmtpHost,
                account.SmtpPort,
                Security(account.SmtpUseSsl),
                cancellationToken);
            await client.AuthenticateAsync(account.UserName, password, cancellationToken);
            await client.DisconnectAsync(quit: true, cancellationToken);
            smtpOk = true;
        }
        catch (Exception ex)
        {
            errors.Add($"SMTP: {ex.Message}");
        }

        return new MailConnectionTestResult(
            imapOk,
            smtpOk,
            errors.Count == 0 ? null : string.Join(Environment.NewLine, errors));
    }

    public async Task<AccountSyncResult> SyncAccountAsync(
        MailAccount account,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var password = await GetPasswordAsync(account.Id, cancellationToken);

        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var cachedFolders = await _store.GetFoldersAsync(account.Id, cancellationToken);
        var serverFolders = await GetServerFoldersAsync(client, cancellationToken);
        var folders = new List<(IMailFolder Server, MailFolder Entity)>();

        foreach (var serverFolder in serverFolders)
        {
            var entity = await _store.GetFolderByFullNameAsync(
                             account.Id,
                             serverFolder.FullName,
                             cancellationToken)
                         ?? new MailFolder
                         {
                             AccountId = account.Id,
                             FullName = serverFolder.FullName,
                         };

            entity.DisplayName = serverFolder.Name;
            entity.Role = DetectRole(serverFolder);
            await _store.SaveFolderAsync(entity, cancellationToken);
            folders.Add((serverFolder, entity));
        }

        if (client.PersonalNamespaces.Count > 0)
        {
            var currentNames = serverFolders.Select(folder => folder.FullName).ToHashSet(StringComparer.Ordinal);
            var removed = cachedFolders.Where(folder => !currentNames.Contains(folder.FullName))
                .Select(folder => folder.Id).ToArray();
            if (removed.Length > 0)
            {
                await _store.DeleteCachedFoldersAsync(account.Id, removed, cancellationToken);
            }
        }

        var syncable = folders
            .OrderBy(x => x.Entity.Role == FolderRole.Inbox ? 0 : 1)
            .ThenBy(x => x.Entity.DisplayName)
            .ToList();

        var done = 0;
        var newUnreadCount = 0;
        var failedFolders = new List<string>();
        foreach (var (serverFolder, entity) in syncable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new SyncProgress(account.Id, entity.DisplayName, done, syncable.Count, 0));

            try
            {
                newUnreadCount += await SyncFolderCoreAsync(
                    account,
                    entity,
                    serverFolder,
                    progress,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One broken folder must not stop the whole account sync.
                failedFolders.Add(entity.DisplayName);
                _logger.LogWarning(ex, "Failed to sync folder {Folder} for {Account}", entity.FullName, account.EmailAddress);
            }

            done++;
        }

        progress?.Report(new SyncProgress(account.Id, string.Empty, done, syncable.Count, 0));
        return new AccountSyncResult(newUnreadCount, failedFolders);
    }

    public async Task SyncFolderAsync(
        MailAccount account,
        MailFolder folder,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var password = await GetPasswordAsync(account.Id, cancellationToken);

        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        progress?.Report(new SyncProgress(account.Id, folder.DisplayName, 0, 1, 0));
        await SyncFolderCoreAsync(account, folder, serverFolder, progress, cancellationToken);
        progress?.Report(new SyncProgress(account.Id, folder.DisplayName, 1, 1, 0));
    }

    public async Task<MessageBody> FetchBodyAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        var password = await GetPasswordAsync(account.Id, cancellationToken);

        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        await serverFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        try
        {
            EnsureCurrentUidValidity(folder, serverFolder);
            var mime = await serverFolder.GetMessageAsync(new UniqueId(message.Uid), cancellationToken);
            return new MessageBody
            {
                MessageId = message.Id,
                Html = mime.HtmlBody,
                Text = mime.TextBody,
                ReplyInfo = BuildReplyInfo(account, message, mime.Headers),
                Attachments = await SaveAttachmentsAsync(message.Id, mime, cancellationToken),
                AttachmentsLoaded = true,
                InlineImagesLoaded = true,
            };
        }
        finally
        {
            await serverFolder.CloseAsync(expunge: false, cancellationToken);
        }
    }

    public async Task DownloadMessageAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        var password = await GetPasswordAsync(account.Id, cancellationToken);
        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureCurrentUidValidity(folder, source);
        await using var stream = await source.GetStreamAsync(new UniqueId(message.Uid), cancellationToken);
        await stream.CopyToAsync(destination, cancellationToken);
    }

    public async Task DownloadAttachmentAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        MailAttachment attachment,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        var password = await GetPasswordAsync(account.Id, cancellationToken);
        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureCurrentUidValidity(folder, source);
        var uid = new UniqueId(message.Uid);

        MimePart? part;
        if (attachment.PartSpecifier is { Length: > 0 } partSpecifier && source is IImapFolder imapFolder)
        {
            part = await imapFolder.GetBodyPartAsync(uid, partSpecifier, cancellationToken) as MimePart;
        }
        else
        {
            // Older cached metadata does not identify a MIME part. Reject ambiguous matches.
            var mime = await source.GetMessageAsync(uid, cancellationToken);
            var matches = mime.Attachments.OfType<MimePart>()
                .Where(candidate => MatchesAttachment(candidate, attachment))
                .Take(2)
                .ToArray();
            part = matches.Length == 1 ? matches[0] : null;
        }

        if (part?.Content is null || !MatchesAttachment(part, attachment))
        {
            throw new InvalidOperationException("The selected attachment could not be identified on the server.");
        }

        await part.Content.DecodeToAsync(destination, cancellationToken);
    }

    private static bool MatchesAttachment(MimePart part, MailAttachment attachment) =>
        string.Equals(part.ContentType.MimeType, attachment.ContentType, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(part.ContentId?.Trim('<', '>'), attachment.ContentId, StringComparison.Ordinal) &&
        (string.IsNullOrWhiteSpace(part.FileName)
            ? attachment.FileName.StartsWith("attachment-", StringComparison.Ordinal)
            : string.Equals(SanitizeFileName(part.FileName), attachment.FileName, StringComparison.Ordinal));

    public async Task<MailReplyInfo> GetReplyInfoAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        var password = await GetPasswordAsync(account.Id, cancellationToken);
        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureCurrentUidValidity(folder, source);
        var headers = await source.GetHeadersAsync(new UniqueId(message.Uid), cancellationToken);
        return BuildReplyInfo(account, message, headers);
    }

    private static MailReplyInfo BuildReplyInfo(MailAccount account, MessageSummary message, HeaderList headers)
    {
        var replyTo = new InternetAddressList(ReadAddresses(HeaderId.ReplyTo));
        if (replyTo.Count == 0)
        {
            replyTo.AddRange(ReadAddresses(HeaderId.From));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { account.EmailAddress };
        var to = new InternetAddressList(replyTo.Mailboxes.Concat(ReadAddresses(HeaderId.To))
            .Where(address => seen.Add(address.Address)));
        var cc = new InternetAddressList(ReadAddresses(HeaderId.Cc).Where(address => seen.Add(address.Address)));

        var parentId = headers[HeaderId.MessageId] is { } messageId
            ? MimeUtils.ParseMessageId(messageId) ?? message.MessageId
            : message.MessageId;
        var references = ReadMessageIds(HeaderId.References).ToArray();
        if (references.Length == 0 && ReadMessageIds(HeaderId.InReplyTo).Take(2).ToArray() is [var priorId])
        {
            references = [priorId];
        }

        var thread = string.IsNullOrWhiteSpace(parentId) ? null : new MailReplyThread(parentId, references);
        return new MailReplyInfo(replyTo.ToString(false), to.ToString(false), cc.ToString(false), thread);

        IEnumerable<MailboxAddress> ReadAddresses(HeaderId id) =>
            headers[id] is { } value && InternetAddressList.TryParse(value, out var addresses) ? addresses.Mailboxes : [];

        IEnumerable<string> ReadMessageIds(HeaderId id) =>
            headers[id] is { } value ? MimeUtils.EnumerateReferences(value) : [];
    }

    private async Task<List<MailAttachment>> SaveAttachmentsAsync(
        long messageId,
        MimeMessage mime,
        CancellationToken cancellationToken)
    {
        var attachments = new List<MailAttachment>();
        var index = 0;
        var partSpecifiers = new Dictionary<MimeEntity, string>(ReferenceEqualityComparer.Instance);
        using (var iterator = new MimeIterator(mime))
        {
            while (iterator.MoveNext())
            {
                partSpecifiers[iterator.Current] = iterator.PathSpecifier;
            }
        }

        var inlineImages = partSpecifiers.Keys.OfType<MimePart>()
            .Where(part => !string.IsNullOrEmpty(part.ContentId) &&
                           part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase));
        var parts = mime.Attachments.OfType<MimePart>().Concat(inlineImages).Distinct();
        foreach (var part in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileName = string.IsNullOrWhiteSpace(part.FileName)
                ? $"attachment-{++index}"
                : SanitizeFileName(part.FileName);

            var contentId = part.ContentId;
            var attachment = new MailAttachment
            {
                FileName = fileName,
                ContentType = part.ContentType.MimeType,
                Size = part.ContentDisposition?.Size ?? 0,
                IsInline = string.Equals(
                               part.ContentDisposition?.Disposition,
                               "inline",
                               StringComparison.OrdinalIgnoreCase)
                           || !string.IsNullOrEmpty(contentId),
                ContentId = contentId?.Trim('<', '>'),
                PartSpecifier = partSpecifiers.GetValueOrDefault(part),
            };

            if (part.Content?.Stream is { CanSeek: true, Length: <= MaxCachedAttachmentSize } &&
                attachment.Size <= MaxCachedAttachmentSize)
            {
                try
                {
                    var directory = Path.Combine(
                        AppPaths.AttachmentsDirectory,
                        messageId.ToString(CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(directory);

                    var path = Path.Combine(directory, MakeUniqueFileName(directory, fileName));
                    await using (var stream = File.Create(path))
                    {
                        await part.Content.DecodeToAsync(stream, cancellationToken);
                    }

                    attachment.LocalPath = path;
                    attachment.Size = new FileInfo(path).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not cache attachment {File} for message {MessageId}", fileName, messageId);
                }
            }

            attachments.Add(attachment);
        }

        return attachments;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(invalid.Contains(ch) ? '_' : ch);
        }

        var result = builder.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(result))
        {
            return "attachment";
        }

        if (result.Length > 120)
        {
            var extension = Path.GetExtension(result);
            if (extension.Length > 20)
            {
                extension = string.Empty;
            }

            result = string.Concat(result.AsSpan(0, 120 - extension.Length), extension);
        }

        return result;
    }

    private static string MakeUniqueFileName(string directory, string fileName)
    {
        if (!File.Exists(Path.Combine(directory, fileName)))
        {
            return fileName;
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{name} ({i}){extension}";
            if (!File.Exists(Path.Combine(directory, candidate)))
            {
                return candidate;
            }
        }

        return $"{Guid.NewGuid():N}{extension}";
    }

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

        var password = await GetPasswordAsync(account.Id, cancellationToken);

        using var client = await ConnectImapAsync(account, password, cancellationToken);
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

    public async Task MoveMessageAsync(
        MailAccount account,
        MailFolder source,
        MailFolder destination,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        if (source.AccountId != account.Id || destination.AccountId != account.Id ||
            message.AccountId != account.Id || message.FolderId != source.Id ||
            string.Equals(source.FullName, destination.FullName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Select a different folder in the same account.");
        }

        var password = await GetPasswordAsync(account.Id, cancellationToken);
        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var sourceFolder = client.GetFolder(source.FullName);
        var destinationFolder = client.GetFolder(destination.FullName);
        if (destinationFolder.Attributes.HasFlag(FolderAttributes.NoSelect))
        {
            throw new InvalidOperationException("The selected folder cannot contain messages.");
        }

        await sourceFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        EnsureCurrentUidValidity(source, sourceFolder);
        await sourceFolder.MoveToAsync(new UniqueId(message.Uid), destinationFolder, cancellationToken);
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
        var password = await GetPasswordAsync(account.Id, cancellationToken);

        using var client = await ConnectImapAsync(account, password, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        await serverFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        EnsureCurrentUidValidity(folder, serverFolder);
        var uid = new UniqueId(message.Uid);
        if (value)
        {
            await serverFolder.AddFlagsAsync(uid, flag, silent: true, cancellationToken);
        }
        else
        {
            await serverFolder.RemoveFlagsAsync(uid, flag, silent: true, cancellationToken);
        }
    }

    private async Task<int> SyncFolderCoreAsync(
        MailAccount account,
        MailFolder entity,
        IMailFolder serverFolder,
        IProgress<SyncProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (serverFolder.IsOpen)
        {
            await serverFolder.CloseAsync(expunge: false, cancellationToken);
        }

        await serverFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        try
        {
            var uidValidity = serverFolder.UidValidity;
            var reset = entity.UidValidity != 0 && entity.UidValidity != uidValidity;
            var firstNewUid = account.IsEnabled && entity.Role == FolderRole.Inbox &&
                              !reset && entity.UidValidity != 0 ? entity.UidNext : 0;
            var stored = (await _store.GetCachedMessageUidsAsync(entity.Id, cancellationToken)).ToHashSet();
            if (reset)
                _logger.LogInformation("UIDVALIDITY changed for {Folder}, resetting cache", entity.FullName);

            // Old interrupted syncs can have messages without a known UID validity. Revalidate those
            // once before marking their UIDs as safe to reuse. New batches can resume immediately.
            if (reset || (entity.UidValidity == 0 && stored.Count == 0))
            {
                await _store.PrepareFolderSyncAsync(entity.Id, uidValidity, reset, cancellationToken);
                entity.UidValidity = uidValidity;
                entity.UidNext = 0;
                if (reset)
                    stored.Clear();
            }

            var cached = entity.UidValidity == uidValidity && uidValidity != 0 ? stored : new HashSet<uint>();
            var allUids = await serverFolder.SearchAsync(SearchQuery.NotDeleted, cancellationToken);
            // Only inbox and sent messages are used for conversations in the unified inbox.
            var missingReferences = cached.Count > 0 && entity.Role is (FolderRole.Inbox or FolderRole.Sent)
                ? (await _store.GetCachedMessageUidsAsync(entity.Id, cancellationToken, missingThreadReferences: true)).ToHashSet()
                : [];
            var pending = allUids.Where(uid => !cached.Contains(uid.Id)).ToArray();
            if (cached.Count > 0)
            {
                var existing = allUids.Where(uid => cached.Contains(uid.Id)).ToArray();
                var updates = new List<(uint Uid, bool? IsRead, bool? IsFlagged, string? ThreadReferences)>();
                var checkedCount = 0;
                foreach (var group in existing.GroupBy(uid => missingReferences.Contains(uid.Id)))
                {
                    var updateRequest = group.Key
                        ? new FetchRequest(MessageSummaryItems.Flags, [HeaderId.InReplyTo, HeaderId.References])
                        : new FetchRequest(MessageSummaryItems.Flags);
                    foreach (var chunk in group.Chunk(FetchChunkSize))
                    {
                        progress?.Report(new SyncProgress(account.Id, entity.DisplayName, 0, 1, checkedCount, existing.Length, CheckingFlags: true));
                        var summaries = await serverFolder.FetchAsync(chunk, updateRequest, cancellationToken);
                        updates.AddRange(summaries.Select(summary => (
                            summary.UniqueId.Id,
                            summary.Flags?.HasFlag(MessageFlags.Seen),
                            summary.Flags?.HasFlag(MessageFlags.Flagged),
                            group.Key && summary.Headers is { } headers ? GetThreadReferences(headers) : null)));
                        checkedCount += chunk.Length;
                    }
                }

                await _store.UpdateCachedMessagesAsync(entity.Id, uidValidity, updates, cancellationToken);
            }

            var request = new FetchRequest(
                MessageSummaryItems.Envelope
                | MessageSummaryItems.Flags
                | MessageSummaryItems.Size
                | MessageSummaryItems.BodyStructure
                | MessageSummaryItems.PreviewText
                | MessageSummaryItems.References);

            var fetched = 0;
            var newUnreadCount = 0;
            if (pending.Length > 0)
                progress?.Report(new SyncProgress(account.Id, entity.DisplayName, 0, 1, 0, pending.Length));

            foreach (var chunk in pending.Chunk(FetchChunkSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var summaries = await serverFolder.FetchAsync(chunk, request, cancellationToken);
                var messages = summaries.OrderBy(summary => summary.UniqueId.Id)
                    .Select(summary => MapSummary(account, entity, summary)).ToArray();
                await _store.UpsertMessagesAsync(messages, cancellationToken);
                fetched += messages.Length;
                if (firstNewUid > 0)
                    newUnreadCount += summaries.Count(summary => summary.UniqueId.Id >= firstNewUid &&
                        summary.Flags.HasValue && !summary.Flags.Value.HasFlag(MessageFlags.Seen));

                progress?.Report(new SyncProgress(account.Id, entity.DisplayName, 0, 1, fetched, pending.Length));
            }

            if (stored.Count > 0)
            {
                var serverUids = allUids.Select(uid => uid.Id).ToHashSet();
                var removed = stored.Where(uid => !serverUids.Contains(uid)).ToArray();
                if (removed.Length > 0)
                    await _store.DeleteCachedMessagesAsync(entity.Id, removed, cancellationToken);
            }

            await _store.RefreshFolderCountsAsync(entity.Id, cancellationToken);
            await _store.UpdateFolderSyncStateAsync(
                entity.Id,
                serverFolder.UidValidity,
                serverFolder.UidNext?.Id ?? 0,
                DateTimeOffset.UtcNow,
                cancellationToken);

            var refreshed = await _store.GetFolderAsync(entity.Id, cancellationToken);
            if (refreshed is not null)
            {
                entity.UidValidity = refreshed.UidValidity;
                entity.UidNext = refreshed.UidNext;
                entity.UnreadCount = refreshed.UnreadCount;
                entity.TotalCount = refreshed.TotalCount;
                entity.LastSyncedAt = refreshed.LastSyncedAt;
            }

            return newUnreadCount;
        }
        finally
        {
            await serverFolder.CloseAsync(expunge: false, cancellationToken);
        }
    }

    private static MessageSummary MapSummary(
        MailAccount account,
        MailFolder folder,
        IMessageSummary summary)
    {
        var envelope = summary.Envelope;
        var from = envelope?.From?.Mailboxes.FirstOrDefault();
        var to = envelope?.To is { } toList
            ? string.Join(", ", toList.Mailboxes.Select(m => m.Address))
            : string.Empty;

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
            Date = envelope?.Date ?? summary.InternalDate ?? DateTimeOffset.UtcNow,
            Preview = preview,
            IsRead = summary.Flags?.HasFlag(MessageFlags.Seen) == true,
            IsFlagged = summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
            HasAttachments = summary.Attachments?.Any() == true,
            Size = summary.Size ?? 0,
        };
    }

    private static string GetThreadReferences(HeaderList headers)
    {
        return string.Join("\n", ReadIds(HeaderId.References).Concat(ReadIds(HeaderId.InReplyTo))
            .Distinct(StringComparer.Ordinal));

        IEnumerable<string> ReadIds(HeaderId header) =>
            headers[header] is { } value ? MimeUtils.EnumerateReferences(value) : [];
    }

    private static string? GetThreadReferences(IMessageSummary summary)
    {
        if (summary.Envelope is null || !summary.Fields.HasFlag(MessageSummaryItems.References))
            return null;

        return string.Join("\n", (summary.References ?? [])
            .Append(summary.Envelope.InReplyTo).OfType<string>()
            .Distinct(StringComparer.Ordinal));
    }

    private static async Task<IReadOnlyList<IMailFolder>> GetServerFoldersAsync(
        ImapClient client,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IMailFolder>(StringComparer.Ordinal);

        foreach (var folderNamespace in client.PersonalNamespaces)
        {
            var folders = await client.GetFoldersAsync(
                folderNamespace,
                StatusItems.None,
                subscribedOnly: false,
                cancellationToken);
            foreach (var folder in folders)
            {
                if (!folder.Attributes.HasFlag(FolderAttributes.NoSelect))
                {
                    result[folder.FullName] = folder;
                }
            }
        }

        result[client.Inbox.FullName] = client.Inbox;
        return result.Values.ToList();
    }

    private async Task<ImapClient> ConnectImapAsync(
        MailAccount account,
        string password,
        CancellationToken cancellationToken)
    {
        var client = new ImapClient { Timeout = 30000 };
        try
        {
            await client.ConnectAsync(
                account.ImapHost,
                account.ImapPort,
                Security(account.ImapUseSsl),
                cancellationToken);
            await client.AuthenticateAsync(account.UserName, password, cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task<string> GetPasswordAsync(Guid accountId, CancellationToken cancellationToken)
    {
        return await _credentials.GetPasswordAsync(accountId, cancellationToken)
               ?? throw new InvalidOperationException("No password is saved for this account.");
    }

    private static SecureSocketOptions Security(bool useSsl) =>
        useSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

    private static FolderRole DetectRole(IMailFolder folder)
    {
        if (folder.Attributes.HasFlag(FolderAttributes.Inbox))
        {
            return FolderRole.Inbox;
        }

        if (folder.Attributes.HasFlag(FolderAttributes.Sent))
        {
            return FolderRole.Sent;
        }

        if (folder.Attributes.HasFlag(FolderAttributes.Drafts))
        {
            return FolderRole.Drafts;
        }

        if (folder.Attributes.HasFlag(FolderAttributes.Trash))
        {
            return FolderRole.Trash;
        }

        if (folder.Attributes.HasFlag(FolderAttributes.Archive))
        {
            return FolderRole.Archive;
        }

        if (folder.Attributes.HasFlag(FolderAttributes.Junk))
        {
            return FolderRole.Junk;
        }

        var name = folder.Name.ToLowerInvariant();
        if (name is "inbox" or "входящие")
        {
            return FolderRole.Inbox;
        }

        if (name is "sent" or "sent items" or "sent mail" or "отправленные")
        {
            return FolderRole.Sent;
        }

        if (name is "drafts" or "черновики")
        {
            return FolderRole.Drafts;
        }

        if (name is "trash" or "deleted items" or "deleted messages" or "корзина" or "удалённые" or "удаленные")
        {
            return FolderRole.Trash;
        }

        if (name is "archive" or "archives" or "архив")
        {
            return FolderRole.Archive;
        }

        if (name is "junk" or "junk e-mail" or "spam" or "спам" or "нежелательная почта")
        {
            return FolderRole.Junk;
        }

        return FolderRole.Other;
    }
}
