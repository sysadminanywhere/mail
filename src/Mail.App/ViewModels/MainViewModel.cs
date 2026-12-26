using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.Views;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly Regex HtmlTags = new("<[^>]+>", RegexOptions.Compiled);

    private readonly IMailStore _store;
    private readonly IMailService _mailService;
    private readonly ICredentialStore _credentials;
    private readonly MicrosoftMailOAuth _microsoftOAuth;
    private readonly IAccountEditorService _accountEditor;
    private readonly IComposeService _composeService;
    private readonly IMessageViewerService _messageViewer;
    private readonly IMailSender? _mailSender;
    private readonly ILogger<MainViewModel> _logger;
    private readonly Func<string, string, Task<bool>> _confirm;
    private readonly DispatcherTimer _syncTimer;
    private readonly SemaphoreSlim _outboxGate = new(1, 1);
    private DateTimeOffset _nextOutboxRetry;
    private readonly Dictionary<Guid, DateTimeOffset> _nextMailChecks = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _idleWatchers = [];
    private readonly Dictionary<Guid, bool> _idleMailPending = [];
    private bool _disposed;
    private readonly CancellationTokenSource _indexLifetime = new();

    private void ScheduleIndexUpdate()
    {
        if (_disposed) return;
        var token = _indexLifetime.Token;
        _ = Task.Run(async () =>
        {
            try { await _store.UpdateSearchIndexAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogWarning(ex, "Search index update deferred"); }
        });
    }
    private readonly Dictionary<Guid, MailAccount> _accounts = [];
    private readonly Dictionary<Guid, string> _accountErrors = [];
    private readonly Dictionary<long, MailFolder> _folders = [];
    private readonly HashSet<long> _movingOrDeletingMessages = [];
    private readonly HashSet<long> _updatingReadState = [];

    private CancellationTokenSource? _loadCancellation;
    private string? _appliedSearch;
    private CancellationTokenSource? _remoteImageCancellation;
    private MessageBody? _readingBody;
    private readonly HashSet<Uri> _remoteImageSources = [];
    private readonly Dictionary<Uri, string> _remoteImageData = [];
    private bool _suppressSelection;
    private bool _suppressMessageSelection;
    private bool _initialized;

    public MainViewModel(
        IMailStore store,
        IMailService mailService,
        ICredentialStore credentials,
        IAccountEditorService accountEditor,
        IComposeService composeService,
        ILogger<MainViewModel> logger,
        MicrosoftMailOAuth? microsoftOAuth = null,
        Func<string, string, Task<bool>>? confirm = null,
        IMessageViewerService? messageViewer = null,
        IMailSender? mailSender = null)
    {
        _store = store;
        _mailService = mailService;
        _credentials = credentials;
        _microsoftOAuth = microsoftOAuth ?? new MicrosoftMailOAuth(credentials);
        _accountEditor = accountEditor;
        _composeService = composeService;
        _messageViewer = messageViewer ?? new MessageViewerService();
        _mailSender = mailSender;
        _logger = logger;
        _confirm = confirm ?? DesktopDialogs.ConfirmAsync;

        isDarkTheme = ThemeService.IsDark;
        compactList = AppSettings.Current.CompactList;
        readingZoom = Math.Clamp(AppSettings.Current.ReadingZoom, 50, 200);
        groupConversations = AppSettings.Current.GroupConversations;
        messageSort = Enum.IsDefined(AppSettings.Current.MessageSort)
            ? AppSettings.Current.MessageSort
            : MessageSortOrder.NewestFirst;
        settingsLanguage = LocalizationService.Instance.LanguageCode;
        settingsTheme = AppSettings.Current.Theme is "Light" or "Dark" ? AppSettings.Current.Theme : "System";
        useOutboxQueue = AppSettings.Current.UseOutboxQueue;
        notificationsEnabled = AppSettings.Current.NotificationsEnabled;

        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _syncTimer.Tick += async (_, _) =>
        {
            await SyncDueAccountsAsync();
            await RetryOutboxIfDueAsync();
        };
        _undoTimer.Tick += (_, _) => ClearUndo();

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        catch (PlatformNotSupportedException)
        {
            // Network change notifications are optional; startup and manual retries still work.
        }
    }

    public ObservableCollection<SidebarItem> SidebarItems { get; } = [];

    public event EventHandler<int>? NewMailReceived;

    public event EventHandler? PrintRequested;

    [ObservableProperty]
    private int unreadInboxCount;

    private ObservableCollection<MessageListItem> _messages = [];

    public ObservableCollection<MessageListItem> Messages
    {
        get => _messages;
        private set => SetProperty(ref _messages, value);
    }

    public ObservableCollection<AttachmentItem> Attachments { get; } = [];

    [ObservableProperty]
    private bool hasAttachments;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(MarkFolderReadCommand))]
    [NotifyCanExecuteChangedFor(nameof(EmptyFolderCommand))]
    private SidebarItem? selectedSidebarItem;

    [ObservableProperty]
    private MessageListItem? selectedMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ArchiveMessageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PrintMessageCommand))]
    [NotifyPropertyChangedFor(nameof(CanAlwaysShowRemoteImages))]
    [NotifyCanExecuteChangedFor(nameof(ReadOlderMessageCommand), nameof(ReadNewerMessageCommand))]
    private MessageListItem? readingMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadOlderMessageCommand), nameof(ReadNewerMessageCommand))]
    private IReadOnlyList<MessageListItem> conversationMessages = [];

    [ObservableProperty]
    private bool hasConversation;

    [ObservableProperty]
    private bool groupConversations;

    partial void OnGroupConversationsChanged(bool value)
    {
        AppSettings.Current.GroupConversations = value;
        AppSettings.Save();
        _ = LoadMessagesAsync(preserveSelection: true);
    }

    [ObservableProperty]
    private string messageHtml = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRemoteImagesPrompt))]
    private bool hasRemoteImages;

    [ObservableProperty]
    private bool isLoadingRemoteImages;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRemoteImagesPrompt))]
    private bool remoteImagesLoaded;

    public bool ShowRemoteImagesPrompt => HasRemoteImages && !RemoteImagesLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAlwaysShowRemoteImages))]
    private bool remoteImageSenderTrusted;

    [ObservableProperty]
    private string remoteImageStatus = string.Empty;

    public bool CanAlwaysShowRemoteImages => !RemoteImageSenderTrusted &&
        !string.IsNullOrWhiteSpace(ReadingMessage?.Message.FromAddress);

    [ObservableProperty]
    private bool hasSelectedMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PrintMessageCommand))]
    private bool isLoadingMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(MarkFolderReadCommand))]
    [NotifyCanExecuteChangedFor(nameof(EmptyFolderCommand))]
    private bool isSyncing;

    [ObservableProperty]
    private bool hasAccounts;

    [ObservableProperty]
    private bool showWelcome = true;

    [ObservableProperty]
    private bool hasMessages;

    private const int MaxStatusLength = 300;
    private string statusText = string.Empty;

    public string StatusText
    {
        get => statusText;
        set
        {
            var normalized = NormalizeStatusText(value);
            if (!string.Equals(statusText, normalized, StringComparison.Ordinal))
            {
                SetProperty(ref statusText, normalized);
            }
        }
    }

    private static string NormalizeStatusText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var singleLine = Regex.Replace(value, @"\s+", " ").Trim();
        return singleLine.Length <= MaxStatusLength
            ? singleLine
            : singleLine[..(MaxStatusLength - 1)] + "…";
    }

    [ObservableProperty]
    private string folderTitle = string.Empty;

    [ObservableProperty]
    private string folderSubtitle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchText))]
    private string searchText = string.Empty;

    [ObservableProperty]
    private MessageFilter activeMessageFilter;

    [ObservableProperty]
    private bool isFlaggedFilterActive;

    [ObservableProperty]
    private bool isUnflaggedFilterActive;

    [ObservableProperty]
    private MessageSortOrder messageSort;

    [ObservableProperty]
    private bool isMessageListFiltered;


    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    partial void OnActiveMessageFilterChanged(MessageFilter value) => _ = LoadMessagesAsync();

    partial void OnIsFlaggedFilterActiveChanged(bool value) => _ = LoadMessagesAsync();

    partial void OnIsUnflaggedFilterActiveChanged(bool value) => _ = LoadMessagesAsync();

    partial void OnMessageSortChanged(MessageSortOrder value)
    {
        AppSettings.Current.MessageSort = value;
        AppSettings.Save();
        _ = LoadMessagesAsync(preserveSelection: true);
    }

    [ObservableProperty]
    private bool isDarkTheme;

    [ObservableProperty]
    private string settingsLanguage;

    [ObservableProperty]
    private string settingsTheme;

    [ObservableProperty]
    private IReadOnlyList<MailAccount> settingsAccounts = [];

    [ObservableProperty]
    private MailAccount? settingsAccount;

    [ObservableProperty]
    private bool useOutboxQueue;

    partial void OnUseOutboxQueueChanged(bool value)
    {
        AppSettings.Current.UseOutboxQueue = value;
        AppSettings.Save();
    }

    [ObservableProperty]
    private bool notificationsEnabled;

    partial void OnNotificationsEnabledChanged(bool value)
    {
        AppSettings.Current.NotificationsEnabled = value;
        AppSettings.Save();
    }

    [ObservableProperty]
    private string cacheSizeText = string.Empty;

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        try
        {
            await _store.InitializeAsync();
            ScheduleIndexUpdate();
            _ = Task.Run(async () =>
            {
                try { await _store.CleanupAttachmentsAsync(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Attachment cleanup failed"); }
            });
            await ReloadSidebarAsync(selectUnified: true);
            await LoadMessagesAsync();
            var accounts = _accounts.Values.Where(account => account.IsEnabled).ToArray();
            foreach (var account in accounts)
                ConfigureMailChecking(account);
            _syncTimer.Start();
            _ = RetryOutboxAsync();
            _ = RefreshCacheSizeAsync();
            _ = SyncAllAsync(accounts: accounts.Where(account => account.CheckMailOnStartup).ToArray());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize the mail application");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await SyncAllAsync(forceFullSync: true);
    }

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        var saved = await _accountEditor.ShowEditorAsync(null);
        if (saved is null)
        {
            return;
        }

        await SyncSingleAccountAsync(saved);
        await ReloadSidebarAsync(selectUnified: false, selectAccountId: saved.Id);
        ConfigureMailChecking(saved);
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private async Task EditAccountAsync(MailAccount? account)
    {
        if (account is null)
        {
            return;
        }

        var saved = await _accountEditor.ShowEditorAsync(account);
        if (saved is null)
        {
            return;
        }

        StopMailChecking(saved.Id);
        await SyncSingleAccountAsync(saved);
        await ReloadSidebarAsync(
            selectUnified: false,
            selectFolderId: SelectedSidebarItem?.Folder?.Id,
            selectAccountId: saved.Id);
        ConfigureMailChecking(saved);
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private async Task DeleteAccountAsync(MailAccount? account)
    {
        if (account is null)
        {
            return;
        }

        if (!await DesktopDialogs.ConfirmAsync(
            LocalizationService.Instance["DeleteAccountConfirm"],
            LocalizationService.Instance["DeleteAccount"]))
        {
            return;
        }

        try
        {
            await _store.DeleteAccountAsync(account.Id);
            StopMailChecking(account.Id);
            _accountErrors.Remove(account.Id);
            if (AppSettings.Current.CollapsedAccountIds.Remove(account.Id))
            {
                AppSettings.Save();
            }

            await _credentials.DeletePasswordAsync(account.Id);
            await _microsoftOAuth.ForgetSessionAsync(account);
            await ReloadSidebarAsync(selectUnified: true);
            await LoadMessagesAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }






    private void RenderReadingBody()
    {
        if (_readingBody is { } body)
        {
            MessageHtml = MessageHtmlRenderer.Render(body, IsDarkTheme, remoteImages: _remoteImageData);
        }
    }

    private MailAccount? GetCurrentAccount()
    {
        if (SelectedSidebarItem?.Account is { } account)
        {
            return account;
        }

        if (SelectedSidebarItem?.Folder is { } folder && _accounts.TryGetValue(folder.AccountId, out var owner))
        {
            return owner;
        }

        return _accounts.Count == 1 ? _accounts.Values.First() : null;
    }

    private void UpdateBadges()
    {
        UnreadInboxCount = _folders.Values
            .Where(folder => folder.Role == FolderRole.Inbox &&
                             _accounts.TryGetValue(folder.AccountId, out var account) && account.IsEnabled)
            .Sum(folder => folder.UnreadCount);
        var unified = SidebarItems.FirstOrDefault(i => i.IsUnified);
        if (unified is not null)
        {
            unified.Unread = UnreadInboxCount;
        }

        foreach (var item in SidebarItems)
        {
            if (item.Kind == SidebarItemKind.Account && item.Account is { } account)
            {
                item.Unread = _folders.Values
                    .Where(f => f.AccountId == account.Id && f.Role == FolderRole.Inbox)
                    .Sum(f => f.UnreadCount);
            }
            else if (item.Folder is { } folder)
            {
                item.Unread = folder.UnreadCount;
            }
        }
    }

    private void UpdateAttachments(IEnumerable<MailAttachment> attachments)
    {
        Attachments.Clear();

        foreach (var attachment in attachments.Where(a => !a.IsInline))
        {
            Attachments.Add(new AttachmentItem(attachment));
        }

        HasAttachments = Attachments.Count > 0;
    }

    private void ClearAttachments()
    {
        if (Attachments.Count == 0 && !HasAttachments)
        {
            return;
        }

        Attachments.Clear();
        HasAttachments = false;
    }

    private void UpdateFolderSubtitle()
    {
        var loc = LocalizationService.Instance;
        var isUnified = SelectedSidebarItem?.IsUnified == true;
        if (isUnified)
            FolderTitle = loc["UnifiedInbox"];

        FolderSubtitle = isUnified && GroupConversations
            ? loc.Format("ConversationListCounts", Messages.Count, Messages.Sum(row => Math.Max(1, row.Conversation.Count)))
            : $"{Messages.Count} {loc["Messages"]}";
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _ = ReloadForLanguageAsync();
    }

    private async Task ReloadForLanguageAsync()
    {
        foreach (var attachment in Attachments)
        {
            attachment.Refresh();
        }

        var current = SelectedSidebarItem;
        await ReloadSidebarAsync(current?.IsUnified == true, current?.Folder?.Id);
        await LoadMessagesAsync(preserveSelection: true);
        await RefreshCacheSizeAsync();
    }

    private static string StripHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        return WebUtility.HtmlDecode(HtmlTags.Replace(html, " "));
    }

    public void Dispose()
    {
        CancelRemoteImageLoad();
        if (_disposed) return;
        _disposed = true;
        try
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        }
        catch (PlatformNotSupportedException)
        {
            // Network change notifications were unavailable when the view model was created.
        }

        _indexLifetime.Cancel();
        _indexLifetime.Dispose();
        _syncTimer.Stop();
        _undoTimer.Stop();
        foreach (var accountId in _idleWatchers.Keys.ToArray())
            StopMailChecking(accountId);
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _loadCancellation?.Cancel();
    }
}
