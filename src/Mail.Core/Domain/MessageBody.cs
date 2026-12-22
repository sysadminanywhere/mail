namespace Mail.Core.Domain;

public sealed class MessageBody
{
    /// <summary>
    /// Version of the extracted body/attachment metadata stored by the current parser.
    /// Older cached rows have version 0 and are refreshed once when opened.
    /// </summary>
    public const int CurrentContentVersion = 1;

    public long MessageId { get; set; }

    public int ContentVersion { get; set; } = CurrentContentVersion;

    public string? Html { get; set; }

    public string? Text { get; set; }
    public MailReplyInfo? ReplyInfo { get; set; }

    public List<MailAttachment> Attachments { get; set; } = [];

    /// <summary>True when attachment metadata has been extracted for this message.</summary>
    public bool AttachmentsLoaded { get; set; }
    public bool InlineImagesLoaded { get; set; }
}
