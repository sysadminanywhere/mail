using Mail.Core.Abstractions;
using Mail.Core.Domain;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;
using IMailStore = Mail.Core.Abstractions.IMailStore;

namespace Mail.Infrastructure.Mail;

public sealed class SmtpMailSender : IMailSender
{
    private readonly ICredentialStore _credentials;
    private readonly IMailStore _store;
    private readonly ILogger<SmtpMailSender> _logger;

    public SmtpMailSender(
        ICredentialStore credentials,
        IMailStore store,
        ILogger<SmtpMailSender> logger)
    {
        _credentials = credentials;
        _store = store;
        _logger = logger;
    }

    public async Task SendAsync(
        MailAccount account,
        string to,
        string subject,
        string textBody,
        IReadOnlyList<string>? attachmentPaths = null,
        CancellationToken cancellationToken = default,
        string? cc = null,
        string? bcc = null,
        MailReplyThread? replyThread = null,
        string? htmlBody = null)
    {
        var password = await _credentials.GetPasswordAsync(account.Id, cancellationToken)
                       ?? throw new InvalidOperationException("No password is saved for this account.");

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(account.DisplayName, account.EmailAddress));
        message.Date = DateTimeOffset.Now;
        message.MessageId = MimeUtils.GenerateMessageId();
        if (replyThread is not null && MimeUtils.ParseMessageId(replyThread.ParentMessageId) is { } parentId)
        {
            message.InReplyTo = parentId;
            foreach (var reference in replyThread.References)
            {
                if (MimeUtils.ParseMessageId(reference) is { } id && id != parentId)
                {
                    message.References.Add(id);
                }
            }

            message.References.Add(parentId);
        }

        AddRecipients(message.To, to);
        AddRecipients(message.Cc, cc);
        AddRecipients(message.Bcc, bcc);

        if (!message.To.Mailboxes.Any() && !message.Cc.Mailboxes.Any() && !message.Bcc.Mailboxes.Any())
        {
            throw new InvalidOperationException("At least one recipient is required.");
        }

        message.Subject = subject;

        var builder = new BodyBuilder { TextBody = textBody, HtmlBody = htmlBody };
        foreach (var path in attachmentPaths ?? [])
        {
            builder.Attachments.Add(path);
        }

        message.Body = builder.ToMessageBody();

        using var client = new SmtpClient { Timeout = 30000 };
        await client.ConnectAsync(
            account.SmtpHost,
            account.SmtpPort,
            account.SmtpUseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable,
            cancellationToken);
        await client.AuthenticateAsync(account.UserName, password, cancellationToken);
        var format = FormatOptions.Default.Clone();
        format.HiddenHeaders.Add(HeaderId.Bcc);
        format.HiddenHeaders.Add(HeaderId.ResentBcc);
        await client.SendAsync(format, message, cancellationToken, progress: null);
        try
        {
            await client.DisconnectAsync(quit: true, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not close the SMTP session after the message was accepted");
        }

        await TrySaveToSentAsync(account, password, message, cancellationToken);
    }

    private static void AddRecipients(InternetAddressList target, string? addresses)
    {
        if (string.IsNullOrWhiteSpace(addresses))
        {
            return;
        }

        if (InternetAddressList.TryParse(addresses, out var parsed))
        {
            target.AddRange(parsed);
            return;
        }

        // Preserve the semicolon separator accepted by the compose window.
        foreach (var part in addresses.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            target.AddRange(InternetAddressList.Parse(part));
        }
    }

    private async Task TrySaveToSentAsync(
        MailAccount account,
        string password,
        MimeMessage message,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = new ImapClient { Timeout = 30000 };
            await client.ConnectAsync(
                account.ImapHost,
                account.ImapPort,
                account.ImapUseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable,
                cancellationToken);
            await client.AuthenticateAsync(account.UserName, password, cancellationToken);

            IMailFolder? sent = null;

            try
            {
                var stored = await _store.GetFolderByRoleAsync(account.Id, FolderRole.Sent, cancellationToken);
                if (stored is not null)
                {
                    sent = client.GetFolder(stored.FullName);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not resolve the stored Sent folder for {Account}", account.EmailAddress);
            }

            if (sent is null)
            {
                try
                {
                    sent = client.GetFolder(SpecialFolder.Sent);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "The server does not expose a Sent folder for {Account}", account.EmailAddress);
                }
            }

            if (sent is null)
            {
                _logger.LogWarning("No Sent folder found for {Account}; the message was not copied", account.EmailAddress);
                return;
            }

            await sent.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            try
            {
                await sent.AppendAsync(new AppendRequest(message, MessageFlags.Seen), cancellationToken);
            }
            finally
            {
                await sent.CloseAsync(expunge: false, cancellationToken);
            }

            await client.DisconnectAsync(quit: true, cancellationToken);
        }
        catch (Exception ex)
        {
            // The message is already sent; a failed copy must not surface as a send error.
            _logger.LogWarning(ex, "Could not append the sent message to the Sent folder for {Account}", account.EmailAddress);
        }
    }
}
