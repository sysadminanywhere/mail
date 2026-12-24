using System.Net.Mail;

using Mail.Core.Domain;

namespace Mail.App.Services;

public interface IAccountEditorService
{
    Task<MailAccount?> ShowEditorAsync(MailAccount? account);
}

public enum ComposeOutcome
{
    Closed,
    Sent,
    SentWithoutCopy,
    Queued,
    Scheduled,
}

public static class SmtpErrorHelper
{
    /// <summary>
    /// Translates an SMTP server response code into a human-readable message.
    /// </summary>
    public static string GetSmtpErrorMessage(int smtpStatusCode, string? smtpStatusDescription = null)
    {
        // SMTP status codes are grouped by class:
        // 2xx = Success
        // 3xx = Intermediate (temporary) - often retryable
        // 4xx = Permanent error (transmission)
        // 5xx = Permanent error (mail system)

        return smtpStatusCode switch
        {
            >= 200 and < 300 => smtpStatusDescription ?? "200 OK: Message accepted for delivery",

            >= 300 and < 400 => smtpStatusDescription ?? "3xx: Temporary server issue, retry recommended",

            >= 400 and < 500 => smtpStatusDescription ?? "4xx: Permanent transmission error. Recipient address may be invalid",

            >= 500 and < 600 => smtpStatusDescription ?? "5xx: Mail server rejected the message. This may be a spam filter or policy issue",

            _ => smtpStatusDescription ?? "Unknown SMTP error code",
        };
    }
}

public interface IComposeService
{
    Task<ComposeOutcome> ShowComposeAsync(MailAccount? account, string to, string subject, string body,
        IReadOnlyList<string>? attachmentPaths = null, string? cc = null, MailDraft? draft = null,
        MailReplyThread? replyThread = null, string? htmlBody = null);
}

public interface IMessageViewerService
{
    Task ShowMessageSourceAsync(string title, string headers, string source);
}
