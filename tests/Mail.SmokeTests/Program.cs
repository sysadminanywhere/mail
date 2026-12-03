using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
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
using Microsoft.Extensions.Logging.Abstractions;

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
        var summary = new MessageSummary
        {
            AccountId = account.Id, FolderId = folder.Id, Uid = 1, Subject = "First message", IsRead = true
        };
        summary.Id = store.UpsertMessageAsync(summary).GetAwaiter().GetResult();
        store.SaveBodyAsync(new MessageBody { MessageId = summary.Id, Text = "Reading this message" }).GetAwaiter().GetResult();
        CheckBodySearch(store, account, folder).GetAwaiter().GetResult();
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
        CheckSendOutcome(store, account);
        CheckStartTls(store).GetAwaiter().GetResult();
        Console.WriteLine("Draft persistence, remote images, folder ownership and sent-copy warning passed.");
        Console.WriteLine("Refresh preserves open messages and unapplied search, reports partial errors and clears removed messages.");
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

        await store.RefreshFolderCountsAsync(folder.Id);
        await store.PrepareFolderSyncAsync(folder.Id, 456, reset: true);
        Check((await store.GetCachedMessageUidsAsync(folder.Id)).Count == 0);
        Check(await store.GetFolderAsync(folder.Id) is { UidValidity: 456, TotalCount: 0, LastSyncedAt: null });
        Console.WriteLine("Folder sync checkpoints preserve partial batches and reset changed UID validity atomically.");
    }

    private static async Task CheckUpdatesAsync()
    {
        const string filename = "Mail-0.1.1-win-x64-setup.exe";
        const string suffix = "win-x64-setup.exe";
        const string assetListing = """
            [
              {"tag_name":"v9.0.0","draft":true,"assets":[]},
              {"tag_name":"v0.1.1-main.17","assets":[{"name":"Mail-0.1.1-osx-arm64.pkg","state":"uploaded","size":4,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]},
              {"tag_name":"v0.1.1-main.15","assets":[{"name":"Mail-0.1.1-win-x64-setup.exe","state":"uploaded","size":4,"digest":null}]},
              {"tag_name":"v0.1.1-main.8","assets":[{"name":"Mail-0.1.1-win-x64-setup.exe","state":"uploaded","size":4,"digest":"sha256:DIGEST"}]},
              {"tag_name":"v0.1.1-main.12","assets":[{"name":"Mail-0.1.1-win-x64-setup.exe","state":"uploaded","size":4,"digest":"sha256:DIGEST"}]}
            ]
            """;
        byte[] contents = [3, 5, 7, 9];
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contents));

        Check(UpdateVersion.TryParseTag("v0.1.1-main.8", out var older));
        Check(UpdateVersion.TryParseTag("v0.1.1-main.12", out var newer) && newer.CompareTo(older) > 0);
        Check(UpdateVersion.TryParseTag("v0.1.1", out var stable) && stable.CompareTo(newer) > 0);
        Check(older.DisplayName == "0.1.1" && newer.DisplayName == "0.1.1" && stable.DisplayName == "0.1.1");
        Check(!UpdateVersion.TryParseTag("v0.1.1-main.012", out _) && !UpdateVersion.TryParseTag("v0.1", out _));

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
        Check(await updates.CheckAsync(stable, suffix, CancellationToken.None) is null);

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

    private static async Task CheckBodySearch(SqliteMailStore store, MailAccount account, MailFolder inbox)
    {
        var plain = await store.GetMessagesAsync(inbox.Id, "READING THIS");
        Check(plain.Count == 1 && plain[0].Subject == "First message");

        var html = new MessageSummary
        {
            AccountId = account.Id, FolderId = inbox.Id, Uid = 2, Subject = "Newsletter", IsRead = true,
        };
        html.Id = await store.UpsertMessageAsync(html);
        try
        {
            await store.SaveBodyAsync(new MessageBody
            {
                MessageId = html.Id,
                Html = "<p class='internal-token'>Coverage &amp; <strong>проверка</strong>.</p>",
            });
            var unified = (await store.GetUnifiedInboxAsync("COVERAGE & ПРОВЕРКА")).Single();
            Check(unified.Message.Id == html.Id && unified.Account.SignatureRtf == account.SignatureRtf);
            Check((await store.GetMessagesAsync(inbox.Id, "internal-token")).Count == 0);
            Check((await store.GetUnifiedInboxAsync("проверка", filter: MessageFilter.Unread)).Count == 0);
        }
        finally
        {
            await store.DeleteMessageAsync(html.Id);
        }

        Console.WriteLine("Case-insensitive search includes cached plain text and visible text in HTML-only messages.");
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
            <a href="https://example.test/link.png">Link</a>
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
        Check(rendered.Contains("data:image/svg+xml;base64,AAAA") && rendered.Contains("https://example.test/link.png"));
    }

    private static void CheckDraft(SqliteMailStore store, MailAccount account)
    {
        var compose = new ComposeViewModel(store, null!);
        const string quotedBody = "\n\n> Quoted message";
        compose.Load(account, "recipient@example.test", "Planning notes", quotedBody);
        const string formatting = "fixture-formatted-draft";
        compose.ReadFormatting = () => ("<p>Message body</p>", formatting);
        compose.SaveDraftCommand.ExecuteAsync(null).GetAwaiter().GetResult();

        var draft = store.GetDraftsAsync().GetAwaiter().GetResult().Single();
        Check(draft.Subject == "Planning notes" && draft.Body == $"\n\n-- \n{account.Signature}{quotedBody}" &&
            draft.To == "recipient@example.test" && draft.RichText == formatting);
        compose.Load(account, "", "", "", draft: draft);
        Check(compose.Body == draft.Body && compose.DraftRichText == formatting);
        store.DeleteDraftAsync(draft.Id).GetAwaiter().GetResult();
        Check(store.GetDraftsAsync().GetAwaiter().GetResult().Count == 0);
    }

    private static void CheckSendOutcome(SqliteMailStore store, MailAccount account)
    {
        var sender = DispatchProxy.Create<IMailSender, MissingSentCopy>();
        var compose = new ComposeViewModel(store, sender);
        compose.Load(account, "recipient@example.test", "Test", "Test body");
        Check(compose.SelectedAccount is not null);
        compose.SendCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Check(compose.Outcome == ComposeOutcome.SentWithoutCopy);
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

    private static void Check(bool success, [CallerArgumentExpression(nameof(success))] string? assertion = null)
    {
        if (!success)
        {
            throw new InvalidOperationException($"Regression check failed: {assertion}");
        }
    }
}

public class PartialSync : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name is nameof(IMailService.SetFlaggedAsync) or nameof(IMailService.SetReadAsync)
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

public class MissingSentCopy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == nameof(IMailSender.SendAsync)
            ? Task.FromResult(false)
            : throw new NotSupportedException(method?.Name);
}
