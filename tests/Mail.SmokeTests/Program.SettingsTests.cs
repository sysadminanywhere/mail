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

}
