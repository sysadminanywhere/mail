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
        if (folder.AccountId != account.Id)
        {
            throw new InvalidOperationException("Select a regular folder in this account.");
        }

        var isDuplicateSpecial = false;
        if (folder.Role != FolderRole.Other)
        {
            var folders = await _store.GetFoldersAsync(account.Id, cancellationToken);
            isDuplicateSpecial = folders.Count(candidate => candidate.Role == folder.Role) > 1;
            if (!isDuplicateSpecial)
            {
                throw new InvalidOperationException("Select a regular folder in this account.");
            }
        }

        using var client = await ConnectImapAsync(account, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        if (!isDuplicateSpecial && DetectRole(serverFolder) != FolderRole.Other)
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

}
