namespace Mail.Core.Domain;

public sealed record MailOutboxItem(
    Guid Id,
    Guid AccountId,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string Body,
    IReadOnlyList<string> AttachmentPaths,
    DateTimeOffset QueuedAt,
    int AttemptCount = 0,
    DateTimeOffset? LastAttemptAt = null,
    string? LastError = null,
    string? HtmlBody = null,
    MailReplyThread? ReplyThread = null,
    Guid? DraftId = null,
    DateTimeOffset? ScheduledAt = null);
