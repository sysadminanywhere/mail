namespace Mail.Core.Domain;

/// <summary>
/// Logical folder role. Used to build a unified inbox across accounts.
/// </summary>
public enum FolderRole
{
    Other = 0,
    Inbox = 1,
    Sent = 2,
    Drafts = 3,
    Trash = 4,
    Archive = 5,
    Junk = 6,
}
