using CommunityToolkit.Mvvm.ComponentModel;
using Mail.Core.Domain;
using Mail.App.Localization;
using Wpf.Ui.Controls;

namespace Mail.App.ViewModels;

public enum SidebarItemKind
{
    Unified,
    Account,
    Folder,
}

public sealed partial class SidebarItem : ObservableObject
{
    [ObservableProperty]
    private int unread;

    [ObservableProperty]
    private bool isExpanded = true;

    [ObservableProperty]
    private bool isVisible = true;

    public SidebarItemKind Kind { get; init; }

    public string Title { get; init; } = string.Empty;

    public string? Subtitle { get; init; }

    public SymbolRegular Icon { get; init; } = SymbolRegular.Folder24;

    public string? Color { get; init; }

    public double Indent { get; init; }

    public bool IsSelectable { get; init; } = true;

    public bool IsUnified { get; init; }

    public MailAccount? Account { get; init; }

    public MailFolder? Folder { get; init; }

    public string BadgeText => Unread <= 0 ? string.Empty : Unread > 999 ? "999+" : Unread.ToString();

    partial void OnUnreadChanged(int value)
    {
        OnPropertyChanged(nameof(BadgeText));
    }

    public static SidebarItem CreateUnified(int unread) => new()
    {
        Kind = SidebarItemKind.Unified,
        Title = LocalizationService.Instance["UnifiedInbox"],
        Icon = SymbolRegular.MailMultiple24,
        IsUnified = true,
        IsSelectable = true,
        Unread = unread,
        Indent = 4,
    };

    public static SidebarItem CreateAccount(MailAccount account, int unread) => new()
    {
        Kind = SidebarItemKind.Account,
        Title = string.IsNullOrWhiteSpace(account.DisplayName) ? account.EmailAddress : account.DisplayName,
        Subtitle = account.EmailAddress,
        Color = account.Color,
        Account = account,
        IsSelectable = false,
        Unread = unread,
    };

    public static SidebarItem CreateFolder(MailAccount account, MailFolder folder)
    {
        var icon = folder.Role switch
        {
            FolderRole.Inbox => SymbolRegular.MailInbox24,
            FolderRole.Sent => SymbolRegular.Send24,
            FolderRole.Drafts => SymbolRegular.Drafts24,
            FolderRole.Trash => SymbolRegular.Delete24,
            FolderRole.Archive => SymbolRegular.Archive24,
            FolderRole.Junk => SymbolRegular.Warning24,
            _ => SymbolRegular.Folder24,
        };

        var title = folder.Role switch
        {
            FolderRole.Inbox => LocalizationService.Instance["Inbox"],
            FolderRole.Sent => LocalizationService.Instance["Sent"],
            FolderRole.Drafts => LocalizationService.Instance["Drafts"],
            FolderRole.Trash => LocalizationService.Instance["Trash"],
            FolderRole.Archive => LocalizationService.Instance["Archive"],
            FolderRole.Junk => LocalizationService.Instance["Junk"],
            _ => folder.DisplayName,
        };

        return new SidebarItem
        {
            Kind = SidebarItemKind.Folder,
            Title = title,
            Icon = icon,
            Account = account,
            Folder = folder,
            Unread = folder.UnreadCount,
            Indent = 18,
        };
    }
}
