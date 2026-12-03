namespace Mail.Core.Domain;

public sealed class MailFolder
{
    public long Id { get; set; }

    public Guid AccountId { get; set; }

    /// <summary>Full IMAP folder name, for example "INBOX" or "[Gmail]/Sent Mail".</summary>
    public string FullName { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public FolderRole Role { get; set; } = FolderRole.Other;

    public uint UidValidity { get; set; }

    public uint UidNext { get; set; }

    public int UnreadCount { get; set; }

    public int TotalCount { get; set; }

    public DateTimeOffset? LastSyncedAt { get; set; }

    public ulong HighestModSeq { get; set; }

    public DateTimeOffset? LastFullSyncAt { get; set; }

    public int? ServerMessageCount { get; set; }
}
