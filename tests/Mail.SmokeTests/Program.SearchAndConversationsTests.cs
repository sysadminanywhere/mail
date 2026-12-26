using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Mail.App;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Data;
using Mail.Infrastructure.Mail;
using Mail.Infrastructure.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using MimeKit;

internal static partial class Program
{
    private static async Task CheckBodySearch(SqliteMailStore store, MailAccount account, MailFolder inbox)
    {
        var plain = await store.GetMessagesAsync(inbox.Id, "READING THIS");
        Check(plain.Count == 1 && plain[0].Subject == "First message");

        var html = new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 2, Subject = "Newsletter", IsRead = true, FromAddress = "News@example.test",
        };
        html.Id = await store.UpsertMessageAsync(html);
        try
        {
            await store.SaveBodyAsync(new MessageBody
            {
                MessageId = html.Id,
                Html = "<p class='internal-token'>Coverage &amp; <strong>проверка</strong>.</p>",
            });
            await store.UpdateSearchIndexAsync();
            var unified = (await store.GetUnifiedInboxAsync("COVERAGE & ПРОВЕРКА")).Single();
            Check(unified.Message.Id == html.Id && unified.Account.SignatureRtf == account.SignatureRtf);
            Check((await store.GetMessagesAsync(inbox.Id, "FROM:news@example.test")).Single().Id == html.Id);
            Check((await store.GetUnifiedInboxAsync("from:news@example.test   coverage")).Single().Message.Id == html.Id);
            Check((await store.GetUnifiedInboxAsync("from:news@example.test", filter: MessageFilter.Unread)).Count == 0);
            Check((await store.GetMessagesAsync(inbox.Id, "from:ews@example.test")).Count == 0);
            Check((await store.GetMessagesAsync(inbox.Id, "from:news@example.test reading this")).Count == 0);
            Check(MessageSearch.Parse("from: notes").Text == "from: notes");
            Check((await store.GetMessagesAsync(inbox.Id, "internal-token")).Count == 0);
            Check((await store.GetMessagesAsync(inbox.Id, "ov")).Single().Id == html.Id);
            Check((await store.GetMessagesAsync(inbox.Id, "VERAG")).Single().Id == html.Id);
            await store.SaveBodyAsync(new MessageBody { MessageId = html.Id, Text = "New \"phrase\" + [updated] OR abc" });
            Check((await store.GetMessagesAsync(inbox.Id, "updated")).Single().Id == html.Id);
            Check((await store.GetMessagesAsync(inbox.Id, "coverage")).Count == 0);
            await store.UpdateSearchIndexAsync();
            Check((await store.GetUnifiedInboxAsync("\"phrase\" + [updated] OR")).Single().Message.Id == html.Id);
            Check((await store.GetMessagesAsync(inbox.Id, "coverage")).Count == 0);
            html.Subject = "Replacement subject";
            await store.UpsertMessageAsync(html);
            await store.UpdateSearchIndexAsync();
            Check((await store.GetMessagesAsync(inbox.Id, "placement")).Single().Id == html.Id);
            Check((await store.GetMessagesAsync(inbox.Id, "Newsletter")).Count == 0);
            Check((await store.GetUnifiedInboxAsync("проверка", filter: MessageFilter.Unread)).Count == 0);
        }
        finally
        {
            await store.DeleteMessageAsync(html.Id);
        }

        Check((await store.GetUnifiedInboxAsync("placement")).Count == 0);
        Console.WriteLine("Case-insensitive search includes cached plain text and visible text in HTML-only messages.");
    }

    private static async Task CheckExtendedSearchAsync(SqliteMailStore store, MailAccount account, MailFolder inbox)
    {
        var first = new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 501, Subject = "Quarterly planning",
            ToAddresses = "alice@example.test, Bob <bob@example.test>", FromAddress = "sender@example.test",
            IsRead = false, IsFlagged = true, HasAttachments = true,
            Date = new DateTimeOffset(2024, 3, 10, 12, 0, 0, TimeSpan.Zero), Size = 500_000,
        };
        first.Id = await store.UpsertMessageAsync(first);
        var second = new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 502, Subject = "Other notice",
            ToAddresses = "carol@example.test", IsRead = true,
            Date = new DateTimeOffset(2024, 3, 20, 12, 0, 0, TimeSpan.Zero), Size = 2_500_000,
        };
        second.Id = await store.UpsertMessageAsync(second);
        try
        {
            await store.SaveBodyAsync(new MessageBody
            {
                MessageId = first.Id,
                Text = "plain fallback",
                Html = "<p>Visible <b>HTML-only</b> phrase</p>",
                Attachments = [new MailAttachment { FileName = "invoice-2026.pdf", ContentType = "application/pdf", Size = 123 }],
                AttachmentsLoaded = true,
            });
            await store.SaveBodyAsync(new MessageBody { MessageId = second.Id, Text = "unrelated body" });
            await store.UpdateSearchIndexAsync();

            async Task<long[]> Search(string query) =>
                (await store.GetMessagesAsync(inbox.Id, query)).Select(message => message.Id).ToArray();

            Check((await Search("alice@example.test")).Contains(first.Id));
            Check((await Search("to:alice@example.test")).SequenceEqual([first.Id]));
            Check((await Search("to:bob@example.test")).SequenceEqual([first.Id]));
            Check((await Search("subject:quarterly")).SequenceEqual([first.Id]));
            Check((await Search("subject:\"other notice\"")).SequenceEqual([second.Id]));
            Check((await Search("has:attachment")).SequenceEqual([first.Id]));
            var unread = await Search("is:unread");
            Check(unread.Contains(first.Id) && !unread.Contains(second.Id));
            var read = await Search("is:read");
            Check(read.Contains(second.Id) && !read.Contains(first.Id));
            Check((await Search("is:flagged")).SequenceEqual([first.Id]));
            Check((await Search("subject:notice is:unflagged")).SequenceEqual([second.Id]));
            Check((await Search("after:2024-03-15 subject:notice")).SequenceEqual([second.Id]));
            Check((await Search("before:2024-03-15 subject:planning")).SequenceEqual([first.Id]));
            Check((await Search("after:2024-03-10 before:2024-03-11 subject:planning")).SequenceEqual([first.Id]));
            Check((await Search("larger:1M subject:notice")).SequenceEqual([second.Id]));
            Check((await Search("smaller:1M subject:planning")).SequenceEqual([first.Id]));
            Check((await Search("larger:400000 subject:planning")).SequenceEqual([first.Id]));
            Check((await Search("smaller:400000 subject:planning")).Length == 0);
            Check((await Search("invoice-2026")).SequenceEqual([first.Id]));
            Check((await Search("invoice-2026.pdf")).SequenceEqual([first.Id]));
            Check((await Search("Visible HTML-only phrase")).SequenceEqual([first.Id]));
            Check((await store.GetUnifiedInboxAsync("invoice-2026.pdf")).Any(row => row.Message.Id == first.Id));

            Check(MessageSearch.Parse("from: notes").Text == "from: notes");
            var parsed = MessageSearch.Parse(
                "from:sender@example.test to:bob@example.test subject:\"quarterly planning\" has:attachment is:unread report");
            Check(parsed is
            {
                Sender: "sender@example.test", Recipient: "bob@example.test", Subject: "quarterly planning",
                HasAttachment: true, IsRead: false, Text: "report",
            });
            Check(MessageSearch.Parse("to:not-an-address stays text").Text == "to:not-an-address stays text");
            var fixedNow = new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero);
            var relative = MessageSearch.Parse("newer_than:7d older:2m", fixedNow);
            Check(relative.After == fixedNow.AddDays(-7) && relative.Before == fixedNow.AddDays(-60) &&
                  relative.Text.Length == 0);
            var filters = MessageSearch.Parse(
                "after:2024-03-10 before:2024-03-21 larger:2MB smaller:500K is:flagged", fixedNow);
            Check(filters is
            {
                After: not null, Before: not null, LargerThan: 2 * 1024 * 1024, SmallerThan: 500 * 1024,
                IsFlagged: true, HasAttachment: false, IsRead: null, Text: "",
            } && filters.After < filters.Before);
            Check(MessageSearch.Parse("after:2024-02-30").Text == "after:2024-02-30");
            Check(MessageSearch.Parse("larger:10XB").Text == "larger:10XB");
            Check(MessageSearch.Parse("newer:0d").Text == "newer:0d");
            Check(MessageSearch.Parse("older:999999999y").Text == "older:999999999y");
        }
        finally
        {
            await store.DeleteMessageAsync(first.Id);
            await store.DeleteMessageAsync(second.Id);
            await store.UpdateSearchIndexAsync();
        }

        Console.WriteLine("Search covers recipients, attachment names, HTML text, dates, sizes and query operators.");
    }

    private static async Task CheckRecipientAutocompleteAsync(SqliteMailStore store, MailAccount account)
    {
        var parsed = RecipientAddress.ParseList(
            "Alice One <alice.one@example.test>, bob.one@example.test; \"Two, Name\" <two.one@example.test>");
        Check(parsed.IsValid && parsed.Contacts.Count == 3);
        Check(parsed.Contacts[0] is { Name: "Alice One", Address: "alice.one@example.test" } &&
            parsed.Contacts[1].Address == "bob.one@example.test" &&
            parsed.Contacts[2] is { Name: "Two, Name", Address: "two.one@example.test" });
        Check(RecipientAddress.ParseList("alice.one@example.test, bad-address").InvalidValue == "bad-address");
        Check(!RecipientAddress.ParseList("alice.one@example.test; bad-address").IsValid);
        foreach (var invalid in new[]
                 {
                     "", "not-an-address", "@example.test", "a@", "a@b", "a@@b.test", "a b@example.test",
                     "a@example..test", "a@-example.test", "a@example.test.", ".a@example.test", "a.@example.test",
                 })
        {
            Check(!RecipientAddress.IsValidAddress(invalid));
        }

        foreach (var valid in new[]
                 {
                     "a@example.test", "first.last+tag@sub.example.test",
                     "a!#$%&'*+-/=?^_`{|}~@example.test",
                 })
        {
            Check(RecipientAddress.IsValidAddress(valid));
        }

        var bob = new RecipientContact("Bob Two", "bob.two@example.test");
        Check(RecipientAddress.CurrentSegment("alice@example.test, bo") == "bo");
        Check(RecipientAddress.QueryFromSegment("Alice <ali") == "ali");
        Check(RecipientAddress.CompleteSegment("alice@example.test, bo", bob) ==
            "alice@example.test, Bob Two <bob.two@example.test>");
        Check(RecipientAddress.Matches(bob, "bob two") && RecipientAddress.MatchRank(bob, "bob") == 1);
        Check(RecipientAddress.FormatList(parsed.Contacts) ==
            "Alice One <alice.one@example.test>, bob.one@example.test, \"Two, Name\" <two.one@example.test>");

        var folder = new MailFolder { AccountId = account.Id, FullName = "Recipient fixture", Role = FolderRole.Other };
        folder.Id = await store.SaveFolderAsync(folder);
        var cached = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 1, Subject = "Recipient cache",
            FromName = "Alice Sender", FromAddress = "alice.sender@example.test",
            ToAddresses = "Bob Recipient <bob.recipient@example.test>",
            CcAddresses = "Carol Copy <carol.copy@example.test>",
            Date = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        cached.Id = await store.UpsertMessageAsync(cached);
        await store.UpdateSearchIndexAsync();
        try
        {
            var roundTrip = (await store.GetMessageAsync(cached.Id))!;
            Check(roundTrip.CcAddresses == "Carol Copy <carol.copy@example.test>");
            Check((await store.GetMessagesAsync(folder.Id, "carol.copy@example.test")).Single().Id == cached.Id);
            Check((await store.GetMessagesAsync(folder.Id, "to:carol.copy@example.test")).Count == 0);

            var from = (await store.GetRecipientContactsAsync("alice.sender")).Single();
            var to = (await store.GetRecipientContactsAsync("bob.recipient")).Single();
            var cc = (await store.GetRecipientContactsAsync("carol.copy")).Single();
            Check(from is { Name: "Alice Sender", Address: "alice.sender@example.test" } &&
                to is { Name: "Bob Recipient", Address: "bob.recipient@example.test" } &&
                cc is { Name: "Carol Copy", Address: "carol.copy@example.test" });

            await store.RecordSentRecipientsAsync([new RecipientContact("Bob History", "bob.history@example.test")]);
            await store.RecordSentRecipientsAsync([new RecipientContact("", "BOB.HISTORY@example.test")]);
            var history = await store.GetRecipientContactsAsync("bob.history");
            Check(history.Count == 1 && history[0].Name == "Bob History");

            var recipientBox = new Mail.App.Controls.RecipientAutoCompleteBox();
            var styleKey = typeof(Mail.App.Controls.RecipientAutoCompleteBox)
                .GetProperty("StyleKeyOverride", BindingFlags.Instance | BindingFlags.NonPublic)?
                .GetValue(recipientBox);
            Check(styleKey == typeof(Avalonia.Controls.AutoCompleteBox));

            var compose = new ComposeViewModel(store, null!);
            compose.Load(account, "", "", "");
            for (var attempt = 0; attempt < 100 && compose.RecipientContacts.Count == 0; attempt++)
                await Task.Delay(20);
            Check(compose.RecipientContacts.Any(contact => contact.Address == "carol.copy@example.test"));
        }
        finally
        {
            await store.DeleteCachedFoldersAsync(account.Id, [folder.Id]);
            await store.UpdateSearchIndexAsync();
        }

        Console.WriteLine("Recipient autocomplete validates addresses, uses cached From/To/Cc and send history.");
    }
    private static async Task CheckConversations(SqliteMailStore store, MailAccount account, MailFolder inbox)
    {
        const string parentId = "parent@example.test";
        var otherAccount = new MailAccount { Id = Guid.NewGuid(), EmailAddress = "other@example.test" };
        await store.SaveAccountAsync(otherAccount);
        var otherInbox = new MailFolder { AccountId = otherAccount.Id, FullName = "INBOX", Role = FolderRole.Inbox };
        otherInbox.Id = await store.SaveFolderAsync(otherInbox);
        var sent = new MailFolder { AccountId = account.Id, FullName = "Sent", Role = FolderRole.Sent };
        sent.Id = await store.SaveFolderAsync(sent);
        var archive = new MailFolder { AccountId = account.Id, FullName = "Conversation archive", Role = FolderRole.Archive };
        archive.Id = await store.SaveFolderAsync(archive);
        var date = DateTimeOffset.UtcNow;
        var parent = await AddMessage(inbox, 101, parentId, "", date, "Parent search phrase");
        var reply = await AddMessage(inbox, 102, "reply@example.test", "missing@example.test", date.AddMinutes(1));
        var sentReply = await AddMessage(sent, 103, "sent@example.test", $"{parentId}\nmissing@example.test",
            date.AddMinutes(2), subject: "Sent reply");
        var sentOnly = await AddMessage(sent, 106, "sent-only@example.test", "", date.AddMinutes(3), subject: "Sent only");
        const string sentSearch = "Exclusive outbound phrase";
        await store.SaveBodyAsync(new MessageBody { MessageId = sentReply, Text = sentSearch });
        await store.SaveBodyAsync(new MessageBody { MessageId = sentOnly, Text = sentSearch });
        var unrelated = await AddMessage(inbox, 104, "independent@example.test", null, date);
        var other = await AddMessage(otherInbox, 105, "other@example.test", parentId, date);
        foreach (var id in new[] { parent, sentReply, unrelated })
            await store.SetMessageReadAsync(id, false);

        await store.UpdateSearchIndexAsync();
        var linked = await store.GetUnifiedInboxAsync(null, includeSent: true, conversationSeeds: [parent]);
        Check(linked.Select(row => row.Message.Id).ToHashSet().SetEquals([parent, reply, sentReply]));
        var missing = await store.GetCachedMessageUidsAsync(inbox.Id, missingThreadReferences: true);
        Check(missing.Contains(104u) && !missing.Contains(101u));
        Check((await store.GetMessageAsync(sentReply))?.ThreadReferences == $"{parentId}\nmissing@example.test");

        var sync = DispatchProxy.Create<IMailService, PartialSync>();
        using var vm = new MainViewModel(store, sync, new Credentials(), null!, null!, NullLogger<MainViewModel>.Instance);
        var reload = typeof(MainViewModel).GetMethod("ReloadSidebarAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)reload.Invoke(vm, [true, null, null])!;
        vm.SearchText = "Conversation fixture";
        await vm.SearchCommand.ExecuteAsync(null);
        Check(vm.GroupConversations && vm.Messages.Select(row => row.Message.Id).ToHashSet().SetEquals([reply, unrelated, other]));
        Check(vm.FolderSubtitle == "Conversations 3 · Messages 5");

        var recorder = (PartialSync)(object)sync;
        vm.StartSelectionCommand.Execute(null);
        vm.CheckRowCommand.Execute(vm.Messages.Single(row => row.Message.Id == reply));
        Check(vm.CheckedCount == 2 && vm.ReadingMessage is null);
        vm.CheckAllCommand.Execute(null);
        Check(vm.CheckedCount == 4);
        vm.CheckAllCommand.Execute(null);
        Check(vm.CheckedCount == 0);
        vm.CheckAllCommand.Execute(null);
        recorder.FailingAccount = otherAccount.Id;
        await vm.ApplySelectionCommand.ExecuteAsync(MessageStateChange.Flag);
        Check(recorder.Batches.Count == 2 && recorder.Batches.Any(batch => batch.Length == 3));
        Check(!vm.IsSelecting && vm.StatusText.Contains("3 of 4"));
        Check(await store.GetMessageAsync(parent) is { IsFlagged: true });
        Check(await store.GetMessageAsync(sentReply) is { IsFlagged: false });
        Check(await store.GetMessageAsync(other) is { IsFlagged: false });
        recorder.FailingAccount = null;
        vm.StartSelectionCommand.Execute(null);
        vm.CheckRowCommand.Execute(vm.Messages[^1]);
        vm.CheckRangeCommand.Execute(vm.Messages[0]);
        Check(vm.AllChecked && vm.CheckedCount == 4 && vm.Messages.All(row => row.IsChecked));
        vm.CheckRowCommand.Execute(vm.Messages[^1]);
        Check(!vm.AllChecked && vm.CheckedRows == vm.Messages.Count - 1 && !vm.Messages[^1].IsChecked);
        vm.CheckAllCommand.Execute(null);
        await vm.ApplySelectionCommand.ExecuteAsync(MessageStateChange.Unflag);
        Check(await store.GetMessageAsync(parent) is { IsFlagged: false });
        vm.SearchText = "Parent search phrase";
        await vm.SearchCommand.ExecuteAsync(null);
        foreach (var change in new[] { MessageStateChange.MarkRead, MessageStateChange.MarkUnread })
        {
            vm.StartSelectionCommand.Execute(null);
            vm.CheckAllCommand.Execute(null);
            Check(vm.CheckedCount == 1);
            await vm.ApplySelectionCommand.ExecuteAsync(change);
            Check((await store.GetMessageAsync(parent))!.IsRead == (change == MessageStateChange.MarkRead));
            Check(await store.GetMessageAsync(reply) is { IsRead: true });
            Check((await store.GetFolderAsync(inbox.Id))!.UnreadCount == (change == MessageStateChange.MarkRead ? 1 : 2));
        }
        vm.SearchText = "Conversation fixture";
        await vm.SearchCommand.ExecuteAsync(null);
        vm.SelectedMessage = vm.Messages.Single(row => row.Message.Id == reply);
        Check(vm.HasConversation && vm.ConversationMessages.Select(row => row.Message.Id).SequenceEqual([sentReply, reply, parent]));
        Check(vm.ConversationMessages.Select(row => row.FolderLabel).SequenceEqual(["Sent", "Inbox", "Inbox"]));
        var active = vm.SelectedMessage;
        var accessibleLabelChanged = false;
        active.PropertyChanged += (_, args) =>
            accessibleLabelChanged |= args.PropertyName == nameof(MessageListItem.ConversationAccessibleLabel);
        await vm.ToggleReadCommand.ExecuteAsync(active);
        Check(accessibleLabelChanged && active.ConversationAccessibleLabel.StartsWith("Unread · Inbox", StringComparison.Ordinal));
        await vm.ToggleReadCommand.ExecuteAsync(active);
        Check(active.ConversationAccessibleLabel.StartsWith("Inbox", StringComparison.Ordinal));
        Check(active.ShowUnread && vm.ConversationMessages.Count(member => member.IsUnread) == 2);
        await vm.MarkConversationReadCommand.ExecuteAsync(null);
        Check(!active.ShowUnread && vm.ConversationMessages.All(member => !member.IsUnread));
        Check(await store.GetMessageAsync(parent) is { IsRead: true });
        Check(await store.GetMessageAsync(sentReply) is { IsRead: true });
        Check(await store.GetMessageAsync(unrelated) is { IsRead: false });
        Check(vm.ReadOlderMessageCommand.CanExecute(null) && vm.ReadNewerMessageCommand.CanExecute(null));
        vm.ReadOlderMessageCommand.Execute(null);
        Check(vm.ReadingMessage?.Message.Id == parent && !vm.ReadOlderMessageCommand.CanExecute(null));
        vm.ReadOlderMessageCommand.Execute(null);
        Check(vm.ReadingMessage?.Message.Id == parent);
        vm.ReadNewerMessageCommand.Execute(null);
        vm.ReadNewerMessageCommand.Execute(null);
        Check(vm.SelectedMessage.Message.Id == reply && vm.ReadingMessage?.Message.Id == sentReply);
        Check(!vm.ReadNewerMessageCommand.CanExecute(null));

        vm.SearchText = "Parent search phrase";
        await vm.SearchCommand.ExecuteAsync(null);
        vm.SelectedMessage = vm.Messages.Single();
        Check(vm.ReadingMessage?.Message.Id == parent && vm.ConversationMessages.Count == 3);

        await vm.SearchSenderCommand.ExecuteAsync(null);
        Check(vm.SearchText == $"from:{parentId} Parent search phrase");
        Check(vm.Messages.Count == 1 && vm.ReadingMessage?.Message.Id == parent);

        vm.SearchText = sentSearch;
        await vm.SearchCommand.ExecuteAsync(null);
        vm.SelectedMessage = vm.Messages.Single();
        Check(vm.ReadingMessage?.Message.Id == sentReply && vm.ConversationMessages.Count == 3);
        Check(vm.FolderSubtitle == "Conversations 1 · Messages 3");
        Check(vm.MessageHtml.Contains(sentSearch, StringComparison.Ordinal));

        vm.GroupConversations = false;
        Check(!AppSettings.Load().GroupConversations);
        await vm.SearchCommand.ExecuteAsync(null);
        Check(vm.Messages.Count == 0);
        vm.SearchText = "Conversation fixture";
        await vm.SearchCommand.ExecuteAsync(null);
        Check(vm.Messages.Select(row => row.Message.Id).ToHashSet().SetEquals([parent, reply, unrelated, other]));
        Check(vm.FolderSubtitle == "4 messages");
        vm.SelectedMessage = vm.Messages.Single(row => row.Message.Id == reply);
        Check(!vm.HasConversation && vm.ConversationMessages.Count == 0);
        Check(!vm.ReadOlderMessageCommand.CanExecute(null) && !vm.ReadNewerMessageCommand.CanExecute(null));

        vm.GroupConversations = true;
        await vm.SearchCommand.ExecuteAsync(null);
        vm.SelectedMessage = vm.Messages.Single(row => row.Message.Id == reply);
        vm.CompactList = true;
        vm.ZoomInCommand.Execute(null);
        Check(AppSettings.Load() is { CompactList: true, ReadingZoom: 110 });
        vm.CompactList = false;
        vm.ResetZoomCommand.Execute(null);
        await vm.DeleteMessageCommand.ExecuteAsync(null);
        Check(await store.GetMessageAsync(reply) is null && vm.SelectedMessage?.Message.Id == parent);
        Check(vm.ReadingMessage?.Message.Id == parent && vm.ConversationMessages.Count == 2);
        vm.ReadNewerMessageCommand.Execute(null);
        Check(vm.ReadingMessage?.Message.Id == sentReply);
        await vm.ArchiveMessageCommand.ExecuteAsync(null);
        Check(await store.GetMessageAsync(sentReply) is null && vm.ReadingMessage?.Message.Id == parent && !vm.HasConversation);
        await vm.DeleteMessageCommand.ExecuteAsync(null);
        Check(vm.SelectedMessage is null && vm.ReadingMessage is null);

        vm.SearchText = "Conversation fixture";
        await vm.SearchCommand.ExecuteAsync(null);
        vm.StartSelectionCommand.Execute(null);
        vm.CheckAllCommand.Execute(null);
        await vm.MoveSelectionCommand.ExecuteAsync(FolderRole.Archive);
        Check(vm.IsSelecting && recorder.Moves.Count == 0); // Other account has no archive.
        await vm.MoveSelectionCommand.ExecuteAsync(FolderRole.Trash);
        Check(vm.IsSelecting && recorder.Moves.Count == 0);
        vm.EndSelectionCommand.Execute(null);
        var second = await AddMessage(inbox, 107, "second@example.test", "", date);
        await vm.SearchCommand.ExecuteAsync(null);
        vm.StartSelectionCommand.Execute(null);
        foreach (var row in vm.Messages.Where(row => row.Account.Id == account.Id))
            vm.CheckRowCommand.Execute(row);
        Check(vm.CheckedCount == 2);
        await store.UpdateSearchIndexAsync();
        await vm.MoveSelectionCommand.ExecuteAsync(FolderRole.Archive);
        Check(recorder.Moves.Single().Target == archive.Id);
        Check(recorder.Moves.Single().Ids.ToHashSet().SetEquals([unrelated, second]));
        Check(await store.GetMessageAsync(unrelated) is null && await store.GetMessageAsync(second) is null);
        Check(await store.GetMessageAsync(other) is not null && vm.Messages.Single().Message.Id == other);
        Check((await store.GetFolderAsync(inbox.Id))!.UnreadCount == 0);

        // Undoing a batch move restores every message to its original folder.
        Check(vm.CanUndoMessageAction);
        await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = archive.Id, Uid = 10104, MessageId = "independent@example.test",
            FromAddress = "independent@example.test", Subject = "Conversation fixture", Date = date, IsRead = true,
        });
        await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = archive.Id, Uid = 10107, MessageId = "second@example.test",
            FromAddress = "second@example.test", Subject = "Conversation fixture", Date = date, IsRead = true,
        });
        await vm.UndoMessageActionCommand.ExecuteAsync(null);
        Check(!vm.CanUndoMessageAction && vm.StatusText == LocalizationService.Instance["MessageRestored"]);
        Check(recorder.MoveCalls.Count == 2);
        Check(recorder.MoveCalls[1].Source == archive.Id && recorder.MoveCalls[1].Target == inbox.Id);
        Check(recorder.MoveCalls[1].Uids.ToHashSet().SetEquals([10104u, 10107u]));
        var restoredInbox = (await store.GetMessagesAsync(inbox.Id, null))
            .Where(message => message.Uid is 20104 or 20107).ToArray();
        Check(restoredInbox.Length == 2 &&
              restoredInbox.Any(message => message.MessageId == "independent@example.test") &&
              restoredInbox.Any(message => message.MessageId == "second@example.test"));
        Check((await store.GetMessagesAsync(archive.Id, null)).Count == 0);
        Check(vm.Messages.Count(row => row.Account.Id == account.Id) == 2);

        foreach (var id in new[] { sentOnly, unrelated, other }.Concat(restoredInbox.Select(message => message.Id)))
            await store.DeleteMessageAsync(id);
        await store.DeleteAccountAsync(otherAccount.Id);
        await store.DeleteCachedFoldersAsync(account.Id, [archive.Id]);
        Console.WriteLine("Conversations support search, navigation, deletion, archiving, undo and configurable grouping.");

        async Task<long> AddMessage(MailFolder folder, uint uid, string id, string? references, DateTimeOffset sentAt,
            string preview = "", string subject = "Conversation fixture") => await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = folder.AccountId, FolderId = folder.Id, Uid = uid, MessageId = id, ThreadReferences = references, FromAddress = id,
            Date = sentAt, Subject = subject, Preview = preview, IsRead = true,
        });
    }
}
