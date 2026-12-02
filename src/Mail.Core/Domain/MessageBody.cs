namespace Mail.Core.Domain;

public sealed class MessageBody
{
    public long MessageId { get; set; }

    public string? Html { get; set; }

    public string? Text { get; set; }
    public MailReplyInfo? ReplyInfo { get; set; }

    public List<MailAttachment> Attachments { get; set; } = [];

    /// <summary>True when attachment metadata has been extracted for this message.</summary>
    public bool AttachmentsLoaded { get; set; }
    public bool InlineImagesLoaded { get; set; }
}
