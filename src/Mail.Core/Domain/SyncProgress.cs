namespace Mail.Core.Domain;

public sealed record SyncProgress(Guid AccountId, string FolderName, int FoldersDone, int FoldersTotal, int MessagesDone,
    int MessagesTotal = 0, bool CheckingFlags = false)
{
    public static SyncProgress Start(Guid accountId, string folderName, int foldersTotal) =>
        new(accountId, folderName, 0, foldersTotal, 0);
}
