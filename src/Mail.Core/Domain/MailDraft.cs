namespace Mail.Core.Domain;

public sealed record MailDraft(
    Guid Id,
    Guid AccountId,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string Body,
    IReadOnlyList<string> AttachmentPaths,
    DateTimeOffset UpdatedAt,
    MailReplyThread? ReplyThread = null,
    string? RichText = null,
    Guid? RemoteAccountId = null);
