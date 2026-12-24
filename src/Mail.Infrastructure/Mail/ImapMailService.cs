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

public sealed class ImapMailService : IMailService
{
    private const int FetchChunkSize = 100;
    private static readonly TimeSpan FullSyncInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan QuickResyncFullSyncInterval = TimeSpan.FromDays(1);
    private const long MaxCachedAttachmentSize = 25 * 1024 * 1024;

    private readonly IMailStore _store;
    private readonly ICredentialStore _credentials;
    private readonly MicrosoftMailOAuth _microsoftOAuth;
    private readonly ILogger<ImapMailService> _logger;
    private readonly SemaphoreSlim _folderSyncGate = new(1, 1);

    public ImapMailService(
        IMailStore store,
        ICredentialStore credentials,
        ILogger<ImapMailService> logger,
        MicrosoftMailOAuth? microsoftOAuth = null)
    {
        _store = store;
        _credentials = credentials;
        _logger = logger;
        _microsoftOAuth = microsoftOAuth ?? new MicrosoftMailOAuth(credentials);
    }

    public async Task<long> CreateFolderAsync(MailAccount account, string name, CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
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

        using var client = await ConnectImapAsync(account, cancellationToken);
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

    public async Task DeleteFolderAsync(MailAccount account, MailFolder folder,
        CancellationToken cancellationToken = default)
    {
        if (folder.AccountId != account.Id || folder.Role != FolderRole.Other)
        {
            throw new InvalidOperationException("Select a regular folder in this account.");
        }

        using var client = await ConnectImapAsync(account, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        if (DetectRole(serverFolder) != FolderRole.Other)
        {
            throw new InvalidOperationException("The server marks this folder as a special folder.");
        }

        await serverFolder.DeleteAsync(cancellationToken);
    }

    public async Task MarkFolderReadAsync(MailAccount account, MailFolder folder,
        CancellationToken cancellationToken = default)
    {
        if (folder.AccountId != account.Id)
        {
            throw new InvalidOperationException("Select a folder in this account.");
        }

        using var client = await ConnectImapAsync(account, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        await serverFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        try
        {
            EnsureCurrentUidValidity(folder, serverFolder);
            var uids = await serverFolder.SearchAsync(SearchQuery.NotSeen, cancellationToken);
            if (uids.Count > 0)
            {
                await serverFolder.AddFlagsAsync(uids, MessageFlags.Seen, silent: true, cancellationToken);
            }
        }
        finally
        {
            await serverFolder.CloseAsync(expunge: false, cancellationToken);
        }
    }

    public async Task EmptyFolderAsync(MailAccount account, MailFolder folder,
        CancellationToken cancellationToken = default)
    {
        if (folder.AccountId != account.Id || folder.Role is not (FolderRole.Trash or FolderRole.Junk))
        {
            throw new InvalidOperationException("Only Trash and Junk folders can be emptied.");
        }

        using var client = await ConnectImapAsync(account, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        if (DetectRole(serverFolder) is not (FolderRole.Trash or FolderRole.Junk))
        {
            throw new InvalidOperationException("The server does not mark this folder as Trash or Junk.");
        }

        await serverFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        try
        {
            var uids = await serverFolder.SearchAsync(SearchQuery.All, cancellationToken);
            if (uids.Count > 0)
            {
                await serverFolder.AddFlagsAsync(uids, MessageFlags.Deleted, silent: true, cancellationToken);
                await serverFolder.ExpungeAsync(cancellationToken);
            }
        }
        finally
        {
            await serverFolder.CloseAsync(expunge: false, cancellationToken);
        }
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
        if (account.MicrosoftClientId is not null && !MicrosoftMailOAuth.SupportsServers(account))
            return new MailConnectionTestResult(false, false, "Microsoft OAuth requires the Outlook or Microsoft 365 mail servers.");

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
            await MicrosoftMailOAuth.AuthenticateAsync(client, account, password, cancellationToken);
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
            await MicrosoftMailOAuth.AuthenticateAsync(client, account, password, cancellationToken);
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
        CancellationToken cancellationToken = default,
        bool forceFullSync = false,
        bool reconcileInbox = false)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var quickResync = await TryEnableQuickResyncAsync(client, cancellationToken);
        var cachedFolders = await _store.GetFoldersAsync(account.Id, cancellationToken);
        var serverFolders = await GetServerFoldersAsync(client, cancellationToken);
        var folders = new List<(IMailFolder Server, MailFolder Entity)>();

        foreach (var serverFolder in serverFolders)
        {
            // Upsert discovery metadata without overwriting a sync checkpoint.
            var entity = new MailFolder
            {
                AccountId = account.Id,
                FullName = serverFolder.FullName,
                DisplayName = serverFolder.Name,
                Role = DetectRole(serverFolder),
            };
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
                    cancellationToken,
                    forceFullSync,
                    quickResync,
                    reconcileInbox && entity.Role == FolderRole.Inbox);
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

    public async Task WatchInboxAsync(
        MailAccount account,
        Action<bool> onInboxChanged,
        bool checkForMissedMail,
        CancellationToken cancellationToken)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        if (!client.Capabilities.HasFlag(ImapCapabilities.Idle))
            return;

        var checkpoint = checkForMissedMail
            ? await _store.GetFolderByFullNameAsync(account.Id, client.Inbox.FullName, cancellationToken)
            : null;
        await WatchInboxCoreAsync(client, checkpoint, onInboxChanged, cancellationToken);
    }

    private static async Task WatchInboxCoreAsync(
        ImapClient client, MailFolder? checkpoint, Action<bool> onInboxChanged, CancellationToken cancellationToken)
    {
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        if (checkpoint is { UidValidity: > 0, UidNext: > 0 })
        {
            var needsReconciliation = checkpoint.UidValidity != inbox.UidValidity ||
                inbox.Count < checkpoint.ServerMessageCount;
            if (needsReconciliation || inbox.UidNext?.Id > checkpoint.UidNext)
                onInboxChanged(needsReconciliation);
        }

        var count = inbox.Count;
        inbox.CountChanged += OnCountChanged;
        inbox.MessageExpunged += OnMessageExpunged;
        inbox.MessageFlagsChanged += OnFlagsChanged;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var done = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var abort = new CancellationTokenSource();
                using var stop = done.Token.Register(() => abort.CancelAfter(TimeSpan.FromSeconds(5)));
                done.CancelAfter(TimeSpan.FromMinutes(25));
                await client.IdleAsync(done.Token, abort.Token);
                if (!done.IsCancellationRequested)
                    throw new IOException("The IMAP server ended the IDLE session.");
            }
        }
        catch (ImapCommandException)
        {
            // Periodic checks still run if the server advertises IDLE but rejects it.
        }
        finally
        {
            inbox.CountChanged -= OnCountChanged;
            inbox.MessageExpunged -= OnMessageExpunged;
            inbox.MessageFlagsChanged -= OnFlagsChanged;
        }

        void OnCountChanged(object? sender, EventArgs args)
        {
            var previousCount = count;
            count = inbox.Count;
            if (count != previousCount)
                onInboxChanged(count < previousCount);
        }

        void OnMessageExpunged(object? sender, MessageEventArgs args)
        {
            count = inbox.Count;
            onInboxChanged(true);
        }

        void OnFlagsChanged(object? sender, MessageFlagsChangedEventArgs args)
        {
            if (args.Flags.HasFlag(MessageFlags.Deleted))
                onInboxChanged(true);
        }
    }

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

    public async Task<MessageBody> FetchBodyAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {

        using var client = await ConnectImapAsync(account, cancellationToken);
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
                Text = GetTextBody(mime),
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
        using var client = await ConnectImapAsync(account, cancellationToken);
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
        using var client = await ConnectImapAsync(account, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureCurrentUidValidity(folder, source);
        var uid = new UniqueId(message.Uid);

        MimeEntity? entity;
        if (attachment.PartSpecifier is { Length: > 0 } partSpecifier && source is IImapFolder imapFolder)
        {
            entity = await imapFolder.GetBodyPartAsync(uid, partSpecifier, cancellationToken);
        }
        else
        {
            // Older cached metadata does not identify a MIME part. Reject ambiguous matches.
            var mime = await source.GetMessageAsync(uid, cancellationToken);
            var matches = GetAttachmentEntities(mime)
                .Where(candidate => MatchesAttachment(candidate, attachment))
                .Take(2)
                .ToArray();
            entity = matches.Length == 1 ? matches[0] : null;
        }

        if (entity is null || !HasContent(entity) || !MatchesAttachment(entity, attachment))
        {
            throw new InvalidOperationException("The selected attachment could not be identified on the server.");
        }

        await WriteEntityAsync(entity, destination, cancellationToken);
    }

    private static bool MatchesAttachment(MimeEntity entity, MailAttachment attachment) =>
        string.Equals(entity.ContentType.MimeType, attachment.ContentType, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entity.ContentId?.Trim('<', '>'), attachment.ContentId, StringComparison.Ordinal) &&
        (string.IsNullOrWhiteSpace(GetEntityFileName(entity))
            ? attachment.FileName.StartsWith("attachment-", StringComparison.Ordinal) ||
              (IsTnef(entity) && attachment.FileName == "winmail.dat") ||
              (IsSmimeEncrypted(entity) && attachment.FileName == "smime.p7m")
            : string.Equals(SanitizeFileName(GetEntityFileName(entity)!), attachment.FileName, StringComparison.Ordinal));

    private static List<MimeEntity> GetAttachmentEntities(MimeMessage mime) =>
        GetAttachableEntities(mime).Select(item => item.Entity).ToList();

    private static string? GetEntityFileName(MimeEntity entity) => entity switch
    {
        MimePart part => part.FileName,
        _ => entity.ContentDisposition?.FileName ?? entity.ContentType.Name,
    };

    private static bool HasContent(MimeEntity entity) => entity switch
    {
        MessagePart { Message: not null } => true,
        MimePart { Content: not null } => true,
        _ => false,
    };

    private static async Task WriteEntityAsync(MimeEntity entity, Stream destination, CancellationToken cancellationToken)
    {
        switch (entity)
        {
            case MessagePart { Message: { } nested }:
                await nested.WriteToAsync(destination, cancellationToken);
                break;
            case MimePart { Content: { } content }:
                await content.DecodeToAsync(destination, cancellationToken);
                break;
            default:
                throw new InvalidOperationException("The selected attachment has no decodable content.");
        }
    }

    public async Task<MailReplyInfo> GetReplyInfoAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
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

    private static string? GetTextBody(MimeMessage mime)
    {
        var primary = mime.TextBody;
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary;
        }

        // Apple Mail can put an empty text/plain part before an attachment and keep
        // the visible signature in another text/plain part of the same message.
        var parts = mime.BodyParts.OfType<TextPart>()
            .Where(part => part.IsPlain && !part.IsAttachment &&
                           string.IsNullOrWhiteSpace(part.FileName))
            .Select(part => part.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToArray();
        return parts.Length > 0 ? string.Join("\n", parts) : primary;
    }

    private static bool IsInlineImage(MimePart part) =>
        !string.IsNullOrEmpty(part.ContentId) &&
        part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase);

    private static bool IsExplicitAttachment(MimeEntity entity) =>
        string.Equals(entity.ContentDisposition?.Disposition, "attachment", StringComparison.OrdinalIgnoreCase);

    private static bool IsSmimeSignature(MimeEntity entity) =>
        entity.ContentType.IsMimeType("application", "pkcs7-signature") ||
        entity.ContentType.IsMimeType("application", "x-pkcs7-signature");

    private static bool IsSmimeEncrypted(MimeEntity entity) =>
        entity.ContentType.IsMimeType("application", "pkcs7-mime") ||
        entity.ContentType.IsMimeType("application", "x-pkcs7-mime");

    private static bool IsCalendar(MimeEntity entity) =>
        entity.ContentType.IsMimeType("text", "calendar") ||
        entity.ContentType.IsMimeType("application", "ics") ||
        entity.ContentType.IsMimeType("application", "calendar+json");

    private static bool IsTnef(MimeEntity entity) =>
        entity.ContentType.IsMimeType("application", "ms-tnef") ||
        entity.ContentType.IsMimeType("application", "vnd.ms-tnef");

    private static bool IsAttachmentPart(MimeEntity entity)
    {
        if (IsSmimeSignature(entity))
        {
            return false;
        }

        if (entity is MessagePart)
        {
            return true;
        }

        if (IsExplicitAttachment(entity) || IsCalendar(entity) || IsTnef(entity) || IsSmimeEncrypted(entity))
        {
            return true;
        }

        if (entity is not MimePart part)
        {
            return false;
        }

        if (IsInlineImage(part))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(part.FileName))
        {
            return true;
        }

        return string.Equals(part.ContentDisposition?.Disposition, "inline", StringComparison.OrdinalIgnoreCase) &&
               part.ContentType.MediaType is not ("text" or "image" or "multipart");
    }

    private static string GetAttachmentFileName(MimeEntity entity, ref int index)
    {
        var name = GetEntityFileName(entity);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return SanitizeFileName(name);
        }

        index++;
        if (entity is MessagePart)
        {
            return $"attachment-{index}.eml";
        }

        if (IsCalendar(entity))
        {
            return $"attachment-{index}.ics";
        }

        if (IsTnef(entity))
        {
            return "winmail.dat";
        }

        if (IsSmimeEncrypted(entity))
        {
            return "smime.p7m";
        }

        return $"attachment-{index}";
    }

    private static List<(MimeEntity Entity, string PartSpecifier)> GetAttachableEntities(MimeMessage mime)
    {
        var result = new List<(MimeEntity, string)>();
        using var iterator = new MimeIterator(mime);
        while (iterator.MoveNext())
        {
            var entity = iterator.Current;
            if (entity is not (MimePart or MessagePart))
            {
                continue;
            }

            if ((entity is MimePart part && IsInlineImage(part)) || IsAttachmentPart(entity))
            {
                result.Add((entity, iterator.PathSpecifier));
            }
        }

        return result;
    }

    private async Task<List<MailAttachment>> SaveAttachmentsAsync(
        long messageId,
        MimeMessage mime,
        CancellationToken cancellationToken)
    {
        var attachments = new List<MailAttachment>();
        var index = 0;
        foreach (var (entity, partSpecifier) in GetAttachableEntities(mime))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileName = GetAttachmentFileName(entity, ref index);
            var contentId = entity.ContentId;
            var declaredSize = entity.ContentDisposition?.Size;
            if (declaredSize is <= 0)
            {
                declaredSize = null;
            }
            var isInline = entity is MimePart inlinePart && IsInlineImage(inlinePart) && !IsExplicitAttachment(entity);
            var attachment = new MailAttachment
            {
                FileName = fileName,
                ContentType = entity.ContentType.MimeType,
                Size = declaredSize ?? 0,
                IsInline = isInline,
                ContentId = contentId?.Trim('<', '>'),
                PartSpecifier = partSpecifier,
            };

            if (HasContent(entity) && (declaredSize is null || declaredSize <= MaxCachedAttachmentSize))
            {
                string? directory = null;
                string? path = null;
                try
                {
                    directory = Path.Combine(
                        AppPaths.AttachmentsDirectory,
                        messageId.ToString(CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(directory);

                    path = Path.Combine(directory, MakeUniqueFileName(directory, fileName));
                    await using (var stream = File.Create(path))
                    {
                        await WriteEntityAsync(entity, stream, cancellationToken);
                    }

                    // Content-Disposition often omits the size. Decode once to learn the real
                    // size and keep the cached copy only when it fits the cache limit.
                    var actualSize = new FileInfo(path).Length;
                    attachment.Size = actualSize;
                    if (actualSize <= MaxCachedAttachmentSize)
                    {
                        attachment.LocalPath = path;
                    }
                    else
                    {
                        File.Delete(path);
                        DeleteDirectoryIfEmpty(directory);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    if (path is not null)
                    {
                        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    if (directory is not null)
                    {
                        DeleteDirectoryIfEmpty(directory);
                    }
                    _logger.LogWarning(ex, "Could not cache attachment {File} for message {MessageId}", fileName, messageId);
                }
            }

            attachments.Add(attachment);
        }

        return attachments;
    }

    private static void DeleteDirectoryIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (IOException) { /* Another attachment or cleanup may use the directory. */ }
        catch (UnauthorizedAccessException) { /* Skip inaccessible cache entries. */ }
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

    public async Task MoveMessageAsync(
        MailAccount account,
        MailFolder source,
        MailFolder destination,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        await MoveMessagesAsync(account, source, destination, [message], cancellationToken);
    }

    public async Task MoveMessagesAsync(MailAccount account, MailFolder source, MailFolder destination,
        IReadOnlyList<MessageSummary> messages, CancellationToken cancellationToken = default)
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
        await sourceFolder.MoveToAsync(uids, destinationFolder, cancellationToken);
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

    private async Task<bool> TryEnableQuickResyncAsync(ImapClient client, CancellationToken cancellationToken)
    {
        if (!client.Capabilities.HasFlag(ImapCapabilities.QuickResync))
            return false;

        try
        {
            await client.EnableQuickResyncAsync(cancellationToken);
            return true;
        }
        catch (ImapCommandException ex)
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

    private static string FormatAddresses(InternetAddressList? addresses) =>
        addresses is null
            ? string.Empty
            : string.Join(", ", addresses.Mailboxes.Select(mailbox =>
                new RecipientContact(mailbox.Name ?? string.Empty, mailbox.Address).Display));

    private static bool HasAttachments(IMessageSummary summary) =>
        summary.Attachments?.Any() == true || HasAttachmentPart(summary.Body);

    private static bool HasAttachmentPart(BodyPart? part) => part switch
    {
        BodyPartMultipart multipart => multipart.BodyParts.Any(HasAttachmentPart),
        BodyPartMessage => true,
        BodyPartBasic basic => IsAttachmentPart(basic),
        _ => false,
    };

    private static bool IsAttachmentPart(BodyPartBasic part)
    {
        if (IsSmimeSignatureType(part.ContentType))
        {
            return false;
        }

        if (string.Equals(part.ContentDisposition?.Disposition, "attachment", StringComparison.OrdinalIgnoreCase) ||
            IsCalendarType(part.ContentType) || IsTnefType(part.ContentType) || IsSmimeEncryptedType(part.ContentType))
        {
            return true;
        }

        var fileName = string.IsNullOrWhiteSpace(part.FileName) ? part.ContentType?.Name : part.FileName;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        return !(!string.IsNullOrWhiteSpace(part.ContentId) &&
                 string.Equals(part.ContentType?.MediaType, "image", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSmimeSignatureType(ContentType? type) =>
        type is not null && (type.IsMimeType("application", "pkcs7-signature") ||
                             type.IsMimeType("application", "x-pkcs7-signature"));

    private static bool IsSmimeEncryptedType(ContentType? type) =>
        type is not null && (type.IsMimeType("application", "pkcs7-mime") ||
                             type.IsMimeType("application", "x-pkcs7-mime"));

    private static bool IsCalendarType(ContentType? type) =>
        type is not null && (type.IsMimeType("text", "calendar") ||
                             type.IsMimeType("application", "ics") ||
                             type.IsMimeType("application", "calendar+json"));

    private static bool IsTnefType(ContentType? type) =>
        type is not null && (type.IsMimeType("application", "ms-tnef") ||
                             type.IsMimeType("application", "vnd.ms-tnef"));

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

    private async Task<ImapClient> ConnectImapAsync(MailAccount account, CancellationToken cancellationToken)
    {
        var password = account.MicrosoftClientId is null
            ? await _credentials.GetPasswordAsync(account.Id, cancellationToken)
                ?? throw new InvalidOperationException("No password is saved for this account.")
            : await _microsoftOAuth.GetAccessTokenAsync(account, cancellationToken);
        var client = new ImapClient { Timeout = 30000 };
        try
        {
            await client.ConnectAsync(
                account.ImapHost,
                account.ImapPort,
                Security(account.ImapUseSsl),
                cancellationToken);
            await MicrosoftMailOAuth.AuthenticateAsync(client, account, password, cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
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
