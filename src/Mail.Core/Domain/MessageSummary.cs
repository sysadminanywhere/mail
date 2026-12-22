namespace Mail.Core.Domain;

public sealed class MessageSummary
{
    public long Id { get; set; }

    public Guid AccountId { get; set; }

    public long FolderId { get; set; }

    public uint Uid { get; set; }

    public string? MessageId { get; set; }

    // Newline-delimited message IDs. Null means the headers have not been synced yet.
    public string? ThreadReferences { get; set; }

    public string Subject { get; set; } = string.Empty;

    public string FromName { get; set; } = string.Empty;

    public string FromAddress { get; set; } = string.Empty;

    public string ToAddresses { get; set; } = string.Empty;

    public string CcAddresses { get; set; } = string.Empty;

    public DateTimeOffset Date { get; set; } = DateTimeOffset.UtcNow;

    public string Preview { get; set; } = string.Empty;

    public bool IsRead { get; set; }

    public bool IsFlagged { get; set; }

    public bool HasAttachments { get; set; }

    public long Size { get; set; }

    public string FromDisplay => !string.IsNullOrWhiteSpace(FromName) ? FromName : FromAddress;

    public string SubjectDisplay => string.IsNullOrWhiteSpace(Subject) ? "(no subject)" : Subject;
}
