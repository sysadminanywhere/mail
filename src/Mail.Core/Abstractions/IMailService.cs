using Mail.Core.Domain;

namespace Mail.Core.Abstractions;

public interface IMailService
{
    Task SaveDraftAsync(MailDraft draft, string? html, CancellationToken cancellationToken = default);
    Task DeleteDraftAsync(Guid accountId, Guid draftId, CancellationToken cancellationToken = default);

    Task<long> CreateFolderAsync(MailAccount account, string name, CancellationToken cancellationToken = default);
    Task RenameFolderAsync(MailAccount account, MailFolder folder, string name, CancellationToken cancellationToken = default);
    Task DeleteFolderAsync(MailAccount account, MailFolder folder, CancellationToken cancellationToken = default);
    Task MarkFolderReadAsync(MailAccount account, MailFolder folder, CancellationToken cancellationToken = default);
    Task EmptyFolderAsync(MailAccount account, MailFolder folder, CancellationToken cancellationToken = default);

    Task<MailConnectionTestResult> TestAccountAsync(
        MailAccount account,
        string password,
        CancellationToken cancellationToken = default);

    Task<AccountSyncResult> SyncAccountAsync(
        MailAccount account,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceFullSync = false,
        bool reconcileInbox = false);

    Task WatchInboxAsync(
        MailAccount account,
        Action<bool> onInboxChanged,
        bool checkForMissedMail,
        CancellationToken cancellationToken);

    Task SyncFolderAsync(
        MailAccount account,
        MailFolder folder,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<MessageBody> FetchBodyAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default);

    Task DownloadAttachmentAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        MailAttachment attachment,
        Stream destination,
        CancellationToken cancellationToken = default);

    Task DownloadMessageAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        Stream destination,
        CancellationToken cancellationToken = default);

    Task<MailReplyInfo> GetReplyInfoAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<uint, uint>> MoveMessagesAsync(MailAccount account, MailFolder source, MailFolder destination,
        IReadOnlyList<MessageSummary> messages, CancellationToken cancellationToken = default);

    Task<uint?> MoveMessageAsync(
        MailAccount account,
        MailFolder source,
        MailFolder destination,
        MessageSummary message,
        CancellationToken cancellationToken = default);

    Task ChangeStateAsync(MailAccount account, MailFolder folder, IReadOnlyList<uint> uids,
        MessageStateChange change, CancellationToken cancellationToken = default);

    Task SetReadAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        bool isRead,
        CancellationToken cancellationToken = default);

    Task SetFlaggedAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        bool isFlagged,
        CancellationToken cancellationToken = default);

    Task DeleteMessageAsync(
        MailAccount account,
        MailFolder folder,
        MailFolder? trashFolder,
        MessageSummary message,
        CancellationToken cancellationToken = default);
}
