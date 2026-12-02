using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Mail.Core.Domain;
using Mail.App.Localization;

namespace Mail.App.ViewModels;

public sealed partial class MessageListItem : ObservableObject
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    [ObservableProperty]
    private bool isUnread;

    [ObservableProperty]
    private bool isFlagged;

    public MessageListItem(
        MessageSummary message,
        MailAccount account,
        MailFolder folder,
        bool isUnified)
    {
        Message = message;
        Account = account;
        Folder = folder;
        IsUnified = isUnified;
        isUnread = !message.IsRead;
        isFlagged = message.IsFlagged;
        PreviewText = Whitespace.Replace(message.Preview ?? string.Empty, " ").Trim();
    }

    public MessageSummary Message { get; }

    public MailAccount Account { get; private set; }

    public MailFolder Folder { get; private set; }

    internal void RefreshFrom(MessageListItem latest)
    {
        Account = latest.Account;
        Folder = latest.Folder;
        SetRead(!latest.IsUnread);
        SetFlagged(latest.IsFlagged);
        OnPropertyChanged(nameof(AccountColor));
        OnPropertyChanged(nameof(AccountLabel));
        OnPropertyChanged(nameof(IsJunk));
    }

    public bool IsUnified { get; }
    public bool IsJunk => Folder.Role == FolderRole.Junk;

    public string SenderText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Message.FromName))
            {
                return Message.FromName;
            }

            return string.IsNullOrWhiteSpace(Message.FromAddress)
                ? LocalizationService.Instance["UnknownSender"]
                : Message.FromAddress;
        }
    }

    public string SubjectText => string.IsNullOrWhiteSpace(Message.Subject)
        ? LocalizationService.Instance["NoSubject"]
        : Message.Subject;

    public string PreviewText { get; }

    public string SenderInitials
    {
        get
        {
            var name = !string.IsNullOrWhiteSpace(Message.FromName) ? Message.FromName : Message.FromAddress;
            if (string.IsNullOrWhiteSpace(name))
            {
                return "?";
            }

            var parts = name.Split([' ', '.', '-', '_', '@'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return string.Concat(parts[0][0], parts[1][0]).ToUpperInvariant();
            }

            return name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();
        }
    }

    public string AccountColor => Account.Color;

    public string AccountLabel => string.IsNullOrWhiteSpace(Account.DisplayName)
        ? Account.EmailAddress
        : Account.DisplayName;

    public string DateText
    {
        get
        {
            var local = Message.Date.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            if (local.Date == today)
            {
                return local.ToString("HH:mm", CultureInfo.CurrentCulture);
            }

            if (local.Date == today.AddDays(-1))
            {
                return LocalizationService.Instance["Yesterday"];
            }

            return local.Year == DateTimeOffset.Now.Year
                ? local.ToString("d MMM", CultureInfo.CurrentCulture)
                : local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
        }
    }

    public string FullDateText => Message.Date.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);

    public string FromLine => string.IsNullOrWhiteSpace(Message.FromAddress)
        ? SenderText
        : $"{SenderText} <{Message.FromAddress}>";

    public void SetRead(bool isRead)
    {
        Message.IsRead = isRead;
        IsUnread = !isRead;
    }

    public void SetFlagged(bool isFlagged)
    {
        Message.IsFlagged = isFlagged;
        IsFlagged = isFlagged;
    }
}
