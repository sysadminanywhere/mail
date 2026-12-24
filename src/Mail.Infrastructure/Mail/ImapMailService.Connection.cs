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
