using Mail.Core.Domain;

namespace Mail.Core.Abstractions;

public interface IMailStore
{
    Task UpdateSearchIndexAsync(CancellationToken cancellationToken = default);
    Task CleanupAttachmentsAsync();
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailAccount>> GetAccountsAsync(CancellationToken cancellationToken = default);

    Task<MailAccount?> GetAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task SaveAccountAsync(MailAccount account, CancellationToken cancellationToken = default);

    Task DeleteAccountAsync(Guid accountId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MailDraft>> GetDraftsAsync(CancellationToken cancellationToken = default);
    Task SaveDraftAsync(MailDraft draft, CancellationToken cancellationToken = default);
    Task DeleteDraftAsync(Guid draftId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailOutboxItem>> GetOutboxAsync(CancellationToken cancellationToken = default);
    Task SaveOutboxItemAsync(MailOutboxItem item, CancellationToken cancellationToken = default);
    Task DeleteOutboxItemAsync(Guid itemId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RecipientContact>> GetRecipientContactsAsync(string? query = null, int limit = 200,
        CancellationToken cancellationToken = default);

    Task RecordSentRecipientsAsync(IReadOnlyList<RecipientContact> recipients,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailFolder>> GetFoldersAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task<MailFolder?> GetFolderAsync(long folderId, CancellationToken cancellationToken = default);

    Task<MailFolder?> GetFolderByFullNameAsync(Guid accountId, string fullName, CancellationToken cancellationToken = default);

    Task<MailFolder?> GetFolderByRoleAsync(Guid accountId, FolderRole role, CancellationToken cancellationToken = default);

    Task<long> SaveFolderAsync(MailFolder folder, CancellationToken cancellationToken = default);
    Task RenameFolderTreeAsync(Guid accountId, string oldPath, string newPath, string displayName,
        char separator, CancellationToken cancellationToken = default);

    Task PrepareFolderSyncAsync(long folderId, uint uidValidity, bool reset,
        CancellationToken cancellationToken = default);

    Task UpdateFolderSyncStateAsync(
        long folderId,
        uint uidValidity,
        uint uidNext,
        ulong highestModSeq,
        DateTimeOffset syncedAt,
        bool fullSync,
        int serverMessageCount,
        CancellationToken cancellationToken = default);

    Task RefreshFolderCountsAsync(long folderId, CancellationToken cancellationToken = default);

    Task MarkFolderMessagesReadAsync(long folderId, CancellationToken cancellationToken = default);

    Task DeleteMessagesForFolderAsync(long folderId, CancellationToken cancellationToken = default);

    Task DeleteCachedFoldersAsync(Guid accountId, IReadOnlyList<long> folderIds,
        CancellationToken cancellationToken = default);

    Task DeleteCachedMessagesAsync(long folderId, IReadOnlyList<uint> uids,
        CancellationToken cancellationToken = default);

    Task<long> UpsertMessageAsync(MessageSummary message, CancellationToken cancellationToken = default);
    Task UpsertMessagesAsync(IReadOnlyList<MessageSummary> messages, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<uint>> GetCachedMessageUidsAsync(long folderId, CancellationToken cancellationToken = default,
        bool missingThreadReferences = false);
    Task UpdateCachedMessagesAsync(long folderId, uint uidValidity,
        IReadOnlyList<(uint Uid, bool? IsRead, bool? IsFlagged, string? ThreadReferences)> updates,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MessageSummary>> GetMessagesAsync(
        long folderId,
        string? search,
        CancellationToken cancellationToken = default,
        MessageFilter filter = MessageFilter.All);

    Task<IReadOnlyList<UnifiedMessage>> GetUnifiedInboxAsync(
        string? search,
        CancellationToken cancellationToken = default,
        MessageFilter filter = MessageFilter.All, bool includeSent = false,
        IReadOnlyList<long>? conversationSeeds = null);

    Task<MessageSummary?> GetMessageAsync(long messageId, CancellationToken cancellationToken = default);

    Task<MessageBody?> GetBodyAsync(long messageId, CancellationToken cancellationToken = default);

    Task SaveBodyAsync(MessageBody body, CancellationToken cancellationToken = default);

    Task<long> GetCachedBodySizeAsync(CancellationToken cancellationToken = default);

    Task ClearCachedBodiesAsync(CancellationToken cancellationToken = default);

    Task<int> RemoveMovedMessagesAsync(MailFolder source, IReadOnlyList<long> messageIds,
        CancellationToken cancellationToken = default);

    Task<int> ChangeStateAsync(MailFolder folder, IReadOnlyList<long> messageIds, MessageStateChange change,
        CancellationToken cancellationToken = default);

    Task<int?> SetMessageReadAsync(long messageId, bool isRead, CancellationToken cancellationToken = default);

    Task SetMessageFlaggedAsync(long messageId, bool isFlagged, CancellationToken cancellationToken = default);

    Task DeleteMessageAsync(long messageId, CancellationToken cancellationToken = default);
}
