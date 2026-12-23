using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Mail.App.Localization;
using Mail.Core.Domain;

namespace Mail.App.ViewModels;

public sealed class AttachmentItem : ObservableObject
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

    public string StatusText => IsCached
        ? LocalizationService.Instance["AttachmentStatusDownloaded"]
        : LocalizationService.Instance["AttachmentStatusInCloud"];

    public void Refresh()
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(IsCached));
        OnPropertyChanged(nameof(StatusText));
    }
}
