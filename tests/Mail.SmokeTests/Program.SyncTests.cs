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
            // QuickResync not supported in this MailKit version; skipping.
            // await client.EnableQuickResyncAsync(timeout.Token);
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

}
