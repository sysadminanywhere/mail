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
    private static async Task CheckKeyboardShortcutsAndDragAsync(SqliteMailStore store, MailAccount account)
    {
        var loc = LocalizationService.Instance;
        var inbox = new MailFolder { AccountId = account.Id, FullName = "Keyboard INBOX", Role = FolderRole.Inbox };
        inbox.Id = await store.SaveFolderAsync(inbox);
        var archive = new MailFolder { AccountId = account.Id, FullName = "Keyboard Archive", Role = FolderRole.Archive };
        archive.Id = await store.SaveFolderAsync(archive);
        var trash = new MailFolder { AccountId = account.Id, FullName = "Keyboard Trash", Role = FolderRole.Trash };
        trash.Id = await store.SaveFolderAsync(trash);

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

        // E archives the reading message; Ctrl+Z restores it to the original folder.
        var recorder = (PartialSync)(object)sync;
        await vm.ArchiveMessageCommand.ExecuteAsync(null);
        Check((await store.GetMessageAsync(m2)) is null);
        Check(vm.ReadingMessage is null);
        Check(vm.CanUndoMessageAction && vm.StatusText == loc["MessageArchived"]);
        Check(recorder.SingleMoves.Count == 1 && recorder.SingleMoves[0] == (inbox.Id, archive.Id, 502u));
        var movedUid = 502u + 10_000;
        await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = archive.Id, Uid = movedUid, Subject = "Second",
            IsRead = true, Date = date.AddMinutes(-1),
        });
        await vm.UndoMessageActionCommand.ExecuteAsync(null);
        Check(!vm.CanUndoMessageAction && vm.StatusText == loc["MessageRestored"]);
        Check(recorder.SingleMoves.Count == 2 && recorder.SingleMoves[1] == (archive.Id, inbox.Id, movedUid));
        var restored = (await store.GetMessagesAsync(inbox.Id, null)).Single(message => message.Subject == "Second");
        Check(restored.Uid == movedUid + 10_000 && restored.Id != m2);
        Check((await store.GetMessagesAsync(archive.Id, null)).Count == 0);
        Check((await store.GetFolderAsync(inbox.Id))!.TotalCount == 3 && (await store.GetFolderAsync(archive.Id))!.TotalCount == 0);
        Check(vm.Messages.Any(row => row.Message.Subject == "Second"));

        // Delete moves the message to trash and can also be undone.
        await vm.DeleteMessageCommand.ExecuteAsync(vm.Messages.Single(row => row.Message.Subject == "Second"));
        Check((await store.GetMessageAsync(restored.Id)) is null);
        Check(vm.CanUndoMessageAction && vm.StatusText == loc["MessageDeleted"]);
        Check(recorder.SingleMoves.Count == 3 && recorder.SingleMoves[2] == (inbox.Id, trash.Id, restored.Uid));
        var trashUid = restored.Uid + 10_000;
        await store.UpsertMessageAsync(new MessageSummary
        {
            AccountId = account.Id, FolderId = trash.Id, Uid = trashUid, Subject = "Second",
            IsRead = true, Date = date.AddMinutes(-1),
        });
        await vm.UndoMessageActionCommand.ExecuteAsync(null);
        Check(!vm.CanUndoMessageAction && vm.StatusText == loc["MessageRestored"]);
        Check(recorder.SingleMoves.Count == 4 && recorder.SingleMoves[3] == (trash.Id, inbox.Id, trashUid));
        var restoredAgain = (await store.GetMessagesAsync(inbox.Id, null)).Single(message => message.Subject == "Second");
        Check(restoredAgain.Uid == trashUid + 10_000);
        Check((await store.GetMessagesAsync(trash.Id, null)).Count == 0);
        Check((await store.GetFolderAsync(inbox.Id))!.TotalCount == 3 && (await store.GetFolderAsync(trash.Id))!.TotalCount == 0);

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

        // Reading action tooltips describe what the toggle will do in the current state.
        var unreadRow = new MessageListItem(new MessageSummary { IsRead = false }, account, inbox, false);
        Check(unreadRow.ReadToggleLabel == loc["MarkRead"]);
        Check(unreadRow.ReadToggleTooltip == loc.Format("ShortcutHint", loc["MarkRead"], "V"));
        unreadRow.SetRead(true);
        Check(unreadRow.ReadToggleLabel == loc["MarkUnread"]);
        var flaggedRow = new MessageListItem(new MessageSummary { IsFlagged = true }, account, inbox, false);
        Check(flaggedRow.FlagToggleTooltip == loc.Format("ShortcutHint", loc["Unflag"], "S"));
        var junkRow = new MessageListItem(new MessageSummary(), account,
            new MailFolder { AccountId = account.Id, FullName = "Tooltip Junk", Role = FolderRole.Junk }, false);
        Check(junkRow.JunkToggleLabel == loc["NotJunk"]);
        var notJunkRow = new MessageListItem(new MessageSummary(), account, inbox, false);
        Check(notJunkRow.JunkToggleLabel == loc["MarkJunk"]);
        Check(loc["ShortcutsTitle"].Length > 0 && loc["UndoTooltip"].Contains("Ctrl+Z"));

        await store.DeleteMessageAsync(m1);
        await store.DeleteMessageAsync(m3);
        await store.DeleteMessageAsync(restoredAgain.Id);
        Console.WriteLine("Keyboard shortcuts (read toggle, archive, undo/delete, forward) and drag-over state passed.");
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
}
