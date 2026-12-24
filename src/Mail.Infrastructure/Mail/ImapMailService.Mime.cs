using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Security;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;
using IMailService = Mail.Core.Abstractions.IMailService;
using IMailStore = Mail.Core.Abstractions.IMailStore;
using MailFolder = Mail.Core.Domain.MailFolder;
using MessageSummary = Mail.Core.Domain.MessageSummary;

namespace Mail.Infrastructure.Mail;

public sealed partial class ImapMailService
{
    public async Task<MessageBody> FetchBodyAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {

        using var client = await ConnectImapAsync(account, cancellationToken);
        var serverFolder = client.GetFolder(folder.FullName);
        await serverFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        try
        {
            EnsureCurrentUidValidity(folder, serverFolder);
            var mime = await serverFolder.GetMessageAsync(new UniqueId(message.Uid), cancellationToken);
            return new MessageBody
            {
                MessageId = message.Id,
                Html = mime.HtmlBody,
                Text = GetTextBody(mime),
                ReplyInfo = BuildReplyInfo(account, message, mime.Headers),
                Attachments = await SaveAttachmentsAsync(message.Id, mime, cancellationToken),
                AttachmentsLoaded = true,
                InlineImagesLoaded = true,
            };
        }
        finally
        {
            await serverFolder.CloseAsync(expunge: false, cancellationToken);
        }
    }

    public async Task DownloadMessageAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureCurrentUidValidity(folder, source);
        await using var stream = await source.GetStreamAsync(new UniqueId(message.Uid), cancellationToken);
        await stream.CopyToAsync(destination, cancellationToken);
    }

    public async Task DownloadAttachmentAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        MailAttachment attachment,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureCurrentUidValidity(folder, source);
        var uid = new UniqueId(message.Uid);

        MimeEntity? entity;
        if (attachment.PartSpecifier is { Length: > 0 } partSpecifier && source is IImapFolder imapFolder)
        {
            entity = await imapFolder.GetBodyPartAsync(uid, partSpecifier, cancellationToken);
        }
        else
        {
            // Older cached metadata does not identify a MIME part. Reject ambiguous matches.
            var mime = await source.GetMessageAsync(uid, cancellationToken);
            var matches = GetAttachmentEntities(mime)
                .Where(candidate => MatchesAttachment(candidate, attachment))
                .Take(2)
                .ToArray();
            entity = matches.Length == 1 ? matches[0] : null;
        }

        if (entity is null || !HasContent(entity) || !MatchesAttachment(entity, attachment))
        {
            throw new InvalidOperationException("The selected attachment could not be identified on the server.");
        }

        await WriteEntityAsync(entity, destination, cancellationToken);
    }

    private static bool MatchesAttachment(MimeEntity entity, MailAttachment attachment) =>
        string.Equals(entity.ContentType.MimeType, attachment.ContentType, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entity.ContentId?.Trim('<', '>'), attachment.ContentId, StringComparison.Ordinal) &&
        (string.IsNullOrWhiteSpace(GetEntityFileName(entity))
            ? attachment.FileName.StartsWith("attachment-", StringComparison.Ordinal) ||
              (IsTnef(entity) && attachment.FileName == "winmail.dat") ||
              (IsSmimeEncrypted(entity) && attachment.FileName == "smime.p7m")
            : string.Equals(SanitizeFileName(GetEntityFileName(entity)!), attachment.FileName, StringComparison.Ordinal));

    private static List<MimeEntity> GetAttachmentEntities(MimeMessage mime) =>
        GetAttachableEntities(mime).Select(item => item.Entity).ToList();

    private static string? GetEntityFileName(MimeEntity entity) => entity switch
    {
        MimePart part => part.FileName,
        _ => entity.ContentDisposition?.FileName ?? entity.ContentType.Name,
    };

    private static bool HasContent(MimeEntity entity) => entity switch
    {
        MessagePart { Message: not null } => true,
        MimePart { Content: not null } => true,
        _ => false,
    };

    private static async Task WriteEntityAsync(MimeEntity entity, Stream destination, CancellationToken cancellationToken)
    {
        switch (entity)
        {
            case MessagePart { Message: { } nested }:
                await nested.WriteToAsync(destination, cancellationToken);
                break;
            case MimePart { Content: { } content }:
                await content.DecodeToAsync(destination, cancellationToken);
                break;
            default:
                throw new InvalidOperationException("The selected attachment has no decodable content.");
        }
    }

    public async Task<MailReplyInfo> GetReplyInfoAsync(
        MailAccount account,
        MailFolder folder,
        MessageSummary message,
        CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var source = client.GetFolder(folder.FullName);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureCurrentUidValidity(folder, source);
        var headers = await source.GetHeadersAsync(new UniqueId(message.Uid), cancellationToken);
        return BuildReplyInfo(account, message, headers);
    }

    private static MailReplyInfo BuildReplyInfo(MailAccount account, MessageSummary message, HeaderList headers)
    {
        var replyTo = new InternetAddressList(ReadAddresses(HeaderId.ReplyTo));
        if (replyTo.Count == 0)
        {
            replyTo.AddRange(ReadAddresses(HeaderId.From));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { account.EmailAddress };
        var to = new InternetAddressList(replyTo.Mailboxes.Concat(ReadAddresses(HeaderId.To))
            .Where(address => seen.Add(address.Address)));
        var cc = new InternetAddressList(ReadAddresses(HeaderId.Cc).Where(address => seen.Add(address.Address)));

        var parentId = headers[HeaderId.MessageId] is { } messageId
            ? MimeUtils.ParseMessageId(messageId) ?? message.MessageId
            : message.MessageId;
        var references = ReadMessageIds(HeaderId.References).ToArray();
        if (references.Length == 0 && ReadMessageIds(HeaderId.InReplyTo).Take(2).ToArray() is [var priorId])
        {
            references = [priorId];
        }

        var thread = string.IsNullOrWhiteSpace(parentId) ? null : new MailReplyThread(parentId, references);
        return new MailReplyInfo(replyTo.ToString(false), to.ToString(false), cc.ToString(false), thread);

        IEnumerable<MailboxAddress> ReadAddresses(HeaderId id) =>
            headers[id] is { } value && InternetAddressList.TryParse(value, out var addresses) ? addresses.Mailboxes : [];

        IEnumerable<string> ReadMessageIds(HeaderId id) =>
            headers[id] is { } value ? MimeUtils.EnumerateReferences(value) : [];
    }

    private static string? GetTextBody(MimeMessage mime)
    {
        var primary = mime.TextBody;
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary;
        }

        // Apple Mail can put an empty text/plain part before an attachment and keep
        // the visible signature in another text/plain part of the same message.
        var parts = mime.BodyParts.OfType<TextPart>()
            .Where(part => part.IsPlain && !part.IsAttachment &&
                           string.IsNullOrWhiteSpace(part.FileName))
            .Select(part => part.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToArray();
        return parts.Length > 0 ? string.Join("\n", parts) : primary;
    }

    private static bool IsInlineImage(MimePart part) =>
        !string.IsNullOrEmpty(part.ContentId) &&
        part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase);

    private static bool IsExplicitAttachment(MimeEntity entity) =>
        string.Equals(entity.ContentDisposition?.Disposition, "attachment", StringComparison.OrdinalIgnoreCase);

    private static bool IsSmimeSignature(MimeEntity entity) =>
        entity.ContentType.IsMimeType("application", "pkcs7-signature") ||
        entity.ContentType.IsMimeType("application", "x-pkcs7-signature");

    private static bool IsSmimeEncrypted(MimeEntity entity) =>
        entity.ContentType.IsMimeType("application", "pkcs7-mime") ||
        entity.ContentType.IsMimeType("application", "x-pkcs7-mime");

    private static bool IsCalendar(MimeEntity entity) =>
        entity.ContentType.IsMimeType("text", "calendar") ||
        entity.ContentType.IsMimeType("application", "ics") ||
        entity.ContentType.IsMimeType("application", "calendar+json");

    private static bool IsTnef(MimeEntity entity) =>
        entity.ContentType.IsMimeType("application", "ms-tnef") ||
        entity.ContentType.IsMimeType("application", "vnd.ms-tnef");

    private static bool IsAttachmentPart(MimeEntity entity)
    {
        if (IsSmimeSignature(entity))
        {
            return false;
        }

        if (entity is MessagePart)
        {
            return true;
        }

        if (IsExplicitAttachment(entity) || IsCalendar(entity) || IsTnef(entity) || IsSmimeEncrypted(entity))
        {
            return true;
        }

        if (entity is not MimePart part)
        {
            return false;
        }

        if (IsInlineImage(part))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(part.FileName))
        {
            return true;
        }

        return string.Equals(part.ContentDisposition?.Disposition, "inline", StringComparison.OrdinalIgnoreCase) &&
               part.ContentType.MediaType is not ("text" or "image" or "multipart");
    }

    private static string GetAttachmentFileName(MimeEntity entity, ref int index)
    {
        var name = GetEntityFileName(entity);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return SanitizeFileName(name);
        }

        index++;
        if (entity is MessagePart)
        {
            return $"attachment-{index}.eml";
        }

        if (IsCalendar(entity))
        {
            return $"attachment-{index}.ics";
        }

        if (IsTnef(entity))
        {
            return "winmail.dat";
        }

        if (IsSmimeEncrypted(entity))
        {
            return "smime.p7m";
        }

        return $"attachment-{index}";
    }

    private static List<(MimeEntity Entity, string PartSpecifier)> GetAttachableEntities(MimeMessage mime)
    {
        var result = new List<(MimeEntity, string)>();
        using var iterator = new MimeIterator(mime);
        while (iterator.MoveNext())
        {
            var entity = iterator.Current;
            if (entity is not (MimePart or MessagePart))
            {
                continue;
            }

            if ((entity is MimePart part && IsInlineImage(part)) || IsAttachmentPart(entity))
            {
                result.Add((entity, iterator.PathSpecifier));
            }
        }

        return result;
    }

    private async Task<List<MailAttachment>> SaveAttachmentsAsync(
        long messageId,
        MimeMessage mime,
        CancellationToken cancellationToken)
    {
        var attachments = new List<MailAttachment>();
        var index = 0;
        foreach (var (entity, partSpecifier) in GetAttachableEntities(mime))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileName = GetAttachmentFileName(entity, ref index);
            var contentId = entity.ContentId;
            var declaredSize = entity.ContentDisposition?.Size;
            if (declaredSize is <= 0)
            {
                declaredSize = null;
            }
            var isInline = entity is MimePart inlinePart && IsInlineImage(inlinePart) && !IsExplicitAttachment(entity);
            var attachment = new MailAttachment
            {
                FileName = fileName,
                ContentType = entity.ContentType.MimeType,
                Size = declaredSize ?? 0,
                IsInline = isInline,
                ContentId = contentId?.Trim('<', '>'),
                PartSpecifier = partSpecifier,
            };

            if (HasContent(entity) && (declaredSize is null || declaredSize <= MaxCachedAttachmentSize))
            {
                string? directory = null;
                string? path = null;
                try
                {
                    directory = Path.Combine(
                        AppPaths.AttachmentsDirectory,
                        messageId.ToString(CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(directory);

                    path = Path.Combine(directory, MakeUniqueFileName(directory, fileName));
                    await using (var stream = File.Create(path))
                    {
                        await WriteEntityAsync(entity, stream, cancellationToken);
                    }

                    // Content-Disposition often omits the size. Decode once to learn the real
                    // size and keep the cached copy only when it fits the cache limit.
                    var actualSize = new FileInfo(path).Length;
                    attachment.Size = actualSize;
                    if (actualSize <= MaxCachedAttachmentSize)
                    {
                        attachment.LocalPath = path;
                    }
                    else
                    {
                        File.Delete(path);
                        DeleteDirectoryIfEmpty(directory);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    if (path is not null)
                    {
                        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    if (directory is not null)
                    {
                        DeleteDirectoryIfEmpty(directory);
                    }
                    _logger.LogWarning(ex, "Could not cache attachment {File} for message {MessageId}", fileName, messageId);
                }
            }

            attachments.Add(attachment);
        }

        return attachments;
    }

    private static void DeleteDirectoryIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (IOException) { /* Another attachment or cleanup may use the directory. */ }
        catch (UnauthorizedAccessException) { /* Skip inaccessible cache entries. */ }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(invalid.Contains(ch) ? '_' : ch);
        }

        var result = builder.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(result))
        {
            return "attachment";
        }

        if (result.Length > 120)
        {
            var extension = Path.GetExtension(result);
            if (extension.Length > 20)
            {
                extension = string.Empty;
            }

            result = string.Concat(result.AsSpan(0, 120 - extension.Length), extension);
        }

        return result;
    }

    private static string MakeUniqueFileName(string directory, string fileName)
    {
        if (!File.Exists(Path.Combine(directory, fileName)))
        {
            return fileName;
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{name} ({i}){extension}";
            if (!File.Exists(Path.Combine(directory, candidate)))
            {
                return candidate;
            }
        }

        return $"{Guid.NewGuid():N}{extension}";
    }

}
