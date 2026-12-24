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

}
