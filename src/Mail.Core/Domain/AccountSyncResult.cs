namespace Mail.Core.Domain;

public sealed record AccountSyncResult(int NewUnreadCount, IReadOnlyList<string> FailedFolders);
