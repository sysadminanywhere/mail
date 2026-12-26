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
    private static async Task CheckRecoveryAsync(SqliteMailStore store, MailAccount account)
    {
        var source = Path.Combine(AppPaths.DataDirectory, "original.txt");
        await File.WriteAllTextAsync(source, "original");
        var compose = new ComposeViewModel(store, DispatchProxy.Create<IMailSender, MissingSentCopy>());
        compose.Load(account, "test@example.test", "First", "Body", [source]);
        Check(await compose.AutoSaveAsync());
        File.Delete(source);
        var draft = (await store.GetDraftsAsync()).Single();
        var copy = draft.AttachmentPaths.Single();
        Check(await File.ReadAllTextAsync(copy) == "original");
        File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddDays(-40));
        var orphan = copy + ".old";
        File.Copy(copy, orphan);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-40));
        await store.CleanupAttachmentsAsync();
        Check(File.Exists(copy) && !File.Exists(orphan));
        compose.Load(account, "", "", "", draft: draft);
        compose.Subject = "Second";
        Check(await compose.AutoSaveAsync());
        Check((await store.GetDraftsAsync()).Single().Subject == "Second");
        var sending = compose.SendCommand.ExecuteAsync(null);
        Check(compose.CanUndoSend);
        compose.UndoSendCommand.Execute(null);
        await sending;
        Check(!compose.IsBusy && !compose.CanUndoSend && compose.Outcome == ComposeOutcome.Closed);
        Check(await compose.DiscardChangesAsync());
        Check((await store.GetDraftsAsync()).Single().Subject == "First");
        await store.DeleteDraftAsync(draft.Id);
        await store.CleanupAttachmentsAsync();
        Check(!File.Exists(copy));
        compose.Load(account, "", "Temporary", "Unsaved");
        Check(await compose.AutoSaveAsync());
        Check(await compose.DiscardChangesAsync());
        Check((await store.GetDraftsAsync()).Count == 0);
    }

    private static void CheckDraft(SqliteMailStore store, MailAccount account)
    {
        var service = DispatchProxy.Create<IMailService, DraftProbe>();
        var probe = (DraftProbe)service;
        var compose = new ComposeViewModel(store, null!, mailService: service);
        var closed = false;
        compose.RequestClose += (_, _) => closed = true;
        const string quotedBody = "\n\n> Quoted message";
        compose.Load(account, "recipient@example.test", "Planning notes", quotedBody);
        const string formatting = "fixture-formatted-draft";
        compose.ReadRichText = () => formatting;
        compose.ReadHtml = () => "<b>Planning</b>";
        Check(compose.AutoSaveAsync(formatting).GetAwaiter().GetResult());
        Check(probe.Saves.Count == 0);
        probe.Offline = true;
        compose.SaveDraftCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(!closed && store.GetDraftsAsync().Result.Single().RemoteAccountId is null);
        probe.Offline = false;
        compose.SaveDraftCommand.ExecuteAsync(null).GetAwaiter().GetResult();

        var draft = store.GetDraftsAsync().GetAwaiter().GetResult().Single();
        Check(closed && draft.RemoteAccountId == account.Id && probe.Html == "<b>Planning</b>");
        Check(probe.Saves.Single().AccountId == account.Id && probe.Saves.Single().Id == draft.Id);
        Check(draft.Subject == "Planning notes" && draft.Body == $"\n\n-- \n{account.Signature}{quotedBody}" &&
            draft.To == "recipient@example.test" && draft.RichText == formatting);
        compose.Load(account, "", "", "", draft: draft);
        Check(compose.Body == draft.Body && compose.DraftRichText == formatting);
        compose.SaveDraftCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(probe.Saves.Count == 2 && probe.Saves[1].Id == draft.Id &&
            probe.Saves[1].RemoteAccountId == account.Id);
        store.DeleteDraftAsync(draft.Id).GetAwaiter().GetResult();
        Check(store.GetDraftsAsync().GetAwaiter().GetResult().Count == 0);
    }

    private static async Task CheckSendOutcomeAsync(SqliteMailStore store, MailAccount account)
    {
        var sender = DispatchProxy.Create<IMailSender, RecordingSender>();
        var recorder = (RecordingSender)sender;
        var compose = new ComposeViewModel(store, sender);
        compose.Load(account, "not-an-address", "Test", "Test body");
        Check(compose.SelectedAccount is not null);
        await compose.SendCommand.ExecuteAsync(null);
        Check(compose.StatusMessage == LocalizationService.Instance["InvalidEmail"] && recorder.Calls == 0);

        compose.To = "Recipient Test <recipient.history@example.test>";
        compose.Cc = "not-an-address";
        await compose.SendCommand.ExecuteAsync(null);
        Check(compose.StatusMessage == LocalizationService.Instance["InvalidEmail"] && recorder.Calls == 0);

        compose.Cc = "Alice Cc <alice.cc@example.test>";
        compose.Bcc = "bcc.history@example.test";
        await compose.SendCommand.ExecuteAsync(null);
        Check(compose.Outcome == ComposeOutcome.SentWithoutCopy && recorder.Calls == 1);
        Check(recorder.LastTo == "Recipient Test <recipient.history@example.test>" &&
            recorder.LastCc == "Alice Cc <alice.cc@example.test>" &&
            recorder.LastBcc == "bcc.history@example.test");

        var reopened = new SqliteMailStore(AppPaths.DatabasePath);
        var to = (await reopened.GetRecipientContactsAsync("recipient.history")).Single();
        var cc = (await reopened.GetRecipientContactsAsync("alice.cc")).Single();
        var bcc = (await reopened.GetRecipientContactsAsync("bcc.history")).Single();
        Check(to.Name == "Recipient Test" && cc.Name == "Alice Cc" && bcc.Address == "bcc.history@example.test");
    }

    private static async Task CheckSendReliabilityAsync(SqliteMailStore store, MailAccount account)
    {
        var loc = LocalizationService.Instance;
        var originalQueue = AppSettings.Current.UseOutboxQueue;
        var initialDraftIds = (await store.GetDraftsAsync()).Select(draft => draft.Id).ToHashSet();
        var initialOutboxIds = (await store.GetOutboxAsync()).Select(item => item.Id).ToHashSet();
        try
        {
            AppSettings.Current.UseOutboxQueue = false;
            AppSettings.Save();
            Check(!AppSettings.Load().UseOutboxQueue);

            var sender = DispatchProxy.Create<IMailSender, RecordingSender>();
            var recorder = (RecordingSender)sender;
            var compose = new ComposeViewModel(store, sender);
            compose.Load(account, "Reliable Recipient <reliable@example.test>", "Reliable subject", "Reliable body");
            await WaitUntilAsync(() => compose.SelectedAccount is not null);
            compose.Body = "Reliable body";
            MailDraft? draftAtSend = null;
            recorder.OnSend = () =>
            {
                draftAtSend = store.GetDraftsAsync().GetAwaiter().GetResult()
                    .FirstOrDefault(draft => draft.Subject == "Reliable subject");
            };
            recorder.Failure = new IOException("SMTP unavailable");
            await compose.SendCommand.ExecuteAsync(null);
            Check(draftAtSend is { Subject: "Reliable subject", Body: "Reliable body" } &&
                  recorder.Calls == 1 && compose.Outcome == ComposeOutcome.Closed &&
                  compose.StatusMessage.StartsWith(loc["SendFailed"], StringComparison.Ordinal));
            var failedDraft = (await store.GetDraftsAsync()).Single(draft => draft.Id == draftAtSend!.Id);
            Check(failedDraft.Subject == "Reliable subject" && failedDraft.Body == "Reliable body" &&
                  failedDraft.To == "Reliable Recipient <reliable@example.test>");
            Check(!(await store.GetOutboxAsync()).Any(item => item.DraftId == failedDraft.Id));
            await store.DeleteDraftAsync(failedDraft.Id);

            AppSettings.Current.UseOutboxQueue = true;
            AppSettings.Save();
            Check(AppSettings.Load().UseOutboxQueue);

            var attachmentSource = Path.Combine(AppPaths.DataDirectory, "outbox-source.txt");
            await File.WriteAllTextAsync(attachmentSource, "outbox attachment");
            var queuedSender = DispatchProxy.Create<IMailSender, RecordingSender>();
            var queuedRecorder = (RecordingSender)queuedSender;
            var queuedCompose = new ComposeViewModel(store, queuedSender);
            queuedCompose.Load(account, "Queued Recipient <queued@example.test>", "Queued subject", "Queued body",
                [attachmentSource]);
            queuedCompose.Cc = "queued.cc@example.test";
            queuedCompose.Bcc = "queued.bcc@example.test";
            queuedCompose.ReadHtml = () => "<p>Queued HTML</p>";
            queuedCompose.ReadRichText = () => "queued-richtext";
            await WaitUntilAsync(() => queuedCompose.SelectedAccount is not null);
            queuedCompose.Body = "Queued body";
            var closeRequested = false;
            queuedCompose.RequestClose += (_, result) => closeRequested |= result;
            queuedRecorder.Failure = new IOException("SMTP offline");
            await queuedCompose.SendCommand.ExecuteAsync(null);
            Check(queuedCompose.Outcome == ComposeOutcome.Queued && closeRequested &&
                  queuedRecorder.Calls == 1);
            var queuedDraft = (await store.GetDraftsAsync()).Single(draft => draft.Subject == "Queued subject");
            var queuedItem = (await store.GetOutboxAsync()).Single(item => item.DraftId == queuedDraft.Id);
            var queuedAttachment = await File.ReadAllTextAsync(queuedItem.AttachmentPaths.Single());
            Check(queuedItem.AccountId == account.Id && queuedItem.To == "Queued Recipient <queued@example.test>" &&
                  queuedItem.Cc == "queued.cc@example.test" && queuedItem.Bcc == "queued.bcc@example.test" &&
                  queuedItem.Subject == "Queued subject" && queuedItem.Body == "Queued body" &&
                  queuedItem.HtmlBody == "<p>Queued HTML</p>" && queuedItem.AttemptCount == 1 &&
                  queuedItem.LastAttemptAt is not null && queuedItem.LastError == "SMTP offline" &&
                  queuedItem.QueuedAt >= queuedDraft.UpdatedAt &&
                  queuedDraft.RichText == "queued-richtext" &&
                  queuedDraft.AttachmentPaths.SequenceEqual(queuedItem.AttachmentPaths) &&
                  queuedItem.AttachmentPaths.Single() != attachmentSource &&
                  queuedAttachment == "outbox attachment");

            var sync = DispatchProxy.Create<IMailService, PartialSync>();
            using var vm = new MainViewModel(store, sync, new Credentials(), null!, null!,
                NullLogger<MainViewModel>.Instance, mailSender: queuedSender);
            queuedRecorder.Failure = new IOException("Still offline");
            Check(await vm.RetryOutboxAsync() == 0);
            queuedItem = (await store.GetOutboxAsync()).Single(item => item.DraftId == queuedDraft.Id);
            Check(queuedItem.AttemptCount == 2 && queuedItem.LastError == "Still offline" &&
                  queuedRecorder.Calls == 2 &&
                  vm.StatusText.StartsWith(loc["OutboxSendFailed"], StringComparison.Ordinal));
            Check((await store.GetDraftsAsync()).Any(draft => draft.Id == queuedDraft.Id));

            var reopened = new ComposeViewModel(store, queuedSender);
            reopened.Load(account, string.Empty, string.Empty, string.Empty, draft: queuedDraft);
            await WaitUntilAsync(() => reopened.SelectedAccount is not null);
            reopened.Subject = "Queued updated";
            reopened.Body = "Updated body";
            await reopened.SendCommand.ExecuteAsync(null);
            Check(reopened.Outcome == ComposeOutcome.Queued && queuedRecorder.Calls == 3);
            var deduplicated = await store.GetOutboxAsync();
            var updatedItem = deduplicated.Single(item => item.DraftId == queuedDraft.Id);
            var updatedDraft = (await store.GetDraftsAsync()).Single(draft => draft.Id == queuedDraft.Id);
            Check(deduplicated.Count(item => item.DraftId == queuedDraft.Id) == 1 &&
                  updatedItem.Id == queuedItem.Id && updatedItem.Subject == "Queued updated" &&
                  updatedItem.Body == "Updated body" && updatedItem.AttemptCount == 3 &&
                  updatedItem.LastError == "Still offline" && updatedDraft.Subject == "Queued updated" &&
                  updatedDraft.Body == "Updated body" && updatedItem.QueuedAt >= updatedDraft.UpdatedAt);

            queuedRecorder.Failure = null;
            queuedRecorder.Result = true;
            Check(await vm.RetryOutboxAsync() == 1);
            Check((await store.GetOutboxAsync()).All(item => item.DraftId != queuedDraft.Id));
            Check((await store.GetDraftsAsync()).All(draft => draft.Id != queuedDraft.Id));
            Check(queuedRecorder.Calls == 4 && queuedRecorder.LastTo == updatedItem.To &&
                  queuedRecorder.LastCc == updatedItem.Cc && queuedRecorder.LastBcc == updatedItem.Bcc &&
                  queuedRecorder.LastSubject == "Queued updated" && queuedRecorder.LastBody == "Updated body" &&
                  queuedRecorder.LastAttachments is not null &&
                  queuedRecorder.LastAttachments.SequenceEqual(updatedItem.AttachmentPaths) &&
                  vm.StatusText == loc.Format("OutboxSent", "Queued updated"));
            var sentAddresses = (await store.GetRecipientContactsAsync(null, 1000))
                .Select(contact => contact.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(sentAddresses.Contains("queued@example.test") && sentAddresses.Contains("queued.cc@example.test") &&
                  sentAddresses.Contains("queued.bcc@example.test"));
            Check(await vm.RetryOutboxAsync() == 0 && queuedRecorder.Calls == 4);

            var newerDraftId = Guid.NewGuid();
            await store.SaveDraftAsync(new MailDraft(newerDraftId, account.Id, "newer@example.test", "", "",
                "Edited queued draft", "Keep edits", [], DateTimeOffset.UtcNow));
            var newerItem = new MailOutboxItem(Guid.NewGuid(), account.Id, "newer@example.test", "", "",
                "Queued old", "Old body", [], DateTimeOffset.UtcNow.AddSeconds(-1), DraftId: newerDraftId);
            await store.SaveOutboxItemAsync(newerItem);
            Check(await vm.RetryOutboxAsync() == 1);
            Check((await store.GetOutboxAsync()).All(item => item.Id != newerItem.Id));
            Check((await store.GetDraftsAsync()).SingleOrDefault(draft => draft.Id == newerDraftId) is
                { Subject: "Edited queued draft", Body: "Keep edits" });
            await store.DeleteDraftAsync(newerDraftId);

            var missingPath = Path.Combine(AppPaths.DataDirectory, "missing-queued.txt");
            if (File.Exists(missingPath))
                File.Delete(missingPath);
            var missingItem = new MailOutboxItem(Guid.NewGuid(), account.Id, "missing@example.test", "", "",
                "Missing attachment", "Body", [missingPath], DateTimeOffset.UtcNow);
            await store.SaveOutboxItemAsync(missingItem);
            var callsBeforeMissing = queuedRecorder.Calls;
            Check(await vm.RetryOutboxAsync() == 0 && queuedRecorder.Calls == callsBeforeMissing);
            var failedMissing = (await store.GetOutboxAsync()).Single(item => item.Id == missingItem.Id);
            Check(failedMissing.AttemptCount == 1 && failedMissing.LastError is not null &&
                  failedMissing.LastError.Contains("missing-queued.txt", StringComparison.Ordinal));
            await store.DeleteOutboxItemAsync(missingItem.Id);

            var cleanupDirectory = Path.Combine(AppPaths.DataDirectory, "DraftAttachments", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(cleanupDirectory);
            var cleanupPath = Path.Combine(cleanupDirectory, "queued.txt");
            await File.WriteAllTextAsync(cleanupPath, "queued attachment");
            File.SetLastWriteTimeUtc(cleanupPath, DateTime.UtcNow.AddDays(-40));
            var cleanupItem = new MailOutboxItem(Guid.NewGuid(), account.Id, "cleanup@example.test", "", "",
                "Cleanup", "Body", [cleanupPath], DateTimeOffset.UtcNow);
            await store.SaveOutboxItemAsync(cleanupItem);
            await store.CleanupAttachmentsAsync();
            Check(File.Exists(cleanupPath));
            await store.DeleteOutboxItemAsync(cleanupItem.Id);
            File.Delete(cleanupPath);
            Directory.Delete(cleanupDirectory);

            var migrationPath = Path.Combine(AppPaths.DataDirectory, "outbox-migration.db");
            var legacyStore = new SqliteMailStore(migrationPath);
            await legacyStore.InitializeAsync();
            var legacyAccount = new MailAccount { Id = Guid.NewGuid(), EmailAddress = "migration@example.test" };
            await legacyStore.SaveAccountAsync(legacyAccount);
            await using (var connection = new SqliteConnection($"Data Source={migrationPath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DROP TABLE Outbox;";
                await command.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();
            var upgradedStore = new SqliteMailStore(migrationPath);
            await upgradedStore.InitializeAsync();
            var migrationItem = new MailOutboxItem(Guid.NewGuid(), legacyAccount.Id, "migration@example.test", "",
                "", "Migration", "Body", [], DateTimeOffset.UtcNow);
            await upgradedStore.SaveOutboxItemAsync(migrationItem);
            Check((await upgradedStore.GetOutboxAsync()).Single().Id == migrationItem.Id);
            await upgradedStore.DeleteOutboxItemAsync(migrationItem.Id);
            Check((await upgradedStore.GetOutboxAsync()).Count == 0);

            Console.WriteLine("Send saves drafts before and after SMTP errors, queues failures once and retries on demand.");
        }
        finally
        {
            AppSettings.Current.UseOutboxQueue = originalQueue;
            AppSettings.Save();
            foreach (var item in await store.GetOutboxAsync())
                if (!initialOutboxIds.Contains(item.Id))
                    await store.DeleteOutboxItemAsync(item.Id);
            foreach (var draft in await store.GetDraftsAsync())
                if (!initialDraftIds.Contains(draft.Id))
                    await store.DeleteDraftAsync(draft.Id);
        }
    }

}
