using System.Text.RegularExpressions;
using MimeKit;

namespace Mail.Infrastructure.Mail;

public static class MailMimeBuilder
{
    private static readonly Regex InlineImage = new(
        """(?<prefix>\bsrc\s*=\s*)(?<quote>["'])(?<url>data:image/(?<subtype>[a-zA-Z0-9.+-]+);base64,(?<data>[a-zA-Z0-9+/=\s]+))\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public static MimeEntity BuildBody(
        string textBody,
        string? htmlBody,
        IReadOnlyList<string>? attachmentPaths = null)
    {
        var builder = new BodyBuilder { TextBody = textBody };
        if (!string.IsNullOrEmpty(htmlBody))
        {
            builder.HtmlBody = ReplaceInlineImages(htmlBody, builder);
        }

        foreach (var path in attachmentPaths ?? [])
        {
            builder.Attachments.Add(path);
        }

        return builder.ToMessageBody();
    }

    public static string ReplaceInlineImages(string? html, BodyBuilder builder)
    {
        if (string.IsNullOrEmpty(html))
        {
            return html ?? string.Empty;
        }

        return InlineImage.Replace(html, match =>
        {
            var subtype = match.Groups["subtype"].Value.ToLowerInvariant();
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(Whitespace.Replace(match.Groups["data"].Value, string.Empty));
            }
            catch (FormatException)
            {
                return match.Value;
            }

            if (bytes.Length == 0)
            {
                return match.Value;
            }

            string cid;
            try
            {
                cid = $"{Guid.NewGuid():N}@mail";
                var extension = subtype switch
                {
                    "jpeg" => "jpg",
                    "svg+xml" => "svg",
                    _ => subtype,
                };
                var resource = builder.LinkedResources.Add($"inline.{extension}", bytes,
                    new ContentType("image", subtype));
                resource.ContentId = cid;
                resource.ContentLocation = null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or MimeKit.ParseException)
            {
                return match.Value;
            }

            return $"{match.Groups["prefix"].Value}{match.Groups["quote"].Value}cid:{cid}{match.Groups["quote"].Value}";
        });
    }
}
