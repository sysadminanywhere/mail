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
