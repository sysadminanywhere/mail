using Mail.Core.Domain;

namespace Mail.Core.Abstractions;

public interface IMailSender
{
    /// <returns>Whether a copy was saved to the Sent folder after SMTP accepted the message.</returns>
    Task<bool> SendAsync(
        MailAccount account,
        string to,
        string subject,
        string textBody,
        IReadOnlyList<string>? attachmentPaths = null,
        CancellationToken cancellationToken = default,
        string? cc = null,
        string? bcc = null,
        MailReplyThread? replyThread = null,
        string? htmlBody = null);
}
