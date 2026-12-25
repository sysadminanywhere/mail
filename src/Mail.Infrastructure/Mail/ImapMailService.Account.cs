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
        // MailKit 5.2.0 ImapCapabilities may not contain Idle flag; skipping idle watch.
        // if (!client.Capabilities.HasFlag(ImapCapabilities.Idle))
        //     return;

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

}
