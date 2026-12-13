using Mail.Core.Domain;

namespace Mail.App.ViewModels;

internal static class MessageConversations
{
    internal static IReadOnlyList<MessageListItem> Group(
        IReadOnlyList<UnifiedMessage> context,
        IReadOnlyList<UnifiedMessage>? matches,
        CancellationToken cancellationToken)
    {
        // An unfiltered view needs only the folder role, even for very large inboxes.
        var matchingIds = matches?.Select(message => message.Message.Id).ToHashSet();
        bool Matches(UnifiedMessage item) =>
            matchingIds?.Contains(item.Message.Id) ?? item.Folder.Role == FolderRole.Inbox;
        var rows = new List<MessageListItem>();
        foreach (var account in context.GroupBy(message => message.Account.Id))
        {
            var messages = account.ToArray();
            var parents = Enumerable.Range(0, messages.Length).ToArray();
            var messageIds = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var index = 0; index < messages.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = messages[index].Message;
                var references = message.ThreadReferences?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
                foreach (var id in references.Append(message.MessageId))
                {
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    if (messageIds.TryGetValue(id, out var other))
                        parents[FindRoot(index)] = FindRoot(other);
                    else
                        messageIds.Add(id, index);
                }
            }

            // The store returns newest first. A sent message can match a search in the unified
            // inbox when the conversation also contains an inbox message.
            foreach (var group in Enumerable.Range(0, messages.Length).GroupBy(FindRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (group.Count() == 1)
                {
                    var single = messages[group.First()];
                    if (single.Folder.Role == FolderRole.Inbox && Matches(single))
                        rows.Add(new MessageListItem(single.Message, single.Account, single.Folder, isUnified: true));
                    continue;
                }

                var members = group.Select(index => messages[index]).ToArray();
                var representative = Array.FindIndex(members, Matches);
                if (representative < 0 || !members.Any(member => member.Folder.Role == FolderRole.Inbox))
                    continue;

                var items = members.Select(member =>
                    new MessageListItem(member.Message, member.Account, member.Folder, isUnified: true)).ToArray();
                var row = items[representative];
                row.SetConversation(items, items.Where(item =>
                    matchingIds?.Contains(item.Message.Id) ?? item.Folder.Role == FolderRole.Inbox).ToArray());
                rows.Add(row);
            }

            int FindRoot(int index)
            {
                while (parents[index] != index)
                {
                    parents[index] = parents[parents[index]];
                    index = parents[index];
                }

                return index;
            }
        }

        return rows;
    }
}
