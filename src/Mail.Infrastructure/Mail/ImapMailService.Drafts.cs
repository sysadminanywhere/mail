using Mail.Core.Domain;
using MailKit;
using MailKit.Search;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Mail.Infrastructure.Mail;

public sealed partial class ImapMailService
{
    private const string DraftHeader = "X-Mail-Draft-Id";

    public async Task SaveDraftAsync(MailDraft draft, string? html, CancellationToken cancellationToken = default)
    {
        var account = await _store.GetAccountAsync(draft.AccountId, cancellationToken)
            ?? throw new InvalidOperationException("Draft account is unavailable.");
        using var message = new MimeMessage { Subject = draft.Subject, Date = draft.UpdatedAt };
        message.From.Add(new MailboxAddress(account.DisplayName, account.EmailAddress));
        message.Headers.Add(DraftHeader, draft.Id.ToString("N"));
        SmtpMailSender.AddRecipients(message.To, draft.To);
        SmtpMailSender.AddRecipients(message.Cc, draft.Cc);
        SmtpMailSender.AddRecipients(message.Bcc, draft.Bcc);
        if (draft.ReplyThread is { } thread)
        {
            message.InReplyTo = thread.ParentMessageId;
            foreach (var id in thread.References.Append(thread.ParentMessageId).Distinct())
                message.References.Add(id);
        }
        message.Body = MailMimeBuilder.BuildBody(draft.Body, html, draft.AttachmentPaths);
        await UpdateDraftAsync(account, draft.Id, message, cancellationToken);
        if (draft.RemoteAccountId is Guid previous && previous != account.Id)
            await DeleteDraftAsync(previous, draft.Id, cancellationToken);
    }

    public async Task DeleteDraftAsync(Guid accountId, Guid draftId, CancellationToken cancellationToken = default)
    {
        if (await _store.GetAccountAsync(accountId, cancellationToken) is { } account)
            await UpdateDraftAsync(account, draftId, null, cancellationToken);
    }

    private async Task UpdateDraftAsync(MailAccount account, Guid id, MimeMessage? message, CancellationToken token)
    {
        using var client = await ConnectImapAsync(account, token);
        var folders = await GetServerFoldersAsync(client, token);
        var folder = folders.FirstOrDefault(f => f.Attributes.HasFlag(FolderAttributes.Drafts))
            ?? folders.FirstOrDefault(f => DetectRole(f) == FolderRole.Drafts)
            ?? throw new InvalidOperationException("IMAP Drafts folder unavailable.");

        await folder.OpenAsync(FolderAccess.ReadWrite, token);
        var previous = await folder.SearchAsync(SearchQuery.NotDeleted.And(
            SearchQuery.HeaderContains(DraftHeader, id.ToString("N"))), token);
        // Keep the last saved copy until APPEND succeeds.
        if (message is not null)
            await folder.AppendAsync(new AppendRequest(message, MessageFlags.Draft | MessageFlags.Seen), token);

        if (previous.Count > 0)
        {
            await folder.AddFlagsAsync(previous, MessageFlags.Deleted, true, token);
            if (client.Capabilities.Contains(MailKit.Net.Imap.ImapCapability.UidPlus))
                await folder.ExpungeAsync(previous, token);
        }

        try
        {
            var cached = (await _store.GetFoldersAsync(account.Id, token))
                .FirstOrDefault(f => f.FullName == folder.FullName);
            if (cached is not null)
                await SyncFolderCoreAsync(account, cached, folder, null, token, false, false, true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Draft updated but folder refresh failed");
        }
    }
}
