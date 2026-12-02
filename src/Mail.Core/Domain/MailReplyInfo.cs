namespace Mail.Core.Domain;

public sealed record MailReplyInfo(string ReplyTo, string ReplyAllTo, string ReplyAllCc, MailReplyThread? Thread);

public sealed record MailReplyThread(string ParentMessageId, IReadOnlyList<string> References);
