using System.Globalization;
using Avalonia.Data.Converters;
using Mail.App.Controls;
using Mail.Core.Domain;

namespace Mail.App.Converters;

public sealed class FolderIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => (value as MailFolder)?.Role switch
    {
        FolderRole.Inbox => MailIcons.Inbox,
        FolderRole.Sent => MailIcons.Send,
        FolderRole.Drafts => MailIcons.Draft,
        FolderRole.Trash => MailIcons.Trash,
        FolderRole.Archive => MailIcons.Archive,
        FolderRole.Junk => MailIcons.Spam,
        FolderRole => MailIcons.Folder,
        _ => MailIcons.Mail,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
