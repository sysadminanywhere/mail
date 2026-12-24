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
    private static string FormatAddresses(InternetAddressList? addresses) =>
        addresses is null
            ? string.Empty
            : string.Join(", ", addresses.Mailboxes.Select(mailbox =>
                new RecipientContact(mailbox.Name ?? string.Empty, mailbox.Address).Display));

    private static bool HasAttachments(IMessageSummary summary) =>
        summary.Attachments?.Any() == true || HasAttachmentPart(summary.Body);

    private static bool HasAttachmentPart(BodyPart? part) => part switch
    {
        BodyPartMultipart multipart => multipart.BodyParts.Any(HasAttachmentPart),
        BodyPartMessage => true,
        BodyPartBasic basic => IsAttachmentPart(basic),
        _ => false,
    };

    private static bool IsAttachmentPart(BodyPartBasic part)
    {
        if (IsSmimeSignatureType(part.ContentType))
        {
            return false;
        }

        if (string.Equals(part.ContentDisposition?.Disposition, "attachment", StringComparison.OrdinalIgnoreCase) ||
            IsCalendarType(part.ContentType) || IsTnefType(part.ContentType) || IsSmimeEncryptedType(part.ContentType))
        {
            return true;
        }

        var fileName = string.IsNullOrWhiteSpace(part.FileName) ? part.ContentType?.Name : part.FileName;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        return !(!string.IsNullOrWhiteSpace(part.ContentId) &&
                 string.Equals(part.ContentType?.MediaType, "image", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSmimeSignatureType(ContentType? type) =>
        type is not null && (type.IsMimeType("application", "pkcs7-signature") ||
                             type.IsMimeType("application", "x-pkcs7-signature"));

    private static bool IsSmimeEncryptedType(ContentType? type) =>
        type is not null && (type.IsMimeType("application", "pkcs7-mime") ||
                             type.IsMimeType("application", "x-pkcs7-mime"));

    private static bool IsCalendarType(ContentType? type) =>
        type is not null && (type.IsMimeType("text", "calendar") ||
                             type.IsMimeType("application", "ics") ||
                             type.IsMimeType("application", "calendar+json"));

    private static bool IsTnefType(ContentType? type) =>
        type is not null && (type.IsMimeType("application", "ms-tnef") ||
                             type.IsMimeType("application", "vnd.ms-tnef"));

    private static string GetThreadReferences(HeaderList headers)
    {
        return string.Join("\n", ReadIds(HeaderId.References).Concat(ReadIds(HeaderId.InReplyTo))
            .Distinct(StringComparer.Ordinal));

        IEnumerable<string> ReadIds(HeaderId header) =>
            headers[header] is { } value ? MimeUtils.EnumerateReferences(value) : [];
    }

    private static string? GetThreadReferences(IMessageSummary summary)
    {
        if (summary.Envelope is null || !summary.Fields.HasFlag(MessageSummaryItems.References))
            return null;

        return string.Join("\n", (summary.References ?? [])
            .Append(summary.Envelope.InReplyTo).OfType<string>()
            .Distinct(StringComparer.Ordinal));
    }

}
