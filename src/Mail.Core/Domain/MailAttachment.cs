namespace Mail.Core.Domain;

/// <summary>
/// Attachment metadata. Content is cached to disk when it is small enough.
/// </summary>
public sealed class MailAttachment
{
    public string FileName { get; set; } = string.Empty;

    public string ContentType { get; set; } = "application/octet-stream";

    public long Size { get; set; }

    public bool IsInline { get; set; }

    public string? ContentId { get; set; }
    public string? PartSpecifier { get; set; }

    /// <summary>Path to the cached copy, or null when the file was too large to cache.</summary>
    public string? LocalPath { get; set; }
}
