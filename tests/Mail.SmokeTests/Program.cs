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
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is [var operation, var directory] && operation is "seed" or "check")
        {
            CheckInstallerData(operation, directory).GetAwaiter().GetResult();
            return;
        }

        var fixtureDirectory = Path.Combine(Path.GetTempPath(), $"MailSmoke-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("MAILAPP_DATA_DIRECTORY", fixtureDirectory);
        LocalizationService.Instance.SetLanguage("en", persist: false);
        var store = new SqliteMailStore(AppPaths.DatabasePath);
        store.InitializeAsync().GetAwaiter().GetResult();
        var account = new MailAccount
        {
            Id = Guid.NewGuid(), EmailAddress = "mail@example.test",
            Signature = "Mail Team", SignatureRtf = @"{\rtf1\ansi\b Mail Team}",
        };
        store.SaveAccountAsync(account).GetAwaiter().GetResult();
        var storedAccount = store.GetAccountsAsync().GetAwaiter().GetResult().Single();
        Check(storedAccount.Signature == account.Signature && storedAccount.SignatureRtf == account.SignatureRtf);
        var folder = new MailFolder { AccountId = account.Id, FullName = "INBOX", Role = FolderRole.Inbox };
        folder.Id = store.SaveFolderAsync(folder).GetAwaiter().GetResult();
        if (args is ["benchmark", var size] && int.Parse(size) is 100000 or 500000)
        {
            BenchmarkInbox(store, folder, int.Parse(size)).GetAwaiter().GetResult();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(fixtureDirectory, recursive: true);
            return;
        }
        var summary = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 1, Subject = "First message", IsRead = true
        };
        summary.Id = store.UpsertMessageAsync(summary).GetAwaiter().GetResult();
        store.SaveBodyAsync(new MessageBody { MessageId = summary.Id, Text = "Reading this message" }).GetAwaiter().GetResult();
        CheckAttachmentPreview(fixtureDirectory);
        CheckBodySearch(store, account, folder).GetAwaiter().GetResult();
        CheckExtendedSearchAsync(store, account, folder).GetAwaiter().GetResult();
        CheckConversations(store, account, folder).GetAwaiter().GetResult();
        CheckMicrosoftOAuthAsync(store, account).GetAwaiter().GetResult();
        var sync = DispatchProxy.Create<IMailService, PartialSync>();
        var partialSync = (PartialSync)(object)sync;
        using var vm = new MainViewModel(store, sync, new Credentials(), null!, null!, NullLogger<MainViewModel>.Instance);
        var reload = typeof(MainViewModel).GetMethod("ReloadSidebarAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((Task)reload.Invoke(vm, [true, null, null])!).GetAwaiter().GetResult();
        vm.SearchCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        var selected = vm.Messages.Single();
        vm.SelectedMessage = selected;
        var originalHtml = vm.MessageHtml;
        Check(originalHtml.Contains("Reading this message"));
        vm.SearchText = "unsubmitted query";
        store.SetMessageFlaggedAsync(summary.Id, true).GetAwaiter().GetResult();
        vm.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(ReferenceEquals(vm.SelectedMessage, selected) && vm.Messages.Single() == selected);
        Check(vm.MessageHtml == originalHtml && vm.HasSelectedMessage && selected.IsFlagged);
        Check(vm.StatusText.StartsWith(LocalizationService.Instance["SyncFailed"]) && vm.StatusText.Contains("Archive"));
        var failedAccount = vm.SidebarItems.Single(item => item.Kind == SidebarItemKind.Account && item.Account?.Id == account.Id);
        Check(failedAccount.HasError && failedAccount.ErrorText.Contains("Archive"));
        partialSync.SyncFailures = [];
        vm.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        var recoveredAccount = vm.SidebarItems.Single(item => item.Kind == SidebarItemKind.Account && item.Account?.Id == account.Id);
        Check(!recoveredAccount.HasError && recoveredAccount.ErrorText.Length == 0);
        partialSync.SyncFailures = ["Archive"];
        vm.SearchText = "";
        vm.SearchCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        vm.ActiveMessageFilter = MessageFilter.Flagged;
        vm.SearchCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(vm.Messages.Count == 1);
        vm.ToggleFlagCommand.ExecuteAsync(vm.Messages.Single()).GetAwaiter().GetResult();
        Check(vm.Messages.Count == 0);
        vm.ActiveMessageFilter = MessageFilter.All;
        vm.SearchCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        vm.ToggleReadCommand.ExecuteAsync(vm.Messages.Single()).GetAwaiter().GetResult();
        vm.ActiveMessageFilter = MessageFilter.Unread;
        vm.SearchCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(vm.Messages.Count == 1);
        vm.ToggleReadCommand.ExecuteAsync(vm.Messages.Single()).GetAwaiter().GetResult();
        Check(vm.Messages.Count == 0);
        store.DeleteMessageAsync(summary.Id).GetAwaiter().GetResult();
        vm.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(vm.SelectedMessage is null && vm.MessageHtml.Length == 0 && !vm.HasSelectedMessage);
        var older = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 41,
            Subject = "Sort fixture: Alpha", FromName = "Zulu", Date = DateTimeOffset.UtcNow.AddDays(-1),
            IsRead = true, IsFlagged = true,
        };
        older.Id = store.UpsertMessageAsync(older).GetAwaiter().GetResult();
        var newer = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 42,
            Subject = "Sort fixture: Zulu", FromName = "Alpha", Date = DateTimeOffset.UtcNow,
            IsRead = true, IsFlagged = true,
        };
        newer.Id = store.UpsertMessageAsync(newer).GetAwaiter().GetResult();
        store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 43,
            Subject = "Unrelated message", IsRead = true, IsFlagged = true,
        }).GetAwaiter().GetResult();
        store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 44,
            Subject = "Sort fixture: unflagged", IsRead = true,
        }).GetAwaiter().GetResult();
        store.SaveBodyAsync(new MessageBody { MessageId = newer.Id, Text = "Keep this open" }).GetAwaiter().GetResult();
        vm.ActiveMessageFilter = MessageFilter.Flagged;
        vm.SearchText = "Sort fixture";
        vm.SearchCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(vm.Messages.Select(row => row.Message.Id).SequenceEqual([newer.Id, older.Id]));
        var openDuringSort = vm.Messages[0];
        vm.SelectedMessage = openDuringSort;
        foreach (var (sort, first, second) in new[]
        {
            (MessageSortOrder.OldestFirst, older.Id, newer.Id),
            (MessageSortOrder.SenderAscending, newer.Id, older.Id),
            (MessageSortOrder.SenderDescending, older.Id, newer.Id),
            (MessageSortOrder.SubjectAscending, older.Id, newer.Id),
            (MessageSortOrder.SubjectDescending, newer.Id, older.Id),
        })
        {
            vm.MessageSort = sort;
            vm.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Check(vm.Messages.Select(row => row.Message.Id).SequenceEqual([first, second]));
            Check(ReferenceEquals(vm.SelectedMessage, openDuringSort) && vm.MessageHtml.Contains("Keep this open"));
        }
        Check(AppSettings.Load().MessageSort == MessageSortOrder.SubjectDescending);
        Console.WriteLine("Message sorting respects search and flags, preserves the open message, and persists.");
        Check(!vm.IsSyncing && vm.SelectedSidebarItem?.IsUnified == true);
        Check(vm.CreateFolderCommand.CanExecute(null) && !vm.RenameFolderCommand.CanExecute(null));
        vm.SelectedSidebarItem = SidebarItem.CreateFolder(account, folder);
        Check(vm.CreateFolderCommand.CanExecute(null) && !vm.RenameFolderCommand.CanExecute(null));
        var regular = new MailFolder { AccountId = account.Id, FullName = "Projects", Role = FolderRole.Other };
        vm.SelectedSidebarItem = SidebarItem.CreateFolder(account, regular);
        Check(vm.CreateFolderCommand.CanExecute(null) && vm.RenameFolderCommand.CanExecute(null));
        vm.IsSyncing = true;
        Check(!vm.CreateFolderCommand.CanExecute(null) && !vm.RenameFolderCommand.CanExecute(null));
        vm.IsSyncing = false;
        vm.SelectedSidebarItem = SidebarItem.CreateFolder(new MailAccount { IsEnabled = false }, regular);
        Check(!vm.CreateFolderCommand.CanExecute(null) && !vm.RenameFolderCommand.CanExecute(null));
        vm.SelectedSidebarItem = null;
        Check(!vm.CreateFolderCommand.CanExecute(null) && !vm.RenameFolderCommand.CanExecute(null));
        Console.WriteLine("Folder actions reflect the selection, account state, and sync.");
        CheckFolderSyncCheckpointAsync(store, account).GetAwaiter().GetResult();
        CheckImages();
        CheckUpdatesAsync().GetAwaiter().GetResult();
        var other = new MailAccount { Id = Guid.NewGuid() };
        store.SaveAccountAsync(other).GetAwaiter().GetResult();
        var keep = store.SaveFolderAsync(new MailFolder { AccountId = other.Id, FullName = "INBOX" }).GetAwaiter().GetResult();
        store.DeleteCachedFoldersAsync(account.Id, [folder.Id, keep]).GetAwaiter().GetResult();
        Check(store.GetFolderAsync(folder.Id).GetAwaiter().GetResult() is null);
        Check(store.GetFolderAsync(keep).GetAwaiter().GetResult() is not null);
        CheckDraft(store, account);
        CheckRecoveryAsync(store, account).GetAwaiter().GetResult();
        CheckSendOutcomeAsync(store, account).GetAwaiter().GetResult();
        CheckSendReliabilityAsync(store, account).GetAwaiter().GetResult();
        CheckRecipientAutocompleteAsync(store, account).GetAwaiter().GetResult();
        CheckFolderManagementAsync(store).GetAwaiter().GetResult();
        CheckStartTls(store).GetAwaiter().GetResult();
        CheckImapConversationBackfillAsync(store, account).GetAwaiter().GetResult();
        CheckImapIncrementalSyncAsync(store, account).GetAwaiter().GetResult();
        CheckImapIdleAsync("* 2 EXISTS", requiresReconciliation: false).GetAwaiter().GetResult();
        CheckImapIdleAsync("* 1 FETCH (UID 1 FLAGS (\\Deleted))", requiresReconciliation: true).GetAwaiter().GetResult();
        CheckImapIdleAsync("* 1 EXPUNGE", requiresReconciliation: true).GetAwaiter().GetResult();
        CheckMimeAttachmentsAsync(store, account).GetAwaiter().GetResult();
        CheckBodyContentRefreshAsync(store, account).GetAwaiter().GetResult();
        CheckAttachmentCachePersistAsync(store, account).GetAwaiter().GetResult();
        CheckForwardViewAndPrintAsync(store, account).GetAwaiter().GetResult();
        CheckMailScheduleAsync().GetAwaiter().GetResult();
        CheckDiagnosticsAsync(store, account).GetAwaiter().GetResult();
        CheckKeyboardShortcutsAndDragAsync(store, account).GetAwaiter().GetResult();
        Console.WriteLine("Draft persistence, remote images, folder ownership and sent-copy warning passed.");
        Console.WriteLine("Refresh preserves open messages and unapplied search, reports partial errors and clears removed messages.");
    }

    private static async Task BenchmarkInbox(SqliteMailStore store, MailFolder folder, int size)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={AppPaths.DatabasePath}");
        db.Open();
        using var seed = db.CreateCommand();
        seed.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < $size)
            INSERT INTO Messages(AccountId, FolderId, Uid, MessageId, Subject, FromAddress, Date, Preview)
            SELECT $account, $folder, i, i || '@mail.test', 'Report ' || i, 'test@example.test',
                   strftime('%Y-%m-%dT%H:%M:%S.0000000+00:00','2025-01-01','+' || i || ' seconds'), 'Quarterly report'
            FROM n;
            INSERT INTO Bodies(MessageId, Text)
            SELECT Id, CASE WHEN Uid % 1000 = 0 THEN 'special phrase' ELSE 'Regular message' END FROM Messages;
            """;
        seed.Parameters.AddWithValue("$size", size);
        seed.Parameters.AddWithValue("$account", folder.AccountId.ToString("D"));
        seed.Parameters.AddWithValue("$folder", folder.Id);
        seed.ExecuteNonQuery();
        var indexing = System.Diagnostics.Stopwatch.StartNew();
        await store.UpdateSearchIndexAsync();
        Console.WriteLine($"Indexing {size}: {indexing.ElapsedMilliseconds} ms");
        foreach (var query in new string?[] { null, "special phrase" })
        {
            GC.Collect();
            var start = GC.GetTotalAllocatedBytes(true);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var rows = await store.GetUnifiedInboxAsync(query);
            timer.Stop();
            Check(rows.Count == (query == null ? size : size / 1000));
            Console.WriteLine($"{size} {query ?? "inbox"}: {timer.ElapsedMilliseconds} ms, {(GC.GetTotalAllocatedBytes(true) - start) / 1048576d:F1} MiB allocated, {rows.Count} results");
            if (query is not null)
            {
                timer.Restart();
                var context = await store.GetUnifiedInboxAsync(null, includeSent: true,
                    conversationSeeds: rows.Select(row => row.Message.Id).ToArray());
                Check(context.Count == rows.Count);
                Console.WriteLine($"Conversation context: {timer.ElapsedMilliseconds} ms");
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    private static void Check(bool success, [CallerArgumentExpression(nameof(success))] string? assertion = null)
    {
        if (!success)
        {
            throw new InvalidOperationException($"Regression check failed: {assertion}");
        }
    }
}
