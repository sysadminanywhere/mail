using System.IO;
using Mail.Core.Domain;

namespace Mail.App.ViewModels;

public sealed class AttachmentItem
{
    public AttachmentItem(MailAttachment attachment)
    {
        Attachment = attachment;
    }

    public MailAttachment Attachment { get; }

    public string FileName => Attachment.FileName;

    public bool CanPreview => Services.AttachmentPreview.Supports(FileName);

    public string SizeText => FileSizeFormatter.Format(Attachment.Size);

    public bool IsCached => !string.IsNullOrEmpty(Attachment.LocalPath) && File.Exists(Attachment.LocalPath);
}
