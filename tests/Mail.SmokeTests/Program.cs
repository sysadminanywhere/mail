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

internal static class Program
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

    private static async Task CheckKeyboardShortcutsAndDragAsync(SqliteMailStore store, MailAccount account)
    {
        var inbox = new MailFolder { AccountId = account.Id, FullName = "Keyboard INBOX", Role = FolderRole.Inbox };
        inbox.Id = await store.SaveFolderAsync(inbox);
        var archive = new MailFolder { AccountId = account.Id, FullName = "Keyboard Archive", Role = FolderRole.Archive };
        archive.Id = await store.SaveFolderAsync(archive);

        var date = DateTimeOffset.UtcNow.AddDays(-2);
        var m1 = await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 501, Subject = "First", IsRead = true, Date = date.AddMinutes(-2),
        });
        var m2 = await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 502, Subject = "Second", IsRead = false, Date = date.AddMinutes(-1),
        });
        var m3 = await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 503, Subject = "Third", IsRead = true, Date = date,
        });
        await store.SaveBodyAsync(new MessageBody { MessageId = m1, Text = "First body", ContentVersion = MessageBody.CurrentContentVersion });
        await store.SaveBodyAsync(new MessageBody { MessageId = m2, Text = "Second body", ContentVersion = MessageBody.CurrentContentVersion });
        await store.SaveBodyAsync(new MessageBody { MessageId = m3, Text = "Third body", ContentVersion = MessageBody.CurrentContentVersion });

        var sync = DispatchProxy.Create<IMailService, PartialSync>();
        var compose = new RecordingComposeService();
        using var vm = new MainViewModel(store, sync, new Credentials(), null!, compose,
            NullLogger<MainViewModel>.Instance);
        var reload = typeof(MainViewModel).GetMethod("ReloadSidebarAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var load = typeof(MainViewModel).GetMethod("LoadMessagesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)reload.Invoke(vm, [true, null, null])!);
        await ((Task)load.Invoke(vm, [false, null])!);

        var first = vm.Messages.First(row => row.Message.Id == m1);
        var second = vm.Messages.First(row => row.Message.Id == m2);

        // Toggling read on a message row updates both cache and UI state.
        await vm.ToggleReadCommand.ExecuteAsync(first);
        Check(!(await store.GetMessageAsync(m1))!.IsRead);
        await vm.ToggleReadCommand.ExecuteAsync(first);
        Check((await store.GetMessageAsync(m1))!.IsRead);

        // Open the second message for reading; opening marks it as read.
        vm.ReadingMessage = second;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (!vm.HasSelectedMessage || vm.IsLoadingMessage)
                await Task.Delay(20, timeout.Token);
            while (!(await store.GetMessageAsync(m2))!.IsRead)
                await Task.Delay(20, timeout.Token);
        }
        Check(vm.ReadingMessage?.Message.Id == m2);

        // V toggles read on the reading message.
        await vm.ToggleReadCommand.ExecuteAsync(null);
        Check(!(await store.GetMessageAsync(m2))!.IsRead);
        await vm.ToggleReadCommand.ExecuteAsync(null);
        Check((await store.GetMessageAsync(m2))!.IsRead);

        // E archives the reading message.
        await vm.ArchiveMessageCommand.ExecuteAsync(null);
        Check((await store.GetMessageAsync(m2)) is null);
        Check(vm.ReadingMessage is null);

        // Re-open the first message and forward it (F).
        vm.ReadingMessage = vm.Messages.First(row => row.Message.Id == m1);
        using (var timeout2 = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (!vm.HasSelectedMessage || vm.IsLoadingMessage)
                await Task.Delay(20, timeout2.Token);
        }
        await vm.ForwardCommand.ExecuteAsync(null);
        Check(compose.Calls.Count == 1 && compose.Calls[0].Subject == "Fwd: First");
        Check(vm.ReadingMessage?.Message.Id == m1);

        // SidebarItem drag-over state toggles.
        var folderItem = new SidebarItem { Kind = SidebarItemKind.Folder, Title = "Inbox", Folder = inbox, Account = account };
        Check(!folderItem.IsDragOver);
        folderItem.IsDragOver = true;
        Check(folderItem.IsDragOver);
        folderItem.IsDragOver = false;
        Check(!folderItem.IsDragOver);

        await store.DeleteMessageAsync(m1);
        await store.DeleteMessageAsync(m3);
        Console.WriteLine("Keyboard shortcuts (read toggle, archive, forward) and drag-over state passed.");
    }

    private static async Task CheckFolderSyncCheckpointAsync(SqliteMailStore store, MailAccount account)
    {
        var folder = new MailFolder { AccountId = account.Id, FullName = "Sync fixture" };
        folder.Id = await store.SaveFolderAsync(folder);
        await store.PrepareFolderSyncAsync(folder.Id, 123, reset: false);

        await store.UpsertMessagesAsync([
            new MessageSummary { AccountId = account.Id, FolderId = folder.Id, Uid = 1, Subject = "First batch" },
            new MessageSummary { AccountId = account.Id, FolderId = folder.Id, Uid = 2, Subject = "First batch" },
        ]);
        var partial = await store.GetFolderAsync(folder.Id);
        Check(partial is { UidValidity: 123, UidNext: 0, LastSyncedAt: null });
        Check((await store.GetCachedMessageUidsAsync(folder.Id)).Order().SequenceEqual([1u, 2u]));

        var original = (await store.GetMessagesAsync(folder.Id, null)).Single(message => message.Uid == 1);
        await store.UpsertMessagesAsync([
            new MessageSummary { AccountId = account.Id, FolderId = folder.Id, Uid = 1, Subject = "Updated" },
        ]);
        Check((await store.GetMessageAsync(original.Id))?.Subject == "Updated");

        await store.SaveBodyAsync(new MessageBody { MessageId = original.Id, Text = "Existing cached body" });
        await store.UpdateCachedMessagesAsync(folder.Id, 999, [(1u, true, true, "wrong-generation@example.test")]);
        Check(await store.GetMessageAsync(original.Id) is { IsRead: false, IsFlagged: false, ThreadReferences: null });
        await store.UpdateCachedMessagesAsync(folder.Id, 123, [
            (1u, true, true, "parent@example.test"),
            (2u, null, null, ""),
        ]);
        Check(await store.GetMessageAsync(original.Id) is
            { Subject: "Updated", IsRead: true, IsFlagged: true, ThreadReferences: "parent@example.test" });
        Check((await store.GetBodyAsync(original.Id))?.Text == "Existing cached body");
        Check((await store.GetCachedMessageUidsAsync(folder.Id, missingThreadReferences: true)).Count == 0);
        Check(await store.GetFolderAsync(folder.Id) is { UnreadCount: 1 });

        await store.UpdateCachedMessagesAsync(folder.Id, 123, [(1u, false, null, "other@example.test")]);
        Check(await store.GetMessageAsync(original.Id) is
            { IsRead: false, IsFlagged: true, ThreadReferences: "parent@example.test" });

        await store.RefreshFolderCountsAsync(folder.Id);
        await store.PrepareFolderSyncAsync(folder.Id, 456, reset: true);
        Check((await store.GetCachedMessageUidsAsync(folder.Id)).Count == 0);
        Check(await store.GetFolderAsync(folder.Id) is { UidValidity: 456, TotalCount: 0, LastSyncedAt: null });
        Console.WriteLine("Folder sync checkpoints preserve partial batches and reset changed UID validity atomically.");
    }

    private static async Task CheckUpdatesAsync()
    {
        const string filename = "Mail-0.2.0-win-x64-setup.exe";
        const string suffix = "win-x64-setup.exe";
        const string assetListing = """
            [
              {"tag_name":"v9.0.0","draft":true,"assets":[]},
              {"tag_name":"v0.3.0","assets":[{"name":"Mail-0.3.0-osx-arm64.pkg","state":"uploaded","size":4,"digest":"sha256:DIGEST"}]},
              {"tag_name":"v0.4.0","assets":[{"name":"Mail-0.4.0-win-x64-setup.exe","state":"uploaded","size":4,"digest":null}]},
              {"tag_name":"v0.5.0-preview.1","assets":[{"name":"Mail-0.5.0-win-x64-setup.exe","state":"uploaded","size":4,"digest":"sha256:DIGEST"}]},
              {"tag_name":"v0.1.1","assets":[{"name":"Mail-0.1.1-win-x64-setup.exe","state":"uploaded","size":4,"digest":"sha256:DIGEST"}]},
              {"tag_name":"v0.2.0","assets":[{"name":"Mail-0.2.0-win-x64-setup.exe","state":"uploaded","size":4,"digest":"sha256:DIGEST"}]}
            ]
            """;
        byte[] contents = [3, 5, 7, 9];
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contents));

        Check(UpdateVersion.TryParseTag("v0.1.0", out var older));
        Check(UpdateVersion.TryParseTag("v0.2.0", out var newer) && newer.CompareTo(older) > 0);
        Check(older.DisplayName == "0.1.0" && newer.DisplayName == "0.2.0");
        Check(!UpdateVersion.TryParseTag("v0.2.0+42", out _) && !UpdateVersion.TryParseTag("v0.2.0.42", out _) &&
            !UpdateVersion.TryParseTag("v0.2", out _));

        var corrupt = false;
        var unsafeRedirect = false;
        using var updates = new ReleaseUpdates(new HttpClient(new UpdateHttpHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(assetListing.Replace("DIGEST", digest), System.Text.Encoding.UTF8, "application/json"),
                };

            if (request.RequestUri.Host == "github.com")
                return new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri(unsafeRedirect
                        ? "https://example.test/untrusted"
                        : "https://release-assets.githubusercontent.com/installer") },
                };

            Check(request.RequestUri.Host == "release-assets.githubusercontent.com");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(corrupt ? [1, 2, 3, 4] : contents),
            };
        })));
        var update = await updates.CheckAsync(older, suffix, CancellationToken.None);
        Check(update is not null && update.Version == newer && update.FileName == filename);
        Check(await updates.CheckAsync(newer, suffix, CancellationToken.None) is null);

        var installer = await updates.DownloadAsync(update!, null, CancellationToken.None);
        try
        {
            Check(File.ReadAllBytes(installer.FullName).SequenceEqual(contents));
        }
        finally
        {
            installer.Delete();
            installer.Directory!.Delete();
        }

        corrupt = true;
        await ExpectRejectedDownload();
        unsafeRedirect = true;
        await ExpectRejectedDownload();
        Console.WriteLine("Update selection, download integrity and redirect validation passed.");

        async Task ExpectRejectedDownload()
        {
            try
            {
                await updates.DownloadAsync(update!, null, CancellationToken.None);
                throw new Exception("An invalid update was accepted.");
            }
            catch (InvalidDataException)
            {
                // Invalid content or an untrusted redirect must never reach the installer launcher.
            }
        }
    }

    private sealed class UpdateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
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

    private static void CheckAttachmentPreview(string directory)
    {
        Check(AttachmentPreview.Supports("PHOTO.JpG") && !AttachmentPreview.Supports("photo.jpg.exe"));
        var image = Path.Combine(directory, "fixture.png");
        using (var pixels = new SkiaSharp.SKBitmap(80, 40))
        {
            pixels.Erase(SkiaSharp.SKColors.Green);
            using var png = pixels.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(image, png.ToArray());
        }
        var preview = AttachmentPreview.Render(image, "image.png", 0);
        using var decoded = SkiaSharp.SKBitmap.Decode(preview.Png);
        Check(preview.Count == 1 && decoded.Width == 80 && decoded.GetPixel(2, 2) == SkiaSharp.SKColors.Green);
        var pdf = Path.Combine(directory, "pages.pdf");
        using (var document = SkiaSharp.SKDocument.CreatePdf(pdf))
        {
            foreach (var color in new[] { SkiaSharp.SKColors.Blue, SkiaSharp.SKColors.Red })
            {
                var canvas = document.BeginPage(200, 300);
                canvas.Clear(color);
                document.EndPage();
            }
            document.Close();
        }
        var second = AttachmentPreview.Render(pdf, "pages.PDF", 1);
        using var page = SkiaSharp.SKBitmap.Decode(second.Png);
        Check(second.Count == 2 && page.Height == 2400 && page.GetPixel(50, 50).Red > 240 && page.GetPixel(50, 50).Blue < 10);
        File.WriteAllText(image, "not an image");
        try
        {
            AttachmentPreview.Render(image, "image.png", 0);
            throw new Exception("Invalid image was accepted.");
        }
        catch (InvalidDataException) { }

        var textExtensions = new[] { ".txt", ".csv", ".json", ".xml", ".md", ".log", ".eml" };
        Check(textExtensions.All(extension =>
            AttachmentPreview.Supports("file" + extension) &&
            AttachmentPreview.SupportsText("FILE" + extension.ToUpperInvariant())));
        Check(!AttachmentPreview.Supports("page.html") && !AttachmentPreview.SupportsText("page.html"));
        var text = Path.Combine(directory, "preview.txt");
        File.WriteAllText(text, "Привет, <b>plain</b>", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var utf8 = AttachmentPreview.ReadText(text, "preview.txt");
        Check(!utf8.Truncated && utf8.Text == "Привет, <b>plain</b>");
        File.WriteAllBytes(text, [0x41, 0x20, 0xFF, 0x42]);
        Check(AttachmentPreview.ReadText(text, "preview.txt").Text == "A \u00FFB");
        File.WriteAllBytes(text, [0x41, 0x00, 0x0A, 0x42]);
        Check(AttachmentPreview.ReadText(text, "preview.txt").Text == "A\uFFFD\nB");
        File.WriteAllBytes(text, [0x61, 0x62, 0x63, 0xD0, 0x96, 0x64]);
        var limited = AttachmentPreview.ReadText(text, "preview.txt", maxBytes: 4);
        Check(limited.Truncated && limited.Text == "abc");
        var textMessage = Path.Combine(directory, "preview.eml");
        File.WriteAllText(textMessage, "Subject: <script>alert(1)</script>\r\n\r\nBody");
        Check(AttachmentPreview.ReadText(textMessage, "preview.eml").Text.Contains("<script>alert(1)</script>"));
        try
        {
            AttachmentPreview.Render(text, "preview.txt", 0);
            throw new Exception("Text file was rendered as an image.");
        }
        catch (NotSupportedException) { }
        Console.WriteLine("Image, multipage PDF and safe text attachment previews passed.");
    }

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
            IsRead = false, HasAttachments = true,
        };
        first.Id = await store.UpsertMessageAsync(first);
        var second = new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 502, Subject = "Other notice",
            ToAddresses = "carol@example.test", IsRead = true,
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
        }
        finally
        {
            await store.DeleteMessageAsync(first.Id);
            await store.DeleteMessageAsync(second.Id);
            await store.UpdateSearchIndexAsync();
        }

        Console.WriteLine("Search covers recipients, attachment names, HTML text and query operators.");
    }

    private static async Task CheckInstallerData(string operation, string directory)
    {
        Environment.SetEnvironmentVariable("MAILAPP_DATA_DIRECTORY", directory);
        var store = new SqliteMailStore();
        await store.InitializeAsync();
        if (operation == "seed")
        {
            var account = new MailAccount { Id = Guid.NewGuid(), EmailAddress = "upgrade@example.test" };
            await store.SaveAccountAsync(account);
            await store.SaveDraftAsync(new MailDraft(Guid.NewGuid(), account.Id, "recipient@example.test",
                "", "", "Upgrade draft", "Keep this draft after updating.", [], DateTimeOffset.UtcNow));
            AppSettings.Current.Language = "en";
            AppSettings.Current.Theme = "Dark";
            AppSettings.Save();
        }
        else
        {
            var account = (await store.GetAccountsAsync()).Single();
            var draft = (await store.GetDraftsAsync()).Single();
            Check(account.EmailAddress == "upgrade@example.test" && draft.AccountId == account.Id &&
                  draft.Subject == "Upgrade draft" && draft.Body == "Keep this draft after updating." &&
                  AppSettings.Current.Language == "en" && AppSettings.Current.Theme == "Dark");
        }
    }

    private static void CheckImages()
    {
        var body = new MessageBody { Html = """
            <style>.hero { background-image: url('https://example.test/hero.png'); }</style>
            <table background="https://example.test/table.png"><tr><td style="background: url(&quot;https://example.test/tile.jpg&quot;)">Text</td></tr></table>
            <img srcset="https://example.test/small.png 1x, https://example.test/large.png 2x">
            <picture><source srcset="https://example.test/logo.svg"><img src="https://example.test/fallback.png"></picture>
            <audio><source src="https://example.test/audio.png"></audio>
            <a href="https://example.test/link.png?a=1&amp;b=2" target="_self">Link</a>
            <a href="#details">Details</a>
            """ };
        var sources = new HashSet<Uri>();
        var blocked = MessageHtmlRenderer.Render(body, dark: false, remoteSources: sources);
        var names = sources.Select(source => source.Segments[^1]).ToHashSet();
        if (!names.SetEquals(new[] { "hero.png", "table.png", "tile.jpg", "small.png", "logo.svg", "fallback.png" }))
            throw new Exception($"Unexpected image sources: {string.Join(", ", names)}");
        Check(!blocked.Contains("data:image/"));
        var imageData = sources.ToDictionary(source => source,
            source => source.AbsolutePath.EndsWith(".svg") ? "data:image/svg+xml;base64,AAAA" : "data:image/png;base64,AAAA");
        var rendered = MessageHtmlRenderer.Render(body, dark: false, remoteImages: imageData);
        foreach (var source in sources)
            if (rendered.Contains(source.AbsoluteUri)) throw new Exception($"Image URL not replaced: {source}");
        Check(rendered.Contains("data:image/svg+xml;base64,AAAA"));
        Check(rendered.Contains("""<a href="https://example.test/link.png?a=1&amp;b=2" target="_blank">"""));
        Check(rendered.Contains("""<a href="#details">"""));
    }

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
        var compose = new ComposeViewModel(store, null!);
        const string quotedBody = "\n\n> Quoted message";
        compose.Load(account, "recipient@example.test", "Planning notes", quotedBody);
        const string formatting = "fixture-formatted-draft";
        compose.ReadRichText = () => formatting;
        compose.SaveDraftCommand.ExecuteAsync(null).GetAwaiter().GetResult();

        var draft = store.GetDraftsAsync().GetAwaiter().GetResult().Single();
        Check(draft.Subject == "Planning notes" && draft.Body == $"\n\n-- \n{account.Signature}{quotedBody}" &&
            draft.To == "recipient@example.test" && draft.RichText == formatting);
        compose.Load(account, "", "", "", draft: draft);
        Check(compose.Body == draft.Body && compose.DraftRichText == formatting);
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

    private static async Task CheckFolderManagementAsync(SqliteMailStore store)
    {
        var loc = LocalizationService.Instance;
        var foldersAccount = new MailAccount { Id = Guid.NewGuid(), EmailAddress = "folders@example.test" };
        await store.SaveAccountAsync(foldersAccount);
        try
        {
            var projects = new MailFolder
            {
                AccountId = foldersAccount.Id, FullName = "Projects", DisplayName = "Projects", Role = FolderRole.Other,
            };
            projects.Id = await store.SaveFolderAsync(projects);
            var trash = new MailFolder
            {
                AccountId = foldersAccount.Id, FullName = "Trash", DisplayName = "Trash", Role = FolderRole.Trash,
            };
            trash.Id = await store.SaveFolderAsync(trash);
            var junk = new MailFolder
            {
                AccountId = foldersAccount.Id, FullName = "Junk", DisplayName = "Junk", Role = FolderRole.Junk,
            };
            junk.Id = await store.SaveFolderAsync(junk);

            var projectUnread = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = projects.Id, Uid = 1, Subject = "Unread project",
            });
            var projectFlagged = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = projects.Id, Uid = 2, Subject = "Flagged project",
                IsRead = true, IsFlagged = true,
            });
            await store.SaveBodyAsync(new MessageBody { MessageId = projectUnread, Text = "Keep cached body" });
            var trashFirst = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = trash.Id, Uid = 1, Subject = "Trash one",
            });
            var trashSecond = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = trash.Id, Uid = 2, Subject = "Trash two",
            });
            await store.SaveBodyAsync(new MessageBody { MessageId = trashFirst, Text = "Deleted with trash" });
            await store.SaveBodyAsync(new MessageBody { MessageId = trashSecond, Text = "Deleted with trash too" });
            var junkMessage = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = junk.Id, Uid = 1, Subject = "Junk one",
            });
            await store.SaveBodyAsync(new MessageBody { MessageId = junkMessage, Text = "Deleted with junk" });
            await store.RefreshFolderCountsAsync(projects.Id);
            await store.RefreshFolderCountsAsync(trash.Id);
            await store.RefreshFolderCountsAsync(junk.Id);
            Check((await store.GetFolderAsync(projects.Id)) is { UnreadCount: 1, TotalCount: 2 });
            Check((await store.GetFolderAsync(trash.Id)) is { UnreadCount: 2, TotalCount: 2 });
            Check((await store.GetFolderAsync(junk.Id)) is { UnreadCount: 1, TotalCount: 1 });

            var folderService = new ImapMailService(store, new Credentials(), NullLogger<ImapMailService>.Instance);
            foreach (var (operation, forbiddenFolder) in new (Func<Task>, MailFolder)[]
                     {
                         (() => folderService.DeleteFolderAsync(foldersAccount, trash), trash),
                         (() => folderService.DeleteFolderAsync(
                             new MailAccount { Id = Guid.NewGuid() }, projects), projects),
                         (() => folderService.EmptyFolderAsync(foldersAccount, projects), projects),
                         (() => folderService.MarkFolderReadAsync(
                             new MailAccount { Id = Guid.NewGuid() }, projects), projects),
                     })
            {
                var rejected = false;
                try
                {
                    await operation();
                }
                catch (InvalidOperationException)
                {
                    rejected = true;
                }
                Check(rejected && forbiddenFolder.Id != 0);
            }

            var service = DispatchProxy.Create<IMailService, FolderProbe>();
            var probe = (FolderProbe)service;
            var confirmations = new List<(string Message, string Title)>();
            var confirmResult = false;
            using var vm = new MainViewModel(store, service, new Credentials(), null!, null!,
                NullLogger<MainViewModel>.Instance,
                confirm: (message, title) =>
                {
                    confirmations.Add((message, title));
                    return Task.FromResult(confirmResult);
                });
            var reload = typeof(MainViewModel).GetMethod("ReloadSidebarAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var load = typeof(MainViewModel).GetMethod("LoadMessagesAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            async Task SelectAsync(MailFolder folder)
            {
                await (Task)reload.Invoke(vm, new object?[] { false, folder.Id, null })!;
                await (Task)load.Invoke(vm, new object?[] { false, null })!;
            }

            await SelectAsync(projects);
            Check(vm.SelectedSidebarItem?.Folder?.Id == projects.Id);
            Check(vm.IsFolderSelected && !vm.IsSpecialFolderSelected && vm.EmptyFolderLabel.Length == 0);
            Check(vm.DeleteFolderCommand.CanExecute(null) && vm.MarkFolderReadCommand.CanExecute(null) &&
                !vm.EmptyFolderCommand.CanExecute(null));
            Check(vm.Messages.Count == 2 && vm.Messages.Any(row => row.IsUnread));

            vm.SelectedSidebarItem = SidebarItem.CreateFolder(foldersAccount, trash);
            Check(!vm.DeleteFolderCommand.CanExecute(null) && vm.EmptyFolderCommand.CanExecute(null) &&
                vm.MarkFolderReadCommand.CanExecute(null) && vm.IsSpecialFolderSelected &&
                vm.EmptyFolderLabel == loc["EmptyTrash"]);
            vm.SelectedSidebarItem = SidebarItem.CreateFolder(foldersAccount, junk);
            Check(vm.EmptyFolderLabel == loc["EmptyJunk"]);
            vm.SelectedSidebarItem = SidebarItem.CreateUnified(0);
            Check(!vm.DeleteFolderCommand.CanExecute(null) && !vm.MarkFolderReadCommand.CanExecute(null) &&
                !vm.EmptyFolderCommand.CanExecute(null) && !vm.IsFolderSelected && !vm.IsSpecialFolderSelected);
            vm.IsSyncing = true;
            Check(!vm.DeleteFolderCommand.CanExecute(null) && !vm.MarkFolderReadCommand.CanExecute(null) &&
                !vm.EmptyFolderCommand.CanExecute(null));
            vm.IsSyncing = false;

            await SelectAsync(projects);
            probe.ThrowOn = nameof(IMailService.MarkFolderReadAsync);
            await vm.MarkFolderReadCommand.ExecuteAsync(null);
            Check(vm.StatusText.StartsWith(loc["ErrorTitle"], StringComparison.Ordinal) &&
                (await store.GetFolderAsync(projects.Id)) is { UnreadCount: 1 } &&
                await store.GetMessageAsync(projectUnread) is { IsRead: false });
            probe.ThrowOn = null;
            await vm.MarkFolderReadCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.MarkFolderReadAsync) } markReadCall &&
                markReadCall.Folder.Id == projects.Id);
            Check((await store.GetFolderAsync(projects.Id)) is { UnreadCount: 0, TotalCount: 2 });
            Check(await store.GetMessageAsync(projectUnread) is { IsRead: true, IsFlagged: false });
            Check(await store.GetMessageAsync(projectFlagged) is { IsRead: true, IsFlagged: true });
            Check(await store.GetBodyAsync(projectUnread) is { Text: "Keep cached body" });
            Check(vm.Messages.Count == 2 && vm.Messages.All(row => !row.IsUnread));
            Check(vm.SidebarItems.Single(item => item.Folder?.Id == projects.Id).Unread == 0);
            Check(vm.StatusText == loc.Format("FolderMarkedRead", "Projects"));

            await SelectAsync(trash);
            confirmResult = false;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(confirmations.Last() == (loc["EmptyTrashConfirm"], loc["EmptyTrash"]) &&
                !probe.Calls.Any(call => call.Method == nameof(IMailService.EmptyFolderAsync)) &&
                await store.GetMessageAsync(trashFirst) is not null);
            confirmResult = true;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.EmptyFolderAsync) } trashCall &&
                trashCall.Folder.Id == trash.Id);
            Check(await store.GetMessageAsync(trashFirst) is null && await store.GetMessageAsync(trashSecond) is null);
            Check(await store.GetBodyAsync(trashFirst) is null && await store.GetBodyAsync(trashSecond) is null);
            Check((await store.GetFolderAsync(trash.Id)) is { UnreadCount: 0, TotalCount: 0 });
            Check(vm.Messages.Count == 0 && vm.StatusText == loc.Format("FolderEmptied", "Trash"));

            await SelectAsync(junk);
            confirmResult = false;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(confirmations.Last() == (loc["EmptyJunkConfirm"], loc["EmptyJunk"]));
            confirmResult = true;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.EmptyFolderAsync) } junkCall &&
                junkCall.Folder.Id == junk.Id &&
                await store.GetMessageAsync(junkMessage) is null &&
                (await store.GetFolderAsync(junk.Id)) is { UnreadCount: 0, TotalCount: 0 } &&
                vm.StatusText == loc.Format("FolderEmptied", "Junk"));

            await SelectAsync(projects);
            confirmResult = false;
            await vm.DeleteFolderCommand.ExecuteAsync(null);
            Check(confirmations.Last() == (loc.Format("DeleteFolderConfirm", "Projects"), loc["DeleteFolder"]) &&
                !probe.Calls.Any(call => call.Method == nameof(IMailService.DeleteFolderAsync)) &&
                await store.GetFolderAsync(projects.Id) is not null);
            probe.ThrowOn = nameof(IMailService.DeleteFolderAsync);
            confirmResult = true;
            await vm.DeleteFolderCommand.ExecuteAsync(null);
            Check(vm.StatusText.StartsWith(loc["ErrorTitle"], StringComparison.Ordinal) &&
                await store.GetFolderAsync(projects.Id) is not null);
            probe.ThrowOn = null;
            await vm.DeleteFolderCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.DeleteFolderAsync) } deleteCall &&
                deleteCall.Folder.Id == projects.Id);
            Check(await store.GetFolderAsync(projects.Id) is null &&
                await store.GetMessageAsync(projectUnread) is null &&
                await store.GetMessageAsync(projectFlagged) is null &&
                await store.GetAccountAsync(foldersAccount.Id) is not null);
            Check(vm.SelectedSidebarItem?.IsUnified == true && vm.IsFolderSelected == false);
            Check(vm.SidebarItems.All(item => item.Folder?.Id != projects.Id));
            Check(vm.StatusText == loc["FolderDeleted"]);
        }
        finally
        {
            await store.DeleteAccountAsync(foldersAccount.Id);
        }

        Console.WriteLine("Folder management deletes folders, marks folders read and empties Trash/Junk with confirmation.");
    }

    private static async Task CheckStartTls(SqliteMailStore store)
    {
        using var imap = new TcpListener(IPAddress.Loopback, 0);
        using var smtp = new TcpListener(IPAddress.Loopback, 0);
        imap.Start();
        smtp.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var imapCommands = new List<string>();
        var smtpCommands = new List<string>();
        var imapTask = PlainServer(imap, true, imapCommands, timeout.Token);
        var smtpTask = PlainServer(smtp, false, smtpCommands, timeout.Token);
        var service = new ImapMailService(store, new Credentials(), NullLogger<ImapMailService>.Instance);
        var result = await service.TestAccountAsync(new MailAccount {
            UserName = "test", ImapHost = "127.0.0.1", SmtpHost = "127.0.0.1",
            ImapPort = ((IPEndPoint)imap.LocalEndpoint).Port, SmtpPort = ((IPEndPoint)smtp.LocalEndpoint).Port,
            ImapUseSsl = false, SmtpUseSsl = false,
        }, "fixture", timeout.Token);
        await Task.WhenAll(imapTask, smtpTask);
        Check(imapCommands.Concat(smtpCommands).All(command =>
            !command.Contains("AUTH ", StringComparison.OrdinalIgnoreCase) &&
            !command.Contains("AUTHENTICATE ", StringComparison.OrdinalIgnoreCase) &&
            !command.Contains("LOGIN ", StringComparison.OrdinalIgnoreCase)));
        Check(result.Error is not null && result.Error.Contains("IMAP") && result.Error.Contains("SMTP"));
        Console.WriteLine("IMAP and SMTP refused authentication when STARTTLS was unavailable.");
    }

    private static async Task PlainServer(TcpListener listener, bool imap, List<string> commands, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        await using var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync(imap ? "* OK [CAPABILITY IMAP4rev1 AUTH=PLAIN] Fixture" : "220 fixture ESMTP");
        while (await reader.ReadLineAsync(token) is { } line)
        {
            commands.Add(line);
            if (imap && line.EndsWith(" CAPABILITY", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("* CAPABILITY IMAP4rev1 AUTH=PLAIN");
                await writer.WriteLineAsync(line.Split(' ')[0] + " OK CAPABILITY");
            }
            else if (!imap && line.StartsWith("EHLO ", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("250-fixture");
                await writer.WriteLineAsync("250 AUTH PLAIN");
            }
            else
            {
                break;
            }
        }
    }

    private static async Task CheckImapConversationBackfillAsync(SqliteMailStore store, MailAccount account)
    {
        const string references = "References: <root@example.test>\r\nIn-Reply-To: <parent@example.test>\r\n\r\n";
        var folder = new MailFolder { AccountId = account.Id, FullName = "INBOX", Role = FolderRole.Inbox };
        folder.Id = await store.SaveFolderAsync(folder);
        await store.PrepareFolderSyncAsync(folder.Id, 123, reset: false);
        folder = (await store.GetFolderAsync(folder.Id))!;
        var original = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 1, MessageId = "reply@example.test",
            Subject = "Cached subject", Preview = "Cached preview",
        };
        original.Id = await store.UpsertMessageAsync(original);
        await store.SaveBodyAsync(new MessageBody { MessageId = original.Id, Text = "Cached body" });

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var client = new MailKit.Net.Imap.ImapClient();
        var fetches = new List<string>();
        var searchesByPass = new List<int>();
        var server = ServeAsync();
        try
        {
            await client.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
                MailKit.Security.SecureSocketOptions.None, timeout.Token);
            var service = new ImapMailService(store, new Credentials(), NullLogger<ImapMailService>.Instance);
            var sync = typeof(ImapMailService).GetMethod("SyncFolderCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (var run = 0; run < 6; run++)
            {
                if (run == 2)
                    await store.UpdateFolderSyncStateAsync(folder.Id, 123, 2, 0,
                        DateTimeOffset.UtcNow.AddMinutes(-31), fullSync: true, serverMessageCount: 1);
                var unread = await (Task<int>)sync.Invoke(service, [account, folder, client.Inbox, null, timeout.Token, run == 3, false, run == 5])!;
                Check(unread == 0);
                if (run == 3)
                {
                    Check(await store.GetMessageAsync(original.Id) is
                        { IsRead: true, Subject: "Cached subject", Preview: "Cached preview", ThreadReferences: "root@example.test\nparent@example.test" });
                    Check((await store.GetBodyAsync(original.Id))?.Text == "Cached body");
                }
                else if (run == 4)
                {
                    Check(await store.GetMessageAsync(original.Id) is null);
                    // Restore the cache row to verify the IDLE-triggered path with no count change.
                    await store.UpsertMessageAsync(original);
                }
            }
            await client.DisconnectAsync(true, timeout.Token);
            await server;
        }
        finally
        {
            await timeout.CancelAsync();
            try
            {
                await server;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // The client may have failed before logging out.
            }
        }

        Check(searchesByPass.SequenceEqual([1, 0, 1, 1, 1, 1]));
        Check(fetches.Count == 3 && fetches[0].Contains("HEADER.FIELDS (", StringComparison.Ordinal) &&
            fetches[0].Contains("REFERENCES", StringComparison.OrdinalIgnoreCase) &&
            fetches[0].Contains("IN-REPLY-TO", StringComparison.OrdinalIgnoreCase));
        Check(fetches.Skip(1).All(command => command == "UID FETCH 1 FLAGS"));
        Check(fetches.All(command => !command.Contains("BODYSTRUCTURE", StringComparison.Ordinal) &&
            !command.Contains("PREVIEW", StringComparison.Ordinal) &&
            !command.Contains("BODY.PEEK[TEXT", StringComparison.Ordinal)));
        Check((await store.GetMessagesAsync(folder.Id, null)).Count == 0);
        Console.WriteLine("IMAP backfill preserves cached content and detects external deletions without rechecking all flags.");

        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = peer.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("* PREAUTH [CAPABILITY IMAP4rev1 UNSELECT] Fixture session");
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                var separator = line.IndexOf(' ');
                var tag = line[..separator];
                var command = line[(separator + 1)..];
                if (command.StartsWith("LIST ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");
                }
                else if (command.StartsWith("EXAMINE ", StringComparison.Ordinal))
                {
                    searchesByPass.Add(0);
                    await writer.WriteLineAsync(searchesByPass.Count >= 5 ? "* 0 EXISTS" : "* 1 EXISTS");
                    await writer.WriteLineAsync("* 0 RECENT");
                    await writer.WriteLineAsync("* OK [UIDVALIDITY 123] Current generation");
                    await writer.WriteLineAsync("* OK [UIDNEXT 2] Next UID");
                }
                else if (command.StartsWith("UID SEARCH ", StringComparison.Ordinal))
                {
                    searchesByPass[^1]++;
                    await writer.WriteLineAsync(searchesByPass.Count >= 5 ? "* SEARCH" : "* SEARCH 1");
                }
                else if (command.StartsWith("UID FETCH ", StringComparison.Ordinal))
                {
                    fetches.Add(command);
                    if (command.Contains("HEADER.FIELDS", StringComparison.Ordinal))
                    {
                        await writer.WriteLineAsync(
                            $"* 1 FETCH (UID 1 FLAGS (\\Seen) BODY[HEADER.FIELDS (IN-REPLY-TO REFERENCES)] {{{references.Length}}}");
                        await writer.WriteAsync(references);
                        await writer.WriteLineAsync(")");
                    }
                    else
                    {
                        await writer.WriteLineAsync("* 1 FETCH (UID 1 FLAGS (\\Seen))");
                    }
                }
                else if (command == "LOGOUT")
                {
                    await writer.WriteLineAsync("* BYE Fixture finished");
                }
                else if (command == "CAPABILITY")
                {
                    await writer.WriteLineAsync("* CAPABILITY IMAP4rev1 UNSELECT");
                }
                else if (command != "UNSELECT")
                {
                    throw new InvalidOperationException($"Unexpected IMAP fixture command: {command}");
                }

                var response = command.StartsWith("EXAMINE ", StringComparison.Ordinal) ? " [READ-ONLY]" : "";
                await writer.WriteLineAsync($"{tag} OK{response} Fixture command complete");
                if (command == "LOGOUT")
                    return;
            }
        }
    }

    private static async Task CheckImapIncrementalSyncAsync(SqliteMailStore store, MailAccount account)
    {
        var folder = new MailFolder { AccountId = account.Id, FullName = "INBOX", Role = FolderRole.Inbox };
        folder.Id = await store.SaveFolderAsync(folder);
        await store.PrepareFolderSyncAsync(folder.Id, 123, reset: false);
        var fullAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await store.UpdateFolderSyncStateAsync(folder.Id, 123, 5, 100, fullAt, fullSync: true, serverMessageCount: 3);
        await store.UpsertMessagesAsync(Enumerable.Range(1, 4).Select(uid => new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = (uint)uid, Subject = $"Cached {uid}",
            ThreadReferences = "",
        }).ToArray());

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new MailKit.Net.Imap.ImapClient();
        var commandsByPass = new List<List<string>>();
        var server = ServeAsync();
        try
        {
            await client.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
                MailKit.Security.SecureSocketOptions.None, timeout.Token);
            await client.EnableQuickResyncAsync(timeout.Token);
            var service = new ImapMailService(store, new Credentials(), NullLogger<ImapMailService>.Instance);
            var sync = typeof(ImapMailService).GetMethod("SyncFolderCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (var pass = 0; pass < 4; pass++)
            {
                try
                {
                    var unread = await (Task<int>)sync.Invoke(service, [account, folder, client.Inbox, null, timeout.Token, false, true, false])!;
                    Check(pass != 2 && unread == (pass == 3 ? 1 : 0));
                }
                catch (InvalidOperationException ex) when (pass == 2 &&
                    ex.Message.Contains("incomplete mail summaries", StringComparison.Ordinal))
                {
                    Check(await store.GetFolderAsync(folder.Id) is { UidNext: 5, HighestModSeq: 103 });
                }
            }

            await client.DisconnectAsync(true, timeout.Token);
            await server;
        }
        finally
        {
            await timeout.CancelAsync();
            try
            {
                await server;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // A failed assertion may interrupt the fixture connection before logout.
            }
        }

        Check(commandsByPass[0].Count == 1 && commandsByPass[0][0].Contains("CHANGEDSINCE 100 VANISHED", StringComparison.Ordinal));
        Check(commandsByPass[1].Count == 0);
        Check(commandsByPass[2].Count == 4 && commandsByPass[2][3].StartsWith("UID SEARCH ", StringComparison.Ordinal));
        Check(commandsByPass[3].Count == 3 && commandsByPass[3][0].Contains("CHANGEDSINCE 103 VANISHED", StringComparison.Ordinal));
        Check(commandsByPass[3][1].StartsWith("UID SEARCH ", StringComparison.Ordinal) &&
            (commandsByPass[3][1].Contains("UID 5", StringComparison.Ordinal) || commandsByPass[3][1].Contains("5:5", StringComparison.Ordinal)));
        Check(commandsByPass[3][2].StartsWith("UID FETCH 5 ", StringComparison.Ordinal));

        var rows = await store.GetMessagesAsync(folder.Id, null);
        Check(rows.Select(message => message.Uid).ToHashSet().SetEquals([1u, 4u, 5u]));
        Check(rows.Single(message => message.Uid == 1) is { IsRead: true, IsFlagged: true });
        Check(rows.Single(message => message.Uid == 5) is { Subject: "New message", IsRead: false });
        Check(await store.GetFolderAsync(folder.Id) is { UidNext: 6, HighestModSeq: 104, TotalCount: 3 } saved &&
            saved.LastFullSyncAt == fullAt);
        Console.WriteLine("Incremental IMAP sync reads changed flags, expunges and new UIDs without scanning the full folder.");

        async Task ServeAsync()
        {
            const string capabilities = "IMAP4rev1 ENABLE CONDSTORE QRESYNC UNSELECT";
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = peer.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync($"* PREAUTH [CAPABILITY {capabilities}] Fixture session");
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                var separator = line.IndexOf(' ');
                var tag = line[..separator];
                var command = line[(separator + 1)..];
                var status = "OK";
                if (command.StartsWith("LIST ", StringComparison.Ordinal))
                    await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");
                else if (command == "CAPABILITY")
                    await writer.WriteLineAsync($"* CAPABILITY {capabilities}");
                else if (command == "ENABLE QRESYNC CONDSTORE")
                    await writer.WriteLineAsync("* ENABLED QRESYNC CONDSTORE");
                else if (command.StartsWith("EXAMINE ", StringComparison.Ordinal))
                {
                    commandsByPass.Add([]);
                    var arrivals = commandsByPass.Count >= 3;
                    await writer.WriteLineAsync(arrivals ? "* 4 EXISTS" : "* 3 EXISTS");
                    await writer.WriteLineAsync("* OK [UIDVALIDITY 123] Current generation");
                    await writer.WriteLineAsync(arrivals ? "* OK [UIDNEXT 6] Next UID" : "* OK [UIDNEXT 5] Next UID");
                    await writer.WriteLineAsync(arrivals ? "* OK [HIGHESTMODSEQ 104] Changes" : "* OK [HIGHESTMODSEQ 103] Changes");
                    status = "OK [READ-ONLY]";
                }
                else if (command.StartsWith("UID FETCH ", StringComparison.Ordinal))
                {
                    commandsByPass[^1].Add(command);
                    if (command.Contains("CHANGEDSINCE 100 VANISHED", StringComparison.Ordinal))
                    {
                        await writer.WriteLineAsync("* VANISHED (EARLIER) 2");
                        await writer.WriteLineAsync("* 1 FETCH (UID 1 FLAGS (\\Seen \\Flagged) MODSEQ (101))");
                        await writer.WriteLineAsync("* 2 FETCH (UID 3 FLAGS (\\Deleted) MODSEQ (103))");
                    }
                    else if (commandsByPass.Count == 4 && command.StartsWith("UID FETCH 5 ", StringComparison.Ordinal))
                    {
                        await writer.WriteLineAsync("* 4 FETCH (UID 5 FLAGS () ENVELOPE (NIL \"New message\" NIL NIL NIL NIL NIL NIL NIL \"<new@example.test>\") BODY[HEADER.FIELDS (REFERENCES)] {2}");
                        await writer.WriteAsync("\r\n");
                        await writer.WriteLineAsync(")");
                    }
                }
                else if (command.StartsWith("UID SEARCH ", StringComparison.Ordinal))
                {
                    commandsByPass[^1].Add(command);
                    await writer.WriteLineAsync("* SEARCH 5");
                }
                else if (command == "LOGOUT")
                    await writer.WriteLineAsync("* BYE Fixture finished");
                else if (command != "UNSELECT")
                    throw new InvalidOperationException($"Unexpected IMAP fixture command: {command}");

                await writer.WriteLineAsync($"{tag} {status} Fixture command complete");
                if (command == "LOGOUT")
                    return;
            }
        }
    }

    private static async Task CheckImapIdleAsync(string unsolicitedResponse, bool requiresReconciliation)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var client = new MailKit.Net.Imap.ImapClient();
        var wakeups = 0;
        var sawDone = false;
        var server = ServeAsync();
        try
        {
            await client.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
                MailKit.Security.SecureSocketOptions.None, timeout.Token);
            var watch = typeof(ImapMailService).GetMethod("WatchInboxCoreAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            await (Task)watch.Invoke(null, [client, null, (Action<bool>)(reconcile =>
            {
                Check(reconcile == requiresReconciliation);
                wakeups++;
                stop.Cancel();
            }), stop.Token])!;
            await client.DisconnectAsync(true, timeout.Token);
            await server;
        }
        finally
        {
            await timeout.CancelAsync();
            try
            {
                await server;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // A failed assertion may interrupt the fixture connection before logout.
            }
        }

        Check(wakeups == 1 && sawDone);
        Console.WriteLine(requiresReconciliation
            ? "IMAP IDLE requests reconciliation when a message is removed."
            : "IMAP IDLE wakes on new Inbox mail and exits via DONE without polling.");

        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = peer.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("* PREAUTH [CAPABILITY IMAP4rev1 IDLE] Fixture session");
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                var separator = line.IndexOf(' ');
                var tag = line[..separator];
                var command = line[(separator + 1)..];
                var status = "OK";
                if (command.StartsWith("LIST ", StringComparison.Ordinal))
                    await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");
                else if (command == "CAPABILITY")
                    await writer.WriteLineAsync("* CAPABILITY IMAP4rev1 IDLE");
                else if (command.StartsWith("EXAMINE ", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("* 1 EXISTS");
                    await writer.WriteLineAsync("* OK [UIDVALIDITY 123] Current generation");
                    await writer.WriteLineAsync("* OK [UIDNEXT 2] Next UID");
                    status = "OK [READ-ONLY]";
                }
                else if (command == "IDLE")
                {
                    await writer.WriteLineAsync("+ idling");
                    await writer.WriteLineAsync(unsolicitedResponse);
                    sawDone = await reader.ReadLineAsync(timeout.Token) == "DONE";
                    Check(sawDone);
                }
                else if (command == "LOGOUT")
                    await writer.WriteLineAsync("* BYE Fixture finished");
                else
                    throw new InvalidOperationException($"Unexpected IMAP IDLE fixture command: {command}");

                await writer.WriteLineAsync($"{tag} {status} Fixture command complete");
                if (command == "LOGOUT")
                    return;
            }
        }
    }

    private static async Task CheckMailScheduleAsync()
    {
        var store = new SqliteMailStore(Path.Combine(AppPaths.DataDirectory, "schedule.db"));
        await store.InitializeAsync();
        var automatic = new MailAccount { EmailAddress = "automatic@example.test", UseImapIdle = false };
        var scheduledOnly = new MailAccount
        {
            EmailAddress = "scheduled@example.test", CheckMailOnStartup = false, CheckMailIntervalMinutes = 23, UseImapIdle = false,
        };
        var manualOnly = new MailAccount
        {
            EmailAddress = "manual@example.test", CheckMailOnStartup = false, CheckMailPeriodically = false, UseImapIdle = false,
        };
        foreach (var account in new[] { automatic, scheduledOnly, manualOnly })
            await store.SaveAccountAsync(account);
        Check(await store.GetAccountAsync(automatic.Id) is { CheckMailOnStartup: true, CheckMailPeriodically: true, CheckMailIntervalMinutes: 10 });
        Check(await store.GetAccountAsync(scheduledOnly.Id) is { CheckMailOnStartup: false, CheckMailIntervalMinutes: 23, UseImapIdle: false });
        Check(await store.GetAccountAsync(manualOnly.Id) is { CheckMailPeriodically: false });

        var sync = DispatchProxy.Create<IMailService, ScheduleProbe>();
        var recorder = (ScheduleProbe)sync;
        using var vm = new MainViewModel(store, sync, new Credentials(), null!, null!, NullLogger<MainViewModel>.Instance);
        await vm.InitializeAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.IsSyncing)
            await Task.Delay(20, timeout.Token);
        Check(recorder.Checks.SequenceEqual([(automatic.Id, false)]));

        var timerEntries = (Dictionary<Guid, DateTimeOffset>)typeof(MainViewModel)
            .GetField("_nextMailChecks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        Check(timerEntries.Keys.ToHashSet().SetEquals([automatic.Id, scheduledOnly.Id]));
        timerEntries[scheduledOnly.Id] = DateTimeOffset.UtcNow.AddSeconds(-1);
        var due = typeof(MainViewModel).GetMethod("SyncDueAccountsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)due.Invoke(vm, null)!;
        Check(recorder.Checks.SequenceEqual([(automatic.Id, false), (scheduledOnly.Id, false)]));

        await vm.RefreshCommand.ExecuteAsync(null);
        Check(recorder.Checks.Skip(2).ToHashSet().SetEquals([(automatic.Id, true), (scheduledOnly.Id, true), (manualOnly.Id, true)]));
        Console.WriteLine("Mail schedules startup, periodic and manual checks independently per account.");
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

        foreach (var id in new[] { sentOnly, unrelated, other })
            await store.DeleteMessageAsync(id);
        await store.DeleteAccountAsync(otherAccount.Id);
        await store.DeleteCachedFoldersAsync(account.Id, [archive.Id]);
        Console.WriteLine("Conversations support search, navigation, deletion, archiving, and configurable grouping.");

        async Task<long> AddMessage(MailFolder folder, uint uid, string id, string? references, DateTimeOffset sentAt,
            string preview = "", string subject = "Conversation fixture") => await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = folder.AccountId, FolderId = folder.Id, Uid = uid, MessageId = id, ThreadReferences = references, FromAddress = id,
            Date = sentAt, Subject = subject, Preview = preview, IsRead = true,
        });
    }

    private static async Task CheckMicrosoftOAuthAsync(SqliteMailStore store, MailAccount legacy)
    {
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.DatabasePath,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE Accounts DROP COLUMN MicrosoftClientId;";
            await command.ExecuteNonQueryAsync();
        }
        await store.InitializeAsync();
        Check(await store.GetAccountAsync(legacy.Id) is { MicrosoftClientId: null } preserved &&
            preserved.EmailAddress == legacy.EmailAddress);
        var account = new MailAccount
        {
            MicrosoftClientId = Guid.NewGuid(), EmailAddress = "fixture@outlook.com", UserName = "fixture@outlook.com",
            ImapHost = "outlook.office365.com", SmtpHost = "smtp-mail.outlook.com", SmtpPort = 587, SmtpUseSsl = false,
        };
        await store.SaveAccountAsync(account);
        var roundTrip = (await store.GetAccountAsync(account.Id))!;
        Check(roundTrip.MicrosoftClientId == account.MicrosoftClientId && MicrosoftMailOAuth.SupportsServers(roundTrip));

        var folder = new MailFolder { AccountId = account.Id, FullName = "INBOX", Role = FolderRole.Inbox };
        folder.Id = await store.SaveFolderAsync(folder);
        var messageId = await store.UpsertMessageAsync(new MessageSummary { AccountId = account.Id, FolderId = folder.Id, Uid = 1 });
        var joined = (await store.GetUnifiedInboxAsync(null)).Single(message => message.Message.Id == messageId);
        Check(joined.Account.MicrosoftClientId == account.MicrosoftClientId && joined.Folder.FullName == "INBOX");

        var mailKit = DispatchProxy.Create<MailKit.IMailService, AuthenticationProbe>();
        var recorder = (AuthenticationProbe)mailKit;
        await MicrosoftMailOAuth.AuthenticateAsync(mailKit, roundTrip, "fixture-token", CancellationToken.None);
        Check(recorder.Method == "XOAUTH2");
        await MicrosoftMailOAuth.AuthenticateAsync(mailKit, legacy, "fixture-password", CancellationToken.None);
        Check(recorder.Method == "password");

        var credentials = new Credentials();
        var editor = new AccountEditorViewModel(store, credentials, DispatchProxy.Create<IMailService, PartialSync>(),
            new MicrosoftMailOAuth(credentials));
        editor.Load(null);
        editor.EmailAddress = "fixture@outlook.com";
        Check(editor.UseMicrosoftOAuth && editor.SmtpHost == "smtp-mail.outlook.com");
        await editor.SaveCommand.ExecuteAsync(null);
        Check(editor.SavedAccount is null && editor.StatusMessage.Contains("application (client) ID", StringComparison.Ordinal));

        roundTrip.SmtpHost = "unrelated.example.test";
        try
        {
            await MicrosoftMailOAuth.AuthenticateAsync(mailKit, roundTrip, "fixture-token", CancellationToken.None);
            Check(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("requires the Outlook", StringComparison.Ordinal))
        {
            Check(recorder.Method == "password");
        }

        await store.DeleteAccountAsync(account.Id);
        Console.WriteLine("Microsoft OAuth account settings round-trip and XOAUTH2 is restricted to Microsoft mail servers.");
    }

    private static async Task CheckMimeAttachmentsAsync(SqliteMailStore store, MailAccount account)
    {
        var folder = new MailFolder { AccountId = account.Id, FullName = "MIME fixture", Role = FolderRole.Other };
        folder.Id = await store.SaveFolderAsync(folder);
        var pdfBytes = "%PDF-1.4 fixture"u8.ToArray();
        var message = new MimeMessage
        {
            Body = new Multipart("mixed")
            {
                new TextPart("plain") { Text = "\r\n\r\n" },
                new MimePart("application", "pdf")
                {
                    Content = new MimeContent(new MemoryStream(pdfBytes)),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "scan.pdf" },
                    ContentTransferEncoding = ContentEncoding.Base64,
                },
                new TextPart("plain") { Text = "\r\nОтправлено с iPhone" },
            },
        };

        var getTextBody = typeof(ImapMailService).GetMethod("GetTextBody",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var text = (string?)getTextBody.Invoke(null, [message]);
        Check(text is not null && text.Contains("Отправлено с iPhone"));

        var hasAttachmentPart = typeof(ImapMailService).GetMethod("HasAttachmentPart",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var inlinePdf = new MailKit.BodyPartBasic(new ContentType("application", "pdf"), "2")
        {
            ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "scan.pdf" },
        };
        Check((bool)hasAttachmentPart.Invoke(null, [inlinePdf])!);
        var inlineImage = new MailKit.BodyPartBasic(new ContentType("image", "png"), "2")
        {
            ContentId = "image-1",
            ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "image001.png" },
        };
        Check(!(bool)hasAttachmentPart.Invoke(null, [inlineImage])!);

        var service = new ImapMailService(store, new Credentials(), NullLogger<ImapMailService>.Instance);
        var saveAttachments = typeof(ImapMailService).GetMethod("SaveAttachmentsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var attachments = await (Task<List<MailAttachment>>)saveAttachments.Invoke(
            service, [99001L, message, CancellationToken.None])!;
        Check(attachments.Count == 1 && attachments[0] is
            { FileName: "scan.pdf", ContentType: "application/pdf", IsInline: false, PartSpecifier: "2" });
        Check(attachments[0].Size == pdfBytes.Length);
        Check(attachments[0].LocalPath is { } path && File.ReadAllBytes(path).SequenceEqual(pdfBytes));

        var largeBytes = new byte[26 * 1024 * 1024];
        var largeMessage = new MimeMessage
        {
            Body = new Multipart("mixed")
            {
                new TextPart("plain") { Text = "Large attachment" },
                new MimePart("application", "octet-stream")
                {
                    Content = new MimeContent(new MemoryStream(largeBytes)),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = "huge.bin" },
                    ContentTransferEncoding = ContentEncoding.Base64,
                },
            },
        };
        var largeAttachments = await (Task<List<MailAttachment>>)saveAttachments.Invoke(
            service, [99002L, largeMessage, CancellationToken.None])!;
        Check(largeAttachments.Count == 1 && largeAttachments[0] is
            { FileName: "huge.bin", Size: 26 * 1024 * 1024, LocalPath: null });

        Check((bool)hasAttachmentPart.Invoke(null,
            [new MailKit.BodyPartMessage(new ContentType("message", "rfc822"), "2")])!);
        Check((bool)hasAttachmentPart.Invoke(null,
            [new MailKit.BodyPartBasic(new ContentType("text", "calendar"), "2")
            {
                ContentDisposition = new ContentDisposition(ContentDisposition.Inline),
            }])!);
        Check(!(bool)hasAttachmentPart.Invoke(null,
            [new MailKit.BodyPartBasic(new ContentType("application", "pkcs7-signature"), "2")
            {
                ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "smime.p7s" },
            }])!);

        const string icsText = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nEND:VCALENDAR\r\n";
        var calendarMessage = new MimeMessage
        {
            Body = new Multipart("mixed")
            {
                new TextPart("plain") { Text = "Invitation" },
                new TextPart("calendar")
                {
                    Text = icsText,
                    ContentDisposition = new ContentDisposition(ContentDisposition.Inline),
                },
            },
        };
        var calendarAttachments = await (Task<List<MailAttachment>>)saveAttachments.Invoke(
            service, [99003L, calendarMessage, CancellationToken.None])!;
        Check(calendarAttachments.Count == 1 && calendarAttachments[0] is
            { FileName: "attachment-1.ics", ContentType: "text/calendar", IsInline: false, LocalPath: not null });
        Check(File.ReadAllText(calendarAttachments[0].LocalPath!).Contains("BEGIN:VCALENDAR"));

        var forwardedMessage = new MimeMessage
        {
            Body = new Multipart("mixed")
            {
                new TextPart("plain") { Text = "See attached message" },
                new MessagePart
                {
                    Message = new MimeMessage
                    {
                        Subject = "Nested message",
                        Body = new TextPart("plain") { Text = "Nested body" },
                    },
                },
            },
        };
        var messageAttachments = await (Task<List<MailAttachment>>)saveAttachments.Invoke(
            service, [99004L, forwardedMessage, CancellationToken.None])!;
        Check(messageAttachments.Count == 1 && messageAttachments[0] is
            { FileName: "attachment-1.eml", ContentType: "message/rfc822", IsInline: false, LocalPath: not null });
        var attachedEml = File.ReadAllText(messageAttachments[0].LocalPath!);
        Check(attachedEml.Contains("Subject: Nested message") && attachedEml.Contains("Nested body"));

        var tnefBytes = "TNEF fixture"u8.ToArray();
        var tnefMessage = new MimeMessage
        {
            Body = new Multipart("mixed")
            {
                new TextPart("plain") { Text = "Outlook message" },
                new MimePart("application", "ms-tnef")
                {
                    Content = new MimeContent(new MemoryStream(tnefBytes)),
                    ContentTransferEncoding = ContentEncoding.Base64,
                },
            },
        };
        var tnefAttachments = await (Task<List<MailAttachment>>)saveAttachments.Invoke(
            service, [99005L, tnefMessage, CancellationToken.None])!;
        Check(tnefAttachments.Count == 1 && tnefAttachments[0] is
            { FileName: "winmail.dat", ContentType: "application/ms-tnef", IsInline: false, LocalPath: not null });
        Check(File.ReadAllBytes(tnefAttachments[0].LocalPath!).SequenceEqual(tnefBytes));

        var signedMessage = new MimeMessage
        {
            Body = new Multipart("signed")
            {
                new TextPart("plain") { Text = "Signed body" },
                new MimePart("application", "pkcs7-signature")
                {
                    Content = new MimeContent(new MemoryStream("signature"u8.ToArray())),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "smime.p7s" },
                    ContentTransferEncoding = ContentEncoding.Base64,
                },
            },
        };
        var signedText = (string?)getTextBody.Invoke(null, [signedMessage]);
        Check(signedText == "Signed body");
        var signedAttachments = await (Task<List<MailAttachment>>)saveAttachments.Invoke(
            service, [99006L, signedMessage, CancellationToken.None])!;
        Check(signedAttachments.Count == 0);

        var encryptedBytes = "encrypted payload"u8.ToArray();
        var encryptedMessage = new MimeMessage
        {
            Body = new MimePart("application", "pkcs7-mime")
            {
                Content = new MimeContent(new MemoryStream(encryptedBytes)),
                ContentDisposition = new ContentDisposition(ContentDisposition.Inline),
                ContentTransferEncoding = ContentEncoding.Base64,
            },
        };
        Check(getTextBody.Invoke(null, [encryptedMessage]) is null);
        var encryptedAttachments = await (Task<List<MailAttachment>>)saveAttachments.Invoke(
            service, [99007L, encryptedMessage, CancellationToken.None])!;
        Check(encryptedAttachments.Count == 1 && encryptedAttachments[0] is
            { FileName: "smime.p7m", ContentType: "application/pkcs7-mime", IsInline: false, LocalPath: not null });
        Check(File.ReadAllBytes(encryptedAttachments[0].LocalPath!).SequenceEqual(encryptedBytes));

        var summary = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 9001,
            Subject = "Inline PDF fixture", IsRead = true, HasAttachments = false,
        };
        summary.Id = await store.UpsertMessageAsync(summary);
        await store.SaveBodyAsync(new MessageBody
        {
            MessageId = summary.Id,
            Text = text,
            Attachments = attachments,
            AttachmentsLoaded = true,
            InlineImagesLoaded = true,
        });
        Check((await store.GetMessageAsync(summary.Id))?.HasAttachments == true);
        await store.DeleteCachedFoldersAsync(account.Id, [folder.Id]);
        Console.WriteLine("Inline MIME attachments, actual sizes, size limits, Apple Mail text parts and MIME edge cases are preserved.");
    }

    private static async Task CheckBodyContentRefreshAsync(SqliteMailStore store, MailAccount account)
    {
        var folder = new MailFolder { AccountId = account.Id, FullName = "Body refresh fixture", Role = FolderRole.Other };
        folder.Id = await store.SaveFolderAsync(folder);
        var summary = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 9201, Subject = "Empty body fixture", IsRead = true,
        };
        summary.Id = await store.UpsertMessageAsync(summary);
        await store.SaveBodyAsync(new MessageBody { MessageId = summary.Id, AttachmentsLoaded = true });
        Check((await store.GetBodyAsync(summary.Id)) is { ContentVersion: MessageBody.CurrentContentVersion });

        var sync = DispatchProxy.Create<IMailService, BodyProbe>();
        var probe = (BodyProbe)(object)sync;
        using var vm = new MainViewModel(store, sync, new Credentials(), null!, null!, NullLogger<MainViewModel>.Instance);
        var getBody = typeof(MainViewModel).GetMethod("GetMessageBodyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var item = new MessageListItem(summary, account, folder, false);
        var cached = await (Task<MessageBody>)getBody.Invoke(vm, [item])!;
        Check(probe.FetchCount == 0 && cached.MessageId == summary.Id && cached.ContentVersion == MessageBody.CurrentContentVersion);

        await using (var connection = new SqliteConnection($"Data Source={AppPaths.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var legacy = connection.CreateCommand();
            legacy.CommandText = "UPDATE Bodies SET ContentVersion = 0 WHERE MessageId = $id;";
            legacy.Parameters.AddWithValue("$id", summary.Id);
            await legacy.ExecuteNonQueryAsync();
        }

        var refreshed = await (Task<MessageBody>)getBody.Invoke(vm, [item])!;
        Check(probe.FetchCount == 1 && refreshed.Text == "Refreshed body" &&
              (await store.GetBodyAsync(summary.Id)) is
              { Text: "Refreshed body", ContentVersion: MessageBody.CurrentContentVersion });
        await store.DeleteCachedFoldersAsync(account.Id, [folder.Id]);
        Console.WriteLine("Legacy cached bodies refresh once while legitimately empty bodies stay cached.");
    }

    private static async Task CheckAttachmentCachePersistAsync(SqliteMailStore store, MailAccount account)
    {
        var folder = new MailFolder { AccountId = account.Id, FullName = "Attachment cache fixture", Role = FolderRole.Other };
        folder.Id = await store.SaveFolderAsync(folder);
        var summary = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 9301,
            Subject = "Lazy attachment fixture", IsRead = true, HasAttachments = true,
        };
        summary.Id = await store.UpsertMessageAsync(summary);
        var attachment = new MailAttachment
        {
            FileName = "lazy.txt", ContentType = "text/plain", Size = 0, PartSpecifier = "2",
        };
        await store.SaveBodyAsync(new MessageBody
        {
            MessageId = summary.Id, Text = "Body", Attachments = [attachment], AttachmentsLoaded = true,
            InlineImagesLoaded = true,
        });

        var sync = DispatchProxy.Create<IMailService, BodyProbe>();
        var probe = (BodyProbe)(object)sync;
        using var vm = new MainViewModel(store, sync, new Credentials(), null!, null!, NullLogger<MainViewModel>.Instance);
        var loc = LocalizationService.Instance;
        var display = new AttachmentItem(attachment);
        var changes = new List<string?>();
        display.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        vm.Attachments.Add(display);
        Check(!display.IsCached && display.StatusText == loc["AttachmentStatusInCloud"] &&
              display.SizeText == "0 B");
        var ensure = typeof(MainViewModel).GetMethod("EnsureAttachmentCachedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var item = new MessageListItem(summary, account, folder, false);
        var path = await (Task<string>)ensure.Invoke(vm, [item, attachment])!;
        Check(probe.Downloads == 1 && File.Exists(path) && await File.ReadAllTextAsync(path) == "attachment bytes");
        var stored = (await store.GetBodyAsync(summary.Id))!.Attachments.Single();
        Check(stored.LocalPath == path && stored.Size == "attachment bytes".Length && attachment.LocalPath == path);
        Check(display.IsCached && display.StatusText == loc["AttachmentStatusDownloaded"] &&
              display.SizeText == "16 B" &&
              changes.Contains(nameof(AttachmentItem.SizeText)) &&
              changes.Contains(nameof(AttachmentItem.IsCached)) &&
              changes.Contains(nameof(AttachmentItem.StatusText)));

        var again = await (Task<string>)ensure.Invoke(vm, [item, attachment])!;
        Check(probe.Downloads == 1 && again == path);
        await store.DeleteCachedFoldersAsync(account.Id, [folder.Id]);
        Console.WriteLine("Lazy attachment downloads persist their cached path and size without refetching.");
    }

    private static async Task CheckForwardViewAndPrintAsync(SqliteMailStore store, MailAccount account)
    {
        var loc = LocalizationService.Instance;
        var folder = new MailFolder { AccountId = account.Id, FullName = "Forward fixture", Role = FolderRole.Other };
        folder.Id = await store.SaveFolderAsync(folder);
        var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 42, 43, 44, 45 };
        var attachmentText = Encoding.UTF8.GetBytes("forwarded attachment");
        var originalEml = Encoding.UTF8.GetBytes(
            "From: Sender <sender@example.test>\r\nSubject: Original forward\r\nTo: mail@example.test\r\n\r\nOriginal body\r\n");
        var summary = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 9401, Subject = "Original forward",
            FromName = "Sender", FromAddress = "sender@example.test", ToAddresses = "Mail <mail@example.test>",
            Date = DateTimeOffset.UtcNow.AddMinutes(-10), IsRead = true, HasAttachments = true,
        };
        summary.Id = await store.UpsertMessageAsync(summary);
        await store.SaveBodyAsync(new MessageBody
        {
            MessageId = summary.Id,
            Text = "Plain fallback text",
            Html = "<html><body><p><b>Bold</b> and <i>italic</i></p><p><img src=\"cid:photo-1\"></p></body></html>",
            Attachments =
            [
                new MailAttachment
                {
                    FileName = "photo.png", ContentType = "image/png", ContentId = "photo-1",
                    IsInline = true, Size = png.Length, PartSpecifier = "1.2",
                },
                new MailAttachment
                {
                    FileName = "notes.txt", ContentType = "text/plain",
                    Size = attachmentText.Length, PartSpecifier = "2",
                },
            ],
            AttachmentsLoaded = true,
            InlineImagesLoaded = true,
        });

        var service = DispatchProxy.Create<IMailService, ReaderProbe>();
        var probe = (ReaderProbe)service;
        probe.MessageBytes = originalEml;
        probe.AttachmentBytes["1.2"] = png;
        probe.AttachmentBytes["2"] = attachmentText;
        var compose = new RecordingComposeService();
        var viewer = new RecordingMessageViewer();
        using var vm = new MainViewModel(store, service, new Credentials(), null!, compose,
            NullLogger<MainViewModel>.Instance, messageViewer: viewer);

        vm.ReadingMessage = new MessageListItem(summary, account, folder, false);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (!vm.HasSelectedMessage || vm.IsLoadingMessage)
                await Task.Delay(20, timeout.Token);
        }

        await vm.ForwardCommand.ExecuteAsync(null);
        var forwarded = compose.Calls.Single();
        Check(compose.Calls.Count == 1 && forwarded.Subject == "Fwd: Original forward" && forwarded.To == string.Empty);
        Check(forwarded.HtmlBody is { } forwardedHtml &&
              forwardedHtml.Contains("<b>Bold</b>") && forwardedHtml.Contains("<i>italic</i>") &&
              forwardedHtml.Contains("data:image/png;base64," + Convert.ToBase64String(png)) &&
              !forwardedHtml.Contains("cid:photo-1") &&
              forwardedHtml.Contains("Forwarded message") && forwardedHtml.Contains("Original forward"));
        Check(forwarded.Body.Contains("Forwarded message") && forwarded.Body.Contains("Original forward") &&
              forwarded.AttachmentPaths.Count == 1 &&
              await File.ReadAllTextAsync(forwarded.AttachmentPaths[0]) == "forwarded attachment");
        Check(probe.AttachmentDownloads == 2);
        var plainForward = ForwardHtml.Build("From: sender@example.test\nDate: today\nSubject: Plain",
            new MessageBody { Text = "First line\nSecond line" });
        Check(plainForward.Contains("From: sender@example.test<br>Date: today<br>Subject: Plain") &&
              plainForward.Contains("<p>First line<br>Second line</p>"));
        Console.WriteLine("HTML forward preserves formatting, inline images and regular attachments.");

        var html = "<p>Inline <b>picture</b></p><p><img src=\"data:image/png;base64," +
                   Convert.ToBase64String(png) + "\"></p>";
        var attachmentDirectory = Path.Combine(AppPaths.AttachmentsDirectory, "mime-forward-fixture");
        var attachmentPath = Path.Combine(attachmentDirectory, "forward-note.txt");
        Directory.CreateDirectory(attachmentDirectory);
        await File.WriteAllTextAsync(attachmentPath, "attached file");
        try
        {
            var body = MailMimeBuilder.BuildBody("Plain fallback", html, [attachmentPath]);
            var mime = new MimeMessage
            {
                Subject = "HTML forward",
                Body = body,
            };
            mime.From.Add(new MailboxAddress("Sender", "sender@example.test"));
            mime.To.Add(new MailboxAddress("Recipient", "recipient@example.test"));
            using var serialized = new MemoryStream();
            await mime.WriteToAsync(serialized);
            serialized.Position = 0;
            var parsed = await MimeMessage.LoadAsync(serialized);
            var parts = new List<MimePart>();
            CollectMimeParts(parsed.Body!, parts);
            var plainPart = parts.OfType<TextPart>().Single(part =>
                part.ContentType.IsMimeType("text", "plain") && part.ContentDisposition?.Disposition != ContentDisposition.Attachment);
            var htmlPart = parts.OfType<TextPart>().Single(part => part.ContentType.IsMimeType("text", "html"));
            var htmlText = htmlPart.Text ?? string.Empty;
            var cidMatch = Regex.Match(htmlText, "cid:([^\"'\\s<>]+)");
            Check(plainPart.Text == "Plain fallback" && cidMatch.Success &&
                  htmlText.Contains("<b>picture</b>") && !htmlText.Contains("data:image/"));
            var imagePart = parts.Single(part => part.ContentType.IsMimeType("image", "png"));
            Check(imagePart.ContentId == cidMatch.Groups[1].Value &&
                  imagePart.ContentDisposition?.Disposition == ContentDisposition.Inline);
            using var imageStream = new MemoryStream();
            imagePart.Content!.DecodeTo(imageStream);
            Check(imageStream.ToArray().SequenceEqual(png));
            var filePart = parts.OfType<TextPart>().Single(part =>
                part.FileName == "forward-note.txt" && part.ContentDisposition?.Disposition == ContentDisposition.Attachment);
            Check(filePart.Text == "attached file");
            Console.WriteLine("Outgoing HTML replaces data URLs with CID linked resources and keeps attachments.");
        }
        finally
        {
            TryDeleteDirectory(attachmentDirectory);
        }

        var composeViewModel = new ComposeViewModel(store, DispatchProxy.Create<IMailSender, MissingSentCopy>());
        composeViewModel.Load(account, "recipient@example.test", "HTML", "Plain fallback", htmlBody: html);
        Check(composeViewModel.InitialHtml == html && composeViewModel.SelectedAccount is not null);

        var forwardedPath = string.Empty;
        byte[]? forwardedEml = null;
        compose.OnShow = call =>
        {
            forwardedPath = call.AttachmentPaths.Single();
            forwardedEml = File.ReadAllBytes(forwardedPath);
        };
        await vm.ForwardAsAttachmentCommand.ExecuteAsync(null);
        compose.OnShow = null;
        var attachmentCall = compose.Calls.Last();
        Check(attachmentCall.Subject == "Fwd: Original forward" && attachmentCall.Body == string.Empty &&
              attachmentCall.HtmlBody is null && attachmentCall.AttachmentPaths.Count == 1 &&
              Path.GetExtension(attachmentCall.AttachmentPaths[0]) == ".eml");
        Check(forwardedEml is not null && forwardedEml.SequenceEqual(originalEml));
        Check(!string.IsNullOrEmpty(forwardedPath) && !File.Exists(forwardedPath) &&
              !Directory.Exists(Path.GetDirectoryName(forwardedPath)));
        Console.WriteLine("Forward as attachment sends the original EML and cleans its temporary file.");

        await vm.ShowMessageSourceCommand.ExecuteAsync(null);
        Check(viewer.Calls.Count == 1 && vm.StatusText == string.Empty);
        var viewed = viewer.Calls.Single();
        Check(viewed.Title == loc["MessageSource"] &&
              viewed.Headers.Contains("From: Sender <sender@example.test>") &&
              viewed.Headers.Contains("Subject: Original forward") &&
              !viewed.Headers.Contains("Original body") &&
              viewed.Source.Contains("Original body"));
        var parsedSource = MessageSourceText.Parse([0x41, 0x3a, 0x20, 0xFF, 0x0D, 0x0A, 0x0D, 0x0A, 0x42]);
        Check(parsedSource.Source.EndsWith('B') && parsedSource.Headers.StartsWith("A: ", StringComparison.Ordinal));
        Console.WriteLine("Message source and headers are shown separately, with non-UTF-8 fallback.");

        var printRequests = 0;
        vm.PrintRequested += (_, _) => printRequests++;
        Check(vm.PrintMessageCommand.CanExecute(null));
        vm.PrintMessageCommand.Execute(null);
        Check(printRequests == 1);
        Console.WriteLine("Print command raises the reader print request.");

        await store.DeleteCachedFoldersAsync(account.Id, [folder.Id]);
    }

    private static void CollectMimeParts(MimeEntity entity, List<MimePart> parts)
    {
        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
                CollectMimeParts(child, parts);
        }
        else if (entity is MimePart part)
        {
            parts.Add(part);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task CheckDiagnosticsAsync(SqliteMailStore store, MailAccount account)
    {
        var loc = LocalizationService.Instance;
        var current = AppSettings.Current;
        var savedSettings = (current.NotificationsEnabled, current.WindowWidth, current.WindowHeight,
            current.WindowLeft, current.WindowTop, current.WindowMaximized, current.FolderPaneWidth,
            current.MessagePaneWidth);
        try
        {
            Check(WindowLayout.NormalizeFolderPaneWidth(120) == WindowLayout.MinFolderPaneWidth);
            Check(WindowLayout.NormalizeFolderPaneWidth(500) == WindowLayout.MaxFolderPaneWidth);
            Check(WindowLayout.NormalizeFolderPaneWidth(double.NaN) == 0);
            Check(WindowLayout.NormalizeMessagePaneWidth(100) == WindowLayout.MinMessagePaneWidth);
            Check(WindowLayout.NormalizeMessagePaneWidth(double.PositiveInfinity) == 0);
            Check(WindowLayout.TryGetWindowSize(1280, 820, 1000, 620, out var restoredWidth, out var restoredHeight) &&
                  restoredWidth == 1280 && restoredHeight == 820);
            Check(!WindowLayout.TryGetWindowSize(900, 500, 1000, 620, out _, out _));
            var workingArea = new PixelRect(0, 0, 1920, 1080);
            Check(WindowLayout.IsPositionVisible(new PixelPoint(100, 100), new PixelSize(1000, 700), [workingArea]));
            Check(!WindowLayout.IsPositionVisible(new PixelPoint(-3000, 100), new PixelSize(1000, 700), [workingArea]));

            current.NotificationsEnabled = false;
            current.WindowWidth = 1400;
            current.WindowHeight = 900;
            current.WindowLeft = 120;
            current.WindowTop = 80;
            current.WindowMaximized = true;
            current.FolderPaneWidth = 260;
            current.MessagePaneWidth = 520;
            AppSettings.Save();
            Check(AppSettings.Load() is
            {
                NotificationsEnabled: false, WindowWidth: 1400, WindowHeight: 900, WindowLeft: 120, WindowTop: 80,
                WindowMaximized: true, FolderPaneWidth: 260, MessagePaneWidth: 520,
            });

            var sync = DispatchProxy.Create<IMailService, PartialSync>();
            using (var settingsVm = new MainViewModel(store, sync, new Credentials(), null!, null!,
                       NullLogger<MainViewModel>.Instance))
            {
                Check(!settingsVm.NotificationsEnabled);
                settingsVm.NotificationsEnabled = true;
                Check(settingsVm.NotificationsEnabled && AppSettings.Load().NotificationsEnabled);
            }

            var logDirectory = Path.Combine(AppPaths.DataDirectory, $"log-check-{Guid.NewGuid():N}");
            try
            {
                using var provider = new RotatingFileLoggerProvider(logDirectory, "mail.log",
                    maxBytes: 160, maxFiles: 2, minimumLevel: LogLevel.Warning);
                var logger = provider.CreateLogger("DiagnosticsSmoke");
                Check(!logger.IsEnabled(LogLevel.Information) && logger.IsEnabled(LogLevel.Error));
                logger.LogInformation("ignored diagnostic entry");
                Check(!File.Exists(provider.CurrentLogPath));
                for (var index = 0; index < 12; index++)
                    logger.LogWarning("warning entry {Index} with enough padding to rotate", index);
                var logFileNames = Directory.GetFiles(logDirectory).Select(Path.GetFileName).Order().ToArray();
                Check(logFileNames.SequenceEqual(["mail.1.log", "mail.log"]));
                var logText = string.Concat(Directory.GetFiles(logDirectory).Select(File.ReadAllText));
                Check(logText.Contains("warning entry 11") && logText.Contains("warning entry 10") &&
                      !logText.Contains("ignored diagnostic entry") && logText.Contains("[Warning]") &&
                      logText.Contains("DiagnosticsSmoke"));
                logger.LogError(new InvalidOperationException("log boom"), "failure entry");
                Check(File.ReadAllText(provider.CurrentLogPath).Contains("failure entry") &&
                      File.ReadAllText(provider.CurrentLogPath).Contains("log boom"));
            }
            finally
            {
                TryDeleteDirectory(logDirectory);
            }

            var cacheRoot = Path.Combine(AppPaths.DataDirectory, $"cache-check-{Guid.NewGuid():N}");
            try
            {
                var attachmentFile = Path.Combine(cacheRoot, "Attachments", "message-1", "cached.bin");
                var webViewFile = Path.Combine(cacheRoot, "WebView2", "Default", "cache.bin");
                var draftFile = Path.Combine(cacheRoot, "DraftAttachments", "draft-1", "keep.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(attachmentFile)!);
                Directory.CreateDirectory(Path.GetDirectoryName(webViewFile)!);
                Directory.CreateDirectory(Path.GetDirectoryName(draftFile)!);
                await File.WriteAllBytesAsync(attachmentFile, new byte[512]);
                await File.WriteAllBytesAsync(webViewFile, new byte[256]);
                await File.WriteAllBytesAsync(draftFile, new byte[128]);
                Check(CacheStorage.GetFileCacheSize(cacheRoot) == 768);
                Check(CacheStorage.ClearFileCache(cacheRoot) == 768);
                Check(CacheStorage.GetFileCacheSize(cacheRoot) == 0 && !File.Exists(attachmentFile) &&
                      !File.Exists(webViewFile) && File.Exists(draftFile));

                var cacheStore = new SqliteMailStore(Path.Combine(cacheRoot, "cache.db"));
                await cacheStore.InitializeAsync();
                var cacheAccount = new MailAccount { Id = Guid.NewGuid(), EmailAddress = "cache@example.test" };
                await cacheStore.SaveAccountAsync(cacheAccount);
                var cacheFolder = new MailFolder
                {
                    AccountId = cacheAccount.Id, FullName = "INBOX", Role = FolderRole.Inbox,
                };
                cacheFolder.Id = await cacheStore.SaveFolderAsync(cacheFolder);
                var cacheMessage = new MessageSummary
                {
                    AccountId = cacheAccount.Id, FolderId = cacheFolder.Id, Uid = 1, Subject = "Cached",
                    IsRead = true,
                };
                cacheMessage.Id = await cacheStore.UpsertMessageAsync(cacheMessage);
                var cachedText = new string('x', 2048);
                await cacheStore.SaveBodyAsync(new MessageBody
                {
                    MessageId = cacheMessage.Id, Html = $"<p>{cachedText}</p>", Text = cachedText,
                    Attachments =
                    [
                        new MailAttachment
                        {
                            FileName = "a.txt", ContentType = "text/plain", Size = 10, LocalPath = "/tmp/a.txt",
                        },
                    ],
                });
                Check(await cacheStore.GetCachedBodySizeAsync() >= 2048);
                await cacheStore.ClearCachedBodiesAsync();
                Check(await cacheStore.GetCachedBodySizeAsync() == 0 &&
                      await cacheStore.GetBodyAsync(cacheMessage.Id) is null &&
                      (await cacheStore.GetMessageAsync(cacheMessage.Id))?.Subject == "Cached");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(cacheRoot);
            }

            var liveAttachment = Path.Combine(AppPaths.AttachmentsDirectory, "diag-cache", "cached.bin");
            var liveWebView = Path.Combine(AppPaths.WebViewDataDirectory, "diag-cache", "cache.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(liveAttachment)!);
            Directory.CreateDirectory(Path.GetDirectoryName(liveWebView)!);
            await File.WriteAllBytesAsync(liveAttachment, new byte[512]);
            await File.WriteAllBytesAsync(liveWebView, new byte[256]);
            var diagnosticFolder = new MailFolder { AccountId = account.Id, FullName = "Diagnostics cache" };
            diagnosticFolder.Id = await store.SaveFolderAsync(diagnosticFolder);
            var diagnosticMessage = new MessageSummary
            {
                AccountId = account.Id, FolderId = diagnosticFolder.Id, Uid = 1, Subject = "Cache target",
                IsRead = true,
            };
            diagnosticMessage.Id = await store.UpsertMessageAsync(diagnosticMessage);
            await store.SaveBodyAsync(new MessageBody
            {
                MessageId = diagnosticMessage.Id, Html = "<p>" + new string('y', 1024) + "</p>",
            });

            var confirmCalls = 0;
            var allowClear = false;
            using (var cacheVm = new MainViewModel(store, sync, new Credentials(), null!, null!,
                       NullLogger<MainViewModel>.Instance, confirm: (_, _) =>
                       {
                           confirmCalls++;
                           return Task.FromResult(allowClear);
                       }))
            {
                await cacheVm.RefreshCacheCommand.ExecuteAsync(null);
                Check(cacheVm.CacheSizeText.StartsWith(loc["CacheUsage"].Split("{0}")[0].TrimEnd(),
                          StringComparison.Ordinal) &&
                      !cacheVm.CacheSizeText.Contains(" 0 B", StringComparison.Ordinal));
                await cacheVm.ClearCacheCommand.ExecuteAsync(null);
                Check(confirmCalls == 1 && File.Exists(liveAttachment) && File.Exists(liveWebView) &&
                      await store.GetBodyAsync(diagnosticMessage.Id) is not null);

                allowClear = true;
                await cacheVm.ClearCacheCommand.ExecuteAsync(null);
                Check(confirmCalls == 2 && !File.Exists(liveAttachment) && !File.Exists(liveWebView) &&
                      await store.GetBodyAsync(diagnosticMessage.Id) is null);
                Check(cacheVm.CacheSizeText == loc.Format("CacheUsage", "0 B"));
                Check(cacheVm.StatusText.StartsWith("Cache cleared", StringComparison.Ordinal));
            }

            await store.DeleteMessageAsync(diagnosticMessage.Id);
            await store.DeleteCachedFoldersAsync(account.Id, [diagnosticFolder.Id]);
            Check(AppPaths.LogsDirectory == Path.Combine(AppPaths.DataDirectory, "logs"));
            Console.WriteLine("Diagnostics log rotation, window layout settings, notifications and cache clearing passed.");
        }
        finally
        {
            var restore = AppSettings.Current;
            restore.NotificationsEnabled = savedSettings.NotificationsEnabled;
            restore.WindowWidth = savedSettings.WindowWidth;
            restore.WindowHeight = savedSettings.WindowHeight;
            restore.WindowLeft = savedSettings.WindowLeft;
            restore.WindowTop = savedSettings.WindowTop;
            restore.WindowMaximized = savedSettings.WindowMaximized;
            restore.FolderPaneWidth = savedSettings.FolderPaneWidth;
            restore.MessagePaneWidth = savedSettings.MessagePaneWidth;
            AppSettings.Save();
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

public class ScheduleProbe : DispatchProxy
{
    public List<(Guid AccountId, bool ForceFullSync)> Checks { get; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == nameof(IMailService.SyncAccountAsync) && args is [MailAccount account, _, _, bool force, _])
        {
            Checks.Add((account.Id, force));
            return Task.FromResult(new AccountSyncResult(0, []));
        }

        throw new NotSupportedException(method?.Name);
    }
}

public class AuthenticationProbe : DispatchProxy
{
    public string? Method { get; private set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != nameof(MailKit.IMailService.AuthenticateAsync))
            throw new NotSupportedException(method?.Name);

        Method = args?[0] is MailKit.Security.SaslMechanism mechanism ? mechanism.MechanismName : "password";
        return Task.CompletedTask;
    }
}

public class PartialSync : DispatchProxy
{
    public Guid? FailingAccount { get; set; }
    public List<uint[]> Batches { get; } = [];
    public List<(long Target, long[] Ids)> Moves { get; } = [];

    private Task ApplyMove(object?[] args)
    {
        Moves.Add((((MailFolder)args[2]!).Id, ((MessageSummary[])args[3]!).Select(m => m.Id).ToArray()));
        return Task.CompletedTask;
    }

    private Task ApplyBatch(object?[] args)
    {
        Batches.Add((uint[])args[2]!);
        return ((MailAccount)args[0]!).Id == FailingAccount
            ? Task.FromException(new IOException("Simulated unavailable account"))
            : Task.CompletedTask;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == nameof(IMailService.MoveMessagesAsync) ? ApplyMove(args!) :
        method?.Name == nameof(IMailService.ChangeStateAsync) ? ApplyBatch(args!) :
        method?.Name is nameof(IMailService.SetFlaggedAsync) or nameof(IMailService.SetReadAsync)
            or nameof(IMailService.DeleteMessageAsync) or nameof(IMailService.MoveMessageAsync) or nameof(IMailService.SyncFolderAsync)
            ? Task.CompletedTask
            : method?.Name == nameof(IMailService.SyncAccountAsync)
            ? Task.FromResult(new AccountSyncResult(0, ["Archive"]))
            : throw new NotSupportedException(method?.Name);
}

internal sealed class Credentials : ICredentialStore
{
    public Task<string?> GetPasswordAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>("fixture");
    public Task SetPasswordAsync(Guid accountId, string password, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task DeletePasswordAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public class BodyProbe : DispatchProxy
{
    public int FetchCount { get; private set; }
    public int Downloads { get; private set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == nameof(IMailService.DownloadAttachmentAsync))
        {
            Downloads++;
            var destination = (Stream)args![4]!;
            var bytes = "attachment bytes"u8.ToArray();
            destination.Write(bytes);
            return Task.CompletedTask;
        }

        if (method?.Name != nameof(IMailService.FetchBodyAsync))
            throw new NotSupportedException(method?.Name);
        FetchCount++;
        var message = (MessageSummary)args![2]!;
        return Task.FromResult(new MessageBody { MessageId = message.Id, Text = "Refreshed body" });
    }
}

public class FolderProbe : DispatchProxy
{
    public List<(string Method, MailFolder Folder)> Calls { get; } = [];
    public string? ThrowOn { get; set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name is not (nameof(IMailService.DeleteFolderAsync)
            or nameof(IMailService.MarkFolderReadAsync)
            or nameof(IMailService.EmptyFolderAsync)))
        {
            throw new NotSupportedException(method?.Name);
        }

        var folder = (MailFolder)args![1]!;
        Calls.Add((method.Name, folder));
        return ThrowOn == method.Name
            ? Task.FromException(new IOException("Simulated folder operation failure"))
            : Task.CompletedTask;
    }
}

public class RecordingSender : DispatchProxy
{
    public int Calls { get; private set; }
    public string? LastTo { get; private set; }
    public string? LastCc { get; private set; }
    public string? LastBcc { get; private set; }
    public string? LastSubject { get; private set; }
    public string? LastBody { get; private set; }
    public IReadOnlyList<string>? LastAttachments { get; private set; }
    public string? LastHtmlBody { get; private set; }
    public Exception? Failure { get; set; }
    public bool Result { get; set; }
    public Action? OnSend { get; set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != nameof(IMailSender.SendAsync))
            throw new NotSupportedException(method?.Name);
        Calls++;
        LastTo = args![1] as string;
        LastSubject = args[2] as string;
        LastBody = args[3] as string;
        LastAttachments = args[4] as IReadOnlyList<string>;
        LastCc = args[6] as string;
        LastBcc = args[7] as string;
        LastHtmlBody = args[9] as string;
        OnSend?.Invoke();
        return Failure is null ? Task.FromResult(Result) : Task.FromException<bool>(Failure);
    }
}

public class MissingSentCopy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == nameof(IMailSender.SendAsync)
            ? Task.FromResult(false)
            : throw new NotSupportedException(method?.Name);
}

public sealed record ComposeCall(
    MailAccount? Account,
    string To,
    string Subject,
    string Body,
    IReadOnlyList<string> AttachmentPaths,
    string? Cc,
    MailDraft? Draft,
    MailReplyThread? ReplyThread,
    string? HtmlBody);

public sealed class RecordingComposeService : IComposeService
{
    public List<ComposeCall> Calls { get; } = [];
    public Action<ComposeCall>? OnShow { get; set; }

    public Task<ComposeOutcome> ShowComposeAsync(MailAccount? account, string to, string subject, string body,
        IReadOnlyList<string>? attachmentPaths = null, string? cc = null, MailDraft? draft = null,
        MailReplyThread? replyThread = null, string? htmlBody = null)
    {
        var call = new ComposeCall(account, to, subject, body, attachmentPaths?.ToArray() ?? [], cc, draft,
            replyThread, htmlBody);
        Calls.Add(call);
        OnShow?.Invoke(call);
        return Task.FromResult(ComposeOutcome.Closed);
    }
}

public sealed record ViewerCall(string Title, string Headers, string Source);

public sealed class RecordingMessageViewer : IMessageViewerService
{
    public List<ViewerCall> Calls { get; } = [];

    public Task ShowMessageSourceAsync(string title, string headers, string source)
    {
        Calls.Add(new ViewerCall(title, headers, source));
        return Task.CompletedTask;
    }
}

public class ReaderProbe : DispatchProxy
{
    public byte[] MessageBytes { get; set; } = [];
    public Dictionary<string, byte[]> AttachmentBytes { get; } = [];
    public int MessageDownloads { get; private set; }
    public int AttachmentDownloads { get; private set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == nameof(IMailService.DownloadMessageAsync))
        {
            MessageDownloads++;
            ((Stream)args![3]!).Write(MessageBytes);
            return Task.CompletedTask;
        }

        if (method?.Name == nameof(IMailService.DownloadAttachmentAsync))
        {
            AttachmentDownloads++;
            var attachment = (MailAttachment)args![3]!;
            if (!AttachmentBytes.TryGetValue(attachment.PartSpecifier ?? string.Empty, out var bytes))
                bytes = [];
            ((Stream)args[4]!).Write(bytes);
            return Task.CompletedTask;
        }

        if (method?.Name == nameof(IMailService.SetReadAsync))
            return Task.CompletedTask;

        throw new NotSupportedException(method?.Name);
    }
}
