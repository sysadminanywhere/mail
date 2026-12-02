using Mail.Core.Domain;

namespace Mail.App.Services;

public interface IAccountEditorService
{
    MailAccount? ShowEditor(MailAccount? account);
}

public enum ComposeOutcome
{
    Closed,
    Sent,
    SentWithoutCopy,
}

public interface IComposeService
{
    ComposeOutcome ShowCompose(MailAccount? account, string to, string subject, string body,
        IReadOnlyList<string>? attachmentPaths = null, string? cc = null, MailDraft? draft = null,
        MailReplyThread? replyThread = null);
}
