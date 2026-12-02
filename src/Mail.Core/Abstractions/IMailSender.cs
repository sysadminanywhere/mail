using Mail.Core.Domain;

namespace Mail.Core.Abstractions;

public interface IMailSender
{
    Task SendAsync(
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
