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
    private bool hasRemoteImages;

    [ObservableProperty]
    private bool isLoadingRemoteImages;

    [ObservableProperty]
    private bool remoteImagesLoaded;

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

    [ObservableProperty]
    private string statusText = string.Empty;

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
    private MessageSortOrder messageSort;

    [ObservableProperty]
    private bool isMessageListFiltered;


    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    partial void OnActiveMessageFilterChanged(MessageFilter value) => _ = LoadMessagesAsync();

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

    [RelayCommand]
    private async Task ToggleFlagAsync(MessageListItem? item)
    {
        item ??= ReadingMessage;
        if (item is null)
        {
            return;
        }

        var next = !item.IsFlagged;
        item.SetFlagged(next);

        try
        {
            await _mailService.SetFlaggedAsync(item.Account, item.Folder, item.Message, next);
            await _store.SetMessageFlaggedAsync(item.Message.Id, next);
            if (ActiveMessageFilter == MessageFilter.Flagged)
            {
                await LoadMessagesAsync(preserveSelection: true);
            }
        }
        catch (Exception ex)
        {
            item.SetFlagged(!next);
            _logger.LogWarning(ex, "Failed to change the flagged state");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleReadAsync(MessageListItem? item)
    {
        item ??= ReadingMessage;
        if (item is null)
        {
            return;
        }

        await SetReadStateAsync(item, item.IsUnread);
        if (ActiveMessageFilter == MessageFilter.Unread)
        {
            await LoadMessagesAsync(preserveSelection: true);
        }
    }

    [RelayCommand]
    private async Task PreviewAttachmentAsync(AttachmentItem? item)
    {
        if (item is not { CanPreview: true } || ReadingMessage is not { } message || !Attachments.Contains(item))
            return;

        try
        {
            var path = await EnsureAttachmentCachedAsync(message, item.Attachment);
            if (ReadingMessage == message && Attachments.Contains(item))
                await new AttachmentPreviewWindow(path, item.FileName).ShowDialog(DesktopDialogs.Owner);
        }
        catch (Exception ex)
        {
            StatusText = $"{LocalizationService.Instance["PreviewFailed"]} {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenAttachmentAsync(AttachmentItem? item)
    {
        if (item is null || ReadingMessage is not { } message || !Attachments.Contains(item))
        {
            return;
        }

        try
        {
            var path = await EnsureAttachmentCachedAsync(message, item.Attachment);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveAttachmentAsync(AttachmentItem? item)
    {
        if (item is null || ReadingMessage is not { } message || !Attachments.Contains(item))
        {
            return;
        }

        var filePath = await DesktopDialogs.SaveFileAsync(LocalizationService.Instance["SaveAttachment"], item.FileName);
        if (filePath is null)
        {
            return;
        }

        try
        {
            await WriteAttachmentAsync(message, item.Attachment, filePath, overwrite: true);
            await UpdateAttachmentSizeAsync(message, item.Attachment, new FileInfo(filePath).Length);
            StatusText = $"{LocalizationService.Instance["AttachmentSaved"]}: {filePath}";
        }
        catch (Exception ex)
        {
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveAllAttachmentsAsync()
    {
        if (ReadingMessage is not { } message || Attachments.Count == 0)
        {
            return;
        }

        var attachments = Attachments.Select(item => item.Attachment).ToArray();
        var loc = LocalizationService.Instance;
        var folderPath = await DesktopDialogs.PickFolderAsync(loc["SaveAllAttachments"]);
        if (folderPath is null)
        {
            return;
        }

        var saved = 0;
        string? firstFailed = null;
        foreach (var attachment in attachments)
        {
            try
            {
                var name = Path.GetFileName(attachment.FileName);
                var destination = GetUnusedAttachmentPath(folderPath, name);
                await WriteAttachmentAsync(message, attachment, destination, overwrite: false);
                await UpdateAttachmentSizeAsync(message, attachment, new FileInfo(destination).Length);
                saved++;
            }
            catch (Exception ex)
            {
                firstFailed ??= attachment.FileName;
                _logger.LogWarning(ex, "Could not save an attachment from message {MessageId}", message.Message.Id);
            }
        }

        StatusText = firstFailed is null
            ? loc.Format("AllAttachmentsSaved", saved, folderPath)
            : loc.Format("SomeAttachmentsSaveFailed", saved, attachments.Length, firstFailed);
    }

    private static string GetUnusedAttachmentPath(string directory, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var path = Path.Combine(directory, name);
        for (var suffix = 2; File.Exists(path) || Directory.Exists(path); suffix++)
        {
            path = Path.Combine(directory, $"{stem} ({suffix}){extension}");
        }

        return path;
    }

    private async Task<string> EnsureAttachmentCachedAsync(MessageListItem message, MailAttachment attachment)
    {
        if (attachment.LocalPath is { } cachedPath && File.Exists(cachedPath))
        {
            return cachedPath;
        }

        var directory = Path.Combine(AppPaths.AttachmentsDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Path.GetFileName(attachment.FileName));
        await WriteAttachmentAsync(message, attachment, path, overwrite: false);
        attachment.LocalPath = path;
        attachment.Size = new FileInfo(path).Length;
        RefreshAttachmentItems(attachment);
        await PersistAttachmentAsync(message, attachment);
        StatusText = LocalizationService.Instance["AttachmentDownloaded"];
        return path;
    }

    private void RefreshAttachmentItems(MailAttachment attachment)
    {
        foreach (var attachmentItem in Attachments.Where(candidate => ReferenceEquals(candidate.Attachment, attachment)))
        {
            attachmentItem.Refresh();
        }
    }

    private async Task UpdateAttachmentSizeAsync(MessageListItem message, MailAttachment attachment, long size)
    {
        if (attachment.Size == size)
        {
            return;
        }

        attachment.Size = size;
        RefreshAttachmentItems(attachment);
        await PersistAttachmentAsync(message, attachment);
    }

    private async Task PersistAttachmentAsync(MessageListItem message, MailAttachment attachment)
    {
        try
        {
            var body = _readingBody is { } reading && reading.MessageId == message.Message.Id
                ? reading
                : await _store.GetBodyAsync(message.Message.Id);
            if (body is null)
            {
                return;
            }

            var stored = body.Attachments.FirstOrDefault(candidate => ReferenceEquals(candidate, attachment))
                ?? body.Attachments.FirstOrDefault(candidate =>
                    string.Equals(candidate.PartSpecifier, attachment.PartSpecifier, StringComparison.Ordinal) &&
                    string.Equals(candidate.FileName, attachment.FileName, StringComparison.Ordinal) &&
                    string.Equals(candidate.ContentType, attachment.ContentType, StringComparison.OrdinalIgnoreCase));
            if (stored is null)
            {
                return;
            }

            stored.LocalPath = attachment.LocalPath;
            stored.Size = attachment.Size;
            await _store.SaveBodyAsync(body);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not cache attachment metadata for message {MessageId}", message.Message.Id);
        }
    }

    private Task WriteAttachmentAsync(
        MessageListItem message, MailAttachment attachment, string destination, bool overwrite)
    {
        return WriteDownloadAsync(destination, overwrite, async output =>
        {
            if (attachment.LocalPath is { } cachedPath && File.Exists(cachedPath))
            {
                await using var input = File.OpenRead(cachedPath);
                await input.CopyToAsync(output);
            }
            else
            {
                StatusText = LocalizationService.Instance["DownloadingAttachment"];
                await _mailService.DownloadAttachmentAsync(message.Account, message.Folder, message.Message,
                    attachment, output);
            }
        });
    }

    [RelayCommand]
    private async Task ExportMessageAsync()
    {
        if (ReadingMessage is not { } item)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        var fileName = BuildEmlFileName(item);
        var filePath = await DesktopDialogs.SaveFileAsync(loc["ExportMessage"],
            fileName, "eml", loc["EmlFileFilter"].Split('|')[0]);
        if (filePath is null)
        {
            return;
        }

        try
        {
            StatusText = loc["ExportingMessage"];
            await WriteDownloadAsync(filePath, overwrite: true,
                output => _mailService.DownloadMessageAsync(item.Account, item.Folder, item.Message, output));
            StatusText = loc.Format("MessageExported", filePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not export message {MessageId}", item.Message.Id);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
    }

    private static string BuildEmlFileName(MessageListItem item)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var subject = string.Concat(item.SubjectText.EnumerateRunes().Take(96)
            .Select(rune => rune.IsAscii && invalid.Contains((char)rune.Value) ? "_" : rune.ToString()))
            .Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(subject))
        {
            subject = "message";
        }

        return $"{item.Message.Date.LocalDateTime:yyyy-MM-dd} {subject}.eml";
    }

    private async Task WriteDownloadAsync(string destination, bool overwrite, Func<Stream, Task> write)
    {
        var temporaryPath = Path.Combine(Path.GetDirectoryName(destination)!, $".mail-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, bufferSize: 64 * 1024, FileOptions.Asynchronous))
            {
                await write(output);
            }

            File.Move(temporaryPath, destination, overwrite);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not remove temporary download file");
            }
        }
    }

    [RelayCommand]
    private async Task DeleteMessageAsync(MessageListItem? item)
    {
        item ??= ReadingMessage;
        if (item is null)
        {
            return;
        }

        var trash = _folders.Values.FirstOrDefault(
            f => f.AccountId == item.Account.Id && f.Role == FolderRole.Trash && f.Id != item.Folder.Id);

        await RemoveMessageAsync(item, () => _mailService.DeleteMessageAsync(item.Account, item.Folder, trash, item.Message));
    }

    private bool CanCreateFolder() => !IsSyncing && SelectedSidebarItem switch
    {
        { IsUnified: true } => _accounts.Values.Any(account => account.IsEnabled),
        { Account.IsEnabled: true } => true,
        _ => false,
    };

    private bool CanRenameFolder() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder.Role: FolderRole.Other };

    [RelayCommand(CanExecute = nameof(CanCreateFolder))]
    private async Task CreateFolderAsync()
    {
        if (!CanCreateFolder())
            return;

        var loc = LocalizationService.Instance;
        var account = SelectedSidebarItem?.Account;
        if (account is null)
        {
            var enabled = _accounts.Values.Where(candidate => candidate.IsEnabled).ToArray();
            account = enabled.Length == 1 ? enabled[0] : await MailChoiceWindow.SelectAsync(
                loc["SelectAccount"], loc["Select"], enabled, candidate => candidate.EmailAddress);
        }

        if (account is null || await FolderNameWindow.PromptAsync(loc["NewFolder"], loc["CreateFolder"]) is not { } name)
            return;

        await ChangeFolderAsync(() => _mailService.CreateFolderAsync(account, name), "FolderCreated", name);
    }

    [RelayCommand(CanExecute = nameof(CanRenameFolder))]
    private async Task RenameFolderAsync()
    {
        if (!CanRenameFolder() || SelectedSidebarItem is not { Folder: { } folder, Account: { } account })
            return;

        var loc = LocalizationService.Instance;
        if (await FolderNameWindow.PromptAsync(loc["RenameFolder"], loc["Rename"], folder.DisplayName) is not { } name
            || string.Equals(name, folder.DisplayName, StringComparison.Ordinal))
        {
            return;
        }

        await ChangeFolderAsync(async () =>
        {
            await _mailService.RenameFolderAsync(account, folder, name);
            return folder.Id;
        }, "FolderRenamed", name);
    }

    private bool CanDeleteFolder() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder.Role: FolderRole.Other };

    public bool IsSpecialFolderSelected =>
        SelectedSidebarItem?.Folder?.Role is FolderRole.Trash or FolderRole.Junk;

    public string EmptyFolderLabel => SelectedSidebarItem?.Folder?.Role switch
    {
        FolderRole.Trash => LocalizationService.Instance["EmptyTrash"],
        FolderRole.Junk => LocalizationService.Instance["EmptyJunk"],
        _ => string.Empty,
    };

    public bool IsFolderSelected => SelectedSidebarItem?.Folder is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteFolder))]
    private async Task DeleteFolderAsync()
    {
        if (!CanDeleteFolder() || SelectedSidebarItem is not { Account: { } account, Folder: { } folder })
            return;

        var loc = LocalizationService.Instance;
        var displayName = string.IsNullOrWhiteSpace(folder.DisplayName) ? folder.FullName : folder.DisplayName;
        if (!await _confirm(loc.Format("DeleteFolderConfirm", displayName), loc["DeleteFolder"]))
            return;

        IsSyncing = true;
        try
        {
            await _mailService.DeleteFolderAsync(account, folder);
            await _store.DeleteCachedFoldersAsync(account.Id, [folder.Id]);
            SearchText = string.Empty;
            _appliedSearch = null;
            await ReloadSidebarAsync(selectUnified: true);
            await LoadMessagesAsync();
            StatusText = loc["FolderDeleted"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete folder {Folder}", folder.FullName);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private bool CanMarkFolderRead() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder: not null };

    [RelayCommand(CanExecute = nameof(CanMarkFolderRead))]
    private async Task MarkFolderReadAsync()
    {
        if (!CanMarkFolderRead() || SelectedSidebarItem is not { Account: { } account, Folder: { } folder })
            return;

        IsSyncing = true;
        var loc = LocalizationService.Instance;
        try
        {
            await _mailService.MarkFolderReadAsync(account, folder);
            await _store.MarkFolderMessagesReadAsync(folder.Id);
            await ReloadSidebarAsync(selectUnified: false, selectFolderId: folder.Id);
            await LoadMessagesAsync(preserveSelection: true);
            StatusText = loc.Format("FolderMarkedRead", loc.GetFolderLabel(folder));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark folder {Folder} as read", folder.FullName);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private bool CanEmptyFolder() => !IsSyncing &&
        SelectedSidebarItem is { Account.IsEnabled: true, Folder.Role: FolderRole.Trash or FolderRole.Junk };

    [RelayCommand(CanExecute = nameof(CanEmptyFolder))]
    private async Task EmptyFolderAsync()
    {
        if (!CanEmptyFolder() || SelectedSidebarItem is not { Account: { } account, Folder: { } folder })
            return;

        var loc = LocalizationService.Instance;
        var isJunk = folder.Role == FolderRole.Junk;
        if (!await _confirm(
                loc[isJunk ? "EmptyJunkConfirm" : "EmptyTrashConfirm"],
                loc[isJunk ? "EmptyJunk" : "EmptyTrash"]))
        {
            return;
        }

        IsSyncing = true;
        try
        {
            await _mailService.EmptyFolderAsync(account, folder);
            await _store.DeleteMessagesForFolderAsync(folder.Id);
            await _store.RefreshFolderCountsAsync(folder.Id);
            await ReloadSidebarAsync(selectUnified: false, selectFolderId: folder.Id);
            await LoadMessagesAsync();
            StatusText = loc.Format("FolderEmptied", loc.GetFolderLabel(folder));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to empty folder {Folder}", folder.FullName);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private async Task ChangeFolderAsync(Func<Task<long>> change, string successKey, string name)
    {
        if (IsSyncing)
        {
            return;
        }

        IsSyncing = true;
        var loc = LocalizationService.Instance;
        try
        {
            var folderId = await change();
            SearchText = string.Empty;
            _appliedSearch = null;
            await ReloadSidebarAsync(selectUnified: false, selectFolderId: folderId);
            await LoadMessagesAsync();
            StatusText = loc.Format(successKey, name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update a mail folder");
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    [RelayCommand]
    private Task MoveMessageAsync() => ChooseFolderAsync(ReadingMessage);

    internal async Task ChooseFolderAsync(MessageListItem? item)
    {
        if (item is null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        var folders = _folders.Values
            .Where(folder => folder.AccountId == item.Account.Id && folder.Id != item.Folder.Id)
            .OrderBy(folder => folder.FullName)
            .ToArray();
        if (folders.Length == 0)
        {
            StatusText = loc["NoMoveFolders"];
            return;
        }

        var target = await MailChoiceWindow.SelectAsync(loc["MoveMessage"], loc["Move"], folders, folder => folder.FullName);
        if (target is not null)
        {
            await MoveToFolderAsync(item, target);
        }
    }

    private bool CanArchiveMessage() => ReadingMessage is { Folder.Role: not FolderRole.Archive };

    [RelayCommand(CanExecute = nameof(CanArchiveMessage))]
    private async Task ArchiveMessageAsync()
    {
        if (ReadingMessage is { } item && CanArchiveMessage())
        {
            await MoveToSpecialFolderAsync(item, FolderRole.Archive, "NoArchiveFolder");
        }
    }

    [RelayCommand]
    private async Task ToggleJunkAsync()
    {
        if (ReadingMessage is not { } item)
        {
            return;
        }

        if (item.Folder.Role == FolderRole.Junk)
        {
            await MoveToSpecialFolderAsync(item, FolderRole.Inbox, "NoInboxFolder");
        }
        else
        {
            await MoveToSpecialFolderAsync(item, FolderRole.Junk, "NoJunkFolder");
        }
    }

    internal async Task MoveToSpecialFolderAsync(MessageListItem item, FolderRole role, string missingFolderKey)
    {
        var target = _folders.Values.FirstOrDefault(folder =>
            folder.AccountId == item.Account.Id && folder.Id != item.Folder.Id && folder.Role == role);
        if (target is null)
        {
            StatusText = LocalizationService.Instance[missingFolderKey];
            return;
        }

        await MoveToFolderAsync(item, target);
    }

    internal async Task MoveToFolderAsync(MessageListItem item, MailFolder target)
    {
        if (!await RemoveMessageAsync(
            item, () => _mailService.MoveMessageAsync(item.Account, item.Folder, target, item.Message)))
        {
            return;
        }

        var loc = LocalizationService.Instance;
        try
        {
            await _mailService.SyncFolderAsync(item.Account, target);
            if (await _store.GetFolderAsync(target.Id) is { } refreshed)
            {
                _folders[target.Id] = refreshed;
                UpdateBadges();
            }

            var selection = SelectedSidebarItem;
            if (selection?.Folder?.Id == target.Id ||
                selection?.IsUnified == true && (target.Role == FolderRole.Inbox ||
                    GroupConversations && target.Role == FolderRole.Sent))
            {
                await LoadMessagesAsync(preserveSelection: true);
            }

            StatusText = loc.Format("MessageMoved", target.FullName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Moved a message but could not sync folder {Folder}", target.FullName);
            StatusText = loc.Format("MessageMovedSyncPending", target.FullName);
        }
    }

    private async Task<bool> RemoveMessageAsync(MessageListItem item, Func<Task> changeOnServer)
    {
        if (_disposed || !_movingOrDeletingMessages.Add(item.Message.Id))
        {
            return false;
        }

        try
        {
            var wasUnread = item.IsUnread;
            await changeOnServer();
            await _store.DeleteMessageAsync(item.Message.Id);

            var reloadConversation = GroupConversations && SelectedSidebarItem?.IsUnified == true;
            if (!reloadConversation)
            {
                if (SelectedMessage?.Message.Id == item.Message.Id)
                    SelectedMessage = null;

                if (Messages.FirstOrDefault(message => message.Message.Id == item.Message.Id) is { } visible)
                    Messages.Remove(visible);
                HasMessages = Messages.Count > 0;
            }

            if (_folders.TryGetValue(item.Message.FolderId, out var folder))
            {
                folder.TotalCount = Math.Max(0, folder.TotalCount - 1);
                if (wasUnread)
                {
                    folder.UnreadCount = Math.Max(0, folder.UnreadCount - 1);
                }
            }

            UpdateBadges();
            UpdateFolderSubtitle();
            if (reloadConversation)
                await LoadMessagesAsync(preserveSelection: true, removedMessageId: item.Message.Id);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove a message from its folder");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
            return false;
        }
        finally
        {
            _movingOrDeletingMessages.Remove(item.Message.Id);
        }
    }

    [RelayCommand]
    private async Task SearchSenderAsync()
    {
        if (ReadingMessage is not { CanSearchSender: true } item)
            return;

        var text = MessageSearch.Parse(SearchText).Text;
        SearchText = $"from:{item.Message.FromAddress} {text}".TrimEnd();
        _appliedSearch = SearchText;
        await LoadMessagesAsync(preserveSelection: true);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        _appliedSearch = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private async Task ClearSearchAsync()
    {
        SearchText = string.Empty;
        _appliedSearch = null;
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private Task OpenSettingsAsync() => ShowSettingsAsync(showUpdates: false);

    internal Task OpenUpdateSettingsAsync() => ShowSettingsAsync(showUpdates: true);

    private async Task ShowSettingsAsync(bool showUpdates)
    {
        SettingsAccount = SettingsAccounts.FirstOrDefault(account => account.Id == GetCurrentAccount()?.Id)
                          ?? SettingsAccounts.FirstOrDefault();
        await RefreshCacheSizeAsync();
        await new SettingsWindow(this, showUpdates).ShowDialog(App.MainWindow);
    }

    [RelayCommand]
    private async Task RefreshCacheAsync()
    {
        await RefreshCacheSizeAsync();
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        var loc = LocalizationService.Instance;
        if (!await _confirm(loc["ClearCacheConfirm"], loc["ClearCache"]))
            return;

        try
        {
            var before = await GetCacheSizeAsync();
            await _store.ClearCachedBodiesAsync();
            CacheStorage.ClearFileCache(AppPaths.DataDirectory);
            var after = await GetCacheSizeAsync();
            foreach (var attachment in Attachments)
                attachment.Refresh();
            CacheSizeText = FormatCacheSize(after);
            StatusText = loc.Format("CacheCleared", FileSizeFormatter.Format(Math.Max(0, before - after)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clear the local cache");
            StatusText = loc.Format("CacheClearFailed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task OpenLogsFolderAsync()
    {
        if (await DesktopDialogs.OpenFolderAsync(AppPaths.LogsDirectory))
            return;

        StatusText = LocalizationService.Instance.Format("LogsOpenFailed", AppPaths.LogsDirectory);
    }

    private async Task<long> GetCacheSizeAsync()
    {
        var fileSize = await Task.Run(() => CacheStorage.GetFileCacheSize(AppPaths.DataDirectory));
        long bodySize = 0;
        try
        {
            bodySize = await _store.GetCachedBodySizeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not measure cached message bodies");
        }

        return fileSize + bodySize;
    }

    private async Task RefreshCacheSizeAsync()
    {
        try
        {
            CacheSizeText = FormatCacheSize(await GetCacheSizeAsync());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not measure the local cache size");
        }
    }

    private static string FormatCacheSize(long bytes) =>
        LocalizationService.Instance.Format("CacheUsage", FileSizeFormatter.Format(bytes));

    partial void OnSettingsThemeChanged(string value)
    {
        if (value is not ("System" or "Light" or "Dark"))
        {
            return;
        }

        AppSettings.Current.Theme = value;
        AppSettings.Save();
        ThemeService.Apply(value);
        IsDarkTheme = ThemeService.IsDark;
        RenderReadingBody();
    }

    partial void OnSettingsLanguageChanged(string value)
    {
        if (value is "ru" or "en")
        {
            LocalizationService.Instance.SetLanguage(value);
        }
    }

    [RelayCommand]
    private async Task ComposeAsync()
    {
        ReportComposeOutcome(await _composeService.ShowComposeAsync(GetCurrentAccount(), string.Empty, string.Empty, string.Empty));
    }

    [RelayCommand]
    private async Task OpenDraftsAsync()
    {
        var loc = LocalizationService.Instance;
        try
        {
            var drafts = await _store.GetDraftsAsync();
            if (drafts.Count == 0)
            {
                StatusText = loc["NoLocalDrafts"];
                return;
            }

            var draft = await MailChoiceWindow.SelectAsync(loc["LocalDrafts"], loc["OpenDraft"], drafts,
                value => $"{value.UpdatedAt.ToLocalTime():g}   {(string.IsNullOrWhiteSpace(value.Subject) ? loc["NoSubject"] : value.Subject)}");
            if (draft is null)
            {
                return;
            }

            var account = await _store.GetAccountAsync(draft.AccountId);
            if (account is not null)
            {
                ReportComposeOutcome(await _composeService.ShowComposeAsync(account, string.Empty, string.Empty, string.Empty, draft: draft));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open local drafts");
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private Task ReplyAsync() => OpenReplyAsync(replyAll: false);

    [RelayCommand]
    private Task ReplyAllAsync() => OpenReplyAsync(replyAll: true);

    private async Task OpenReplyAsync(bool replyAll)
    {
        var item = ReadingMessage;
        if (item is null)
        {
            return;
        }

        var quoted = string.Empty;
        MailReplyInfo? replyInfo = null;
        try
        {
            var body = await GetMessageBodyAsync(item);
            quoted = string.IsNullOrWhiteSpace(body.Text) ? StripHtml(body.Html) : body.Text;
            replyInfo = body.ReplyInfo;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load the original message body for a reply");
        }

        if (replyInfo is null && ReferenceEquals(ReadingMessage, item))
        {
            try
            {
                replyInfo = await _mailService.GetReplyInfoAsync(item.Account, item.Folder, item.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not load original reply headers");
                if (replyAll)
                {
                    StatusText = LocalizationService.Instance["ReplyAllLoadError"];
                    return;
                }
            }
        }

        var to = replyAll
            ? replyInfo?.ReplyAllTo ?? string.Empty
            : string.IsNullOrWhiteSpace(replyInfo?.ReplyTo) ? item.Message.FromAddress : replyInfo.ReplyTo;
        var cc = replyAll ? replyInfo?.ReplyAllCc ?? string.Empty : string.Empty;
        var thread = replyInfo?.Thread
            ?? (item.Message.MessageId is { Length: > 0 } messageId ? new MailReplyThread(messageId, []) : null);

        var subject = item.Message.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
            ? item.Message.Subject
            : $"Re: {item.Message.Subject}";

        var quoteHeader = LocalizationService.Instance.Format(
            "QuoteHeader",
            $"{item.FullDateText}, {item.FromLine}");
        var bodyText = $"\n\n{quoteHeader}\n{quoted}";

        if (ReferenceEquals(ReadingMessage, item))
        {
            ReportComposeOutcome(await _composeService.ShowComposeAsync(item.Account, to, subject, bodyText, cc: cc, replyThread: thread));
        }
    }

    [RelayCommand]
    private async Task ForwardAsync()
    {
        var item = ReadingMessage;
        if (item is null)
        {
            return;
        }

        MessageBody body;
        try
        {
            body = await GetMessageBodyAsync(item);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load the message for forwarding");
            StatusText = LocalizationService.Instance["MessageLoadError"];
            return;
        }

        if (!ReferenceEquals(ReadingMessage, item))
        {
            return;
        }

        var paths = new List<string>();
        foreach (var attachment in body.Attachments.Where(attachment => !attachment.IsInline))
        {
            try
            {
                paths.Add(await EnsureAttachmentCachedAsync(item, attachment));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not prepare an attachment for forwarding message {MessageId}", item.Message.Id);
                StatusText = LocalizationService.Instance.Format("ForwardAttachmentUnavailable", attachment.FileName);
                return;
            }

            if (!ReferenceEquals(ReadingMessage, item))
            {
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(body.Html) &&
            body.Html.Contains("cid:", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var attachment in body.Attachments.Where(attachment => attachment.IsInline))
            {
                if (attachment.LocalPath is { } cached && File.Exists(cached))
                {
                    continue;
                }

                try
                {
                    await EnsureAttachmentCachedAsync(item, attachment);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not cache inline image {Attachment} for forwarding",
                        attachment.FileName);
                }

                if (!ReferenceEquals(ReadingMessage, item))
                {
                    return;
                }
            }
        }

        var subject = ForwardSubject(item.Message.Subject);
        var header = LocalizationService.Instance.Format(
            "ForwardHeader", item.FromLine, item.FullDateText, item.Message.Subject);
        var originalText = string.IsNullOrWhiteSpace(body.Text) ? StripHtml(body.Html) : body.Text;
        var html = ForwardHtml.Build(header, body);

        ReportComposeOutcome(await _composeService.ShowComposeAsync(item.Account, string.Empty, subject,
            $"\n\n{header}\n\n{originalText}", paths, htmlBody: html));
    }

    private static string ForwardSubject(string subject) =>
        subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) ||
        subject.StartsWith("Fw:", StringComparison.OrdinalIgnoreCase)
            ? subject
            : $"Fwd: {subject}";

    [RelayCommand]
    private async Task ForwardAsAttachmentAsync()
    {
        var item = ReadingMessage;
        if (item is null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        var directory = Path.Combine(AppPaths.AttachmentsDirectory, Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, BuildEmlFileName(item));
        try
        {
            StatusText = loc["ExportingMessage"];
            Directory.CreateDirectory(directory);
            await WriteDownloadAsync(path, overwrite: false,
                output => _mailService.DownloadMessageAsync(item.Account, item.Folder, item.Message, output));
            if (!ReferenceEquals(ReadingMessage, item))
            {
                return;
            }

            var subject = ForwardSubject(item.Message.Subject);
            StatusText = string.Empty;
            try
            {
                ReportComposeOutcome(await _composeService.ShowComposeAsync(item.Account, string.Empty, subject,
                    string.Empty, [path]));
            }
            finally
            {
                TryDeleteAttachmentDirectory(directory);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not forward message {MessageId} as an attachment", item.Message.Id);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
            TryDeleteAttachmentDirectory(directory);
        }
    }

    private void TryDeleteAttachmentDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not remove temporary message attachment {Directory}", directory);
        }
    }

    [RelayCommand]
    private async Task ShowMessageSourceAsync()
    {
        var item = ReadingMessage;
        if (item is null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        try
        {
            StatusText = loc["LoadingMessageSource"];
            using var buffer = new MemoryStream();
            await _mailService.DownloadMessageAsync(item.Account, item.Folder, item.Message, buffer);
            if (!ReferenceEquals(ReadingMessage, item))
            {
                return;
            }

            var parsed = MessageSourceText.Parse(buffer.ToArray());
            StatusText = string.Empty;
            await _messageViewer.ShowMessageSourceAsync(loc["MessageSource"], parsed.Headers, parsed.Source);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the source for message {MessageId}", item.Message.Id);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
    }

    private bool CanPrintMessage() => ReadingMessage is not null && !IsLoadingMessage;

    [RelayCommand(CanExecute = nameof(CanPrintMessage))]
    private void PrintMessage() => PrintRequested?.Invoke(this, EventArgs.Empty);

    private void ReportComposeOutcome(ComposeOutcome outcome)
    {
        var loc = LocalizationService.Instance;
        StatusText = outcome switch
        {
            ComposeOutcome.Sent => loc["MessageSent"],
            ComposeOutcome.SentWithoutCopy => loc["MessageSentWithoutCopy"],
            ComposeOutcome.Queued => loc["MessageQueued"],
            _ => StatusText,
        };
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            Dispatcher.UIThread.Post(() => _ = RetryOutboxAsync());
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => _ = RetryOutboxAsync());

    private async Task RetryOutboxIfDueAsync()
    {
        if (_disposed || _mailSender is null || DateTimeOffset.UtcNow < _nextOutboxRetry)
        {
            return;
        }

        await RetryOutboxAsync();
    }

    public async Task<int> RetryOutboxAsync()
    {
        if (_disposed || _mailSender is null)
        {
            return 0;
        }

        _nextOutboxRetry = DateTimeOffset.UtcNow.AddMinutes(1);
        await _outboxGate.WaitAsync();
        var sent = 0;
        try
        {
            if (_disposed || _mailSender is null)
            {
                return 0;
            }

            var loc = LocalizationService.Instance;
            foreach (var item in await _store.GetOutboxAsync())
            {
                if (_disposed)
                {
                    break;
                }

                try
                {
                    var account = await _store.GetAccountAsync(item.AccountId)
                        ?? throw new InvalidOperationException(loc["OutboxAccountMissing"]);
                    foreach (var path in item.AttachmentPaths)
                    {
                        if (!File.Exists(path))
                        {
                            throw new FileNotFoundException(
                                loc.Format("OutboxAttachmentMissing", Path.GetFileName(path)), path);
                        }
                    }

                    await _mailSender.SendAsync(account, item.To, item.Subject, item.Body, item.AttachmentPaths,
                        cc: item.Cc, bcc: item.Bcc, replyThread: item.ReplyThread, htmlBody: item.HtmlBody);
                    await _store.DeleteOutboxItemAsync(item.Id);
                    if (item.DraftId is { } draftId)
                    {
                        try
                        {
                            // Keep a draft that was edited after this message was queued.
                            var draft = (await _store.GetDraftsAsync())
                                .FirstOrDefault(candidate => candidate.Id == draftId);
                            if (draft is not null && draft.UpdatedAt <= item.QueuedAt)
                            {
                                await _store.DeleteDraftAsync(draftId);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Sent queued message {OutboxId} but could not remove draft {DraftId}",
                                item.Id, draftId);
                        }
                    }

                    try
                    {
                        var recipients = RecipientAddress.ParseList(item.To).Contacts
                            .Concat(RecipientAddress.ParseList(item.Cc).Contacts)
                            .Concat(RecipientAddress.ParseList(item.Bcc).Contacts)
                            .GroupBy(contact => contact.Address, StringComparer.OrdinalIgnoreCase)
                            .Select(group => group.First())
                            .ToArray();
                        if (recipients.Length > 0)
                        {
                            await _store.RecordSentRecipientsAsync(recipients);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Sent queued message {OutboxId} but could not update recipient history",
                            item.Id);
                    }

                    sent++;
                    var subject = string.IsNullOrWhiteSpace(item.Subject) ? loc["NoSubject"] : item.Subject;
                    StatusText = loc.Format("OutboxSent", subject);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send queued message {OutboxId}", item.Id);
                    try
                    {
                        await _store.SaveOutboxItemAsync(item with
                        {
                            AttemptCount = item.AttemptCount + 1,
                            LastAttemptAt = DateTimeOffset.UtcNow,
                            LastError = ex.Message,
                        });
                    }
                    catch (Exception saveEx)
                    {
                        _logger.LogWarning(saveEx, "Could not update failed queued message {OutboxId}", item.Id);
                    }

                    StatusText = $"{loc["OutboxSendFailed"]}: {ex.Message}";
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not process the outgoing queue");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            _outboxGate.Release();
        }

        return sent;
    }

    partial void OnSelectedSidebarItemChanged(SidebarItem? value)
    {
        OnPropertyChanged(nameof(IsSpecialFolderSelected));
        OnPropertyChanged(nameof(EmptyFolderLabel));
        OnPropertyChanged(nameof(IsFolderSelected));
        if (_suppressSelection || value is not { IsSelectable: true })
        {
            return;
        }

        _ = LoadMessagesAsync();
    }

    partial void OnSelectedMessageChanged(MessageListItem? oldValue, MessageListItem? newValue)
    {
        if (_suppressMessageSelection)
        {
            return;
        }

        SetReadingSelection(newValue, newValue);

        if (oldValue is not null)
        {
            // Defer removal until the list finishes changing the list selection.
            _ = Dispatcher.UIThread.InvokeAsync(() => RemoveReadMessageFromUnreadList(oldValue));
        }
    }

    private void SetReadingSelection(MessageListItem? row, MessageListItem? message)
    {
        var members = row?.Conversation ?? [];
        // Ignore selection events while the picker switches to another conversation.
        _suppressMessageSelection = true;
        ConversationMessages = members;
        HasConversation = members.Count > 1;
        _suppressMessageSelection = false;

        if (ReferenceEquals(ReadingMessage, message))
        {
            if (message is null)
                ResetReadingPane();
            return;
        }

        ReadingMessage = message;
    }

    internal void SelectConversationMessage(MessageListItem message)
    {
        if (!_suppressMessageSelection && ConversationMessages.Contains(message))
            ReadingMessage = message;
    }

    [RelayCommand]
    private async Task MarkConversationReadAsync()
    {
        var conversation = ConversationMessages;
        if (conversation.Count < 2)
            return;

        foreach (var member in conversation.Where(member => member.IsUnread))
            await SetReadStateAsync(member, isRead: true);

        if (ActiveMessageFilter == MessageFilter.Unread && ReferenceEquals(conversation, ConversationMessages))
            await LoadMessagesAsync(preserveSelection: true);
    }

    private int ConversationMessageIndex
    {
        get
        {
            for (var index = 0; index < ConversationMessages.Count; index++)
            {
                if (ReferenceEquals(ConversationMessages[index], ReadingMessage))
                    return index;
            }

            return -1;
        }
    }

    private bool CanReadOlderMessage()
    {
        var index = ConversationMessageIndex;
        return index >= 0 && index < ConversationMessages.Count - 1;
    }

    private bool CanReadNewerMessage() => ConversationMessageIndex > 0;

    [RelayCommand(CanExecute = nameof(CanReadOlderMessage))]
    private void ReadOlderMessage()
    {
        var index = ConversationMessageIndex;
        if (index >= 0 && index < ConversationMessages.Count - 1)
            SelectConversationMessage(ConversationMessages[index + 1]);
    }

    [RelayCommand(CanExecute = nameof(CanReadNewerMessage))]
    private void ReadNewerMessage()
    {
        var index = ConversationMessageIndex;
        if (index > 0)
            SelectConversationMessage(ConversationMessages[index - 1]);
    }

    partial void OnReadingMessageChanged(MessageListItem? value)
    {
        if (_suppressMessageSelection)
            return;

        ResetReadingPane();
        if (value is not null)
        {
            HasSelectedMessage = true;
            _ = OpenMessageAsync(value);
        }
    }

    private void ResetReadingPane()
    {
        CancelRemoteImageLoad();
        _readingBody = null;
        _remoteImageSources.Clear();
        _remoteImageData.Clear();
        HasRemoteImages = false;
        RemoteImagesLoaded = false;
        RemoteImageSenderTrusted = false;
        RemoteImageStatus = string.Empty;

        HasSelectedMessage = false;
        IsLoadingMessage = false;
        MessageHtml = string.Empty;
        ClearAttachments();
    }

    [RelayCommand]
    private void ToggleAccountFolders(SidebarItem? header)
    {
        if (header is not { Kind: SidebarItemKind.Account, Account: { } account })
        {
            return;
        }

        var collapsed = AppSettings.Current.CollapsedAccountIds;
        var isExpanded = collapsed.Remove(account.Id);
        if (!isExpanded)
        {
            collapsed.Add(account.Id);
            if (SelectedSidebarItem?.Folder?.AccountId == account.Id)
            {
                SelectedSidebarItem = SidebarItems.First(item => item.IsUnified);
            }
        }

        header.IsExpanded = isExpanded;
        foreach (var item in SidebarItems.Where(item => item.Folder?.AccountId == account.Id))
        {
            item.IsVisible = isExpanded;
        }

        AppSettings.Save();
    }

    private async Task ReloadSidebarAsync(
        bool selectUnified,
        long? selectFolderId = null,
        Guid? selectAccountId = null)
    {
        var accounts = await _store.GetAccountsAsync();
        _accounts.Clear();
        _folders.Clear();

        var built = new List<SidebarItem>();
        var unreadByAccount = new Dictionary<Guid, int>();
        var loaded = new List<(MailAccount Account, List<MailFolder> Folders)>();

        foreach (var account in accounts)
        {
            _accounts[account.Id] = account;
            var folders = await _store.GetFoldersAsync(account.Id);
            foreach (var folder in folders)
            {
                _folders[folder.Id] = folder;
            }

            loaded.Add((account, folders.ToList()));
            unreadByAccount[account.Id] = folders.Where(f => f.Role == FolderRole.Inbox).Sum(f => f.UnreadCount);
        }

        UnreadInboxCount = accounts.Where(account => account.IsEnabled).Sum(account => unreadByAccount[account.Id]);
        built.Add(SidebarItem.CreateUnified(UnreadInboxCount));

        foreach (var (account, folders) in loaded)
        {
            var isExpanded = !AppSettings.Current.CollapsedAccountIds.Contains(account.Id);
            var header = SidebarItem.CreateAccount(account, unreadByAccount[account.Id]);
            header.IsExpanded = isExpanded;
            built.Add(header);
            foreach (var folder in folders)
            {
                var item = SidebarItem.CreateFolder(account, folder);
                item.IsVisible = isExpanded;
                built.Add(item);
            }
        }

        _suppressSelection = true;
        SidebarItems.Clear();
        foreach (var item in built)
        {
            SidebarItems.Add(item);
        }

        SidebarItem? target = null;
        if (selectAccountId is { } accountId)
        {
            target = built.FirstOrDefault(i => i.IsVisible && i.Folder?.AccountId == accountId && i.Folder.Role == FolderRole.Inbox);
        }
        else if (selectFolderId is { } folderId)
        {
            target = built.FirstOrDefault(i => i.IsVisible && i.Folder?.Id == folderId);
        }
        else if (selectUnified)
        {
            target = built.FirstOrDefault(i => i.IsUnified);
        }

        target ??= built.FirstOrDefault(i => i.IsUnified) ?? built.FirstOrDefault(i => i.IsSelectable);
        SelectedSidebarItem = target;
        _suppressSelection = false;

        HasAccounts = accounts.Count > 0;
        ShowWelcome = !HasAccounts;
        var settingsAccountId = SettingsAccount?.Id ?? selectAccountId;
        SettingsAccounts = accounts;
        SettingsAccount = accounts.FirstOrDefault(account => account.Id == settingsAccountId) ?? accounts.FirstOrDefault();
    }

    private async Task LoadMessagesAsync(bool preserveSelection = false, long? removedMessageId = null)
    {
        var item = SelectedSidebarItem;
        if (item is not { IsSelectable: true })
        {
            return;
        }

        _loadCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var cancellationToken = cancellation.Token;

        try
        {
            var search = _appliedSearch;
            var filter = ActiveMessageFilter;
            var sort = MessageSort;
            var group = GroupConversations && item.IsUnified;
            var comparer = StringComparer.Create(LocalizationService.Instance.Culture, ignoreCase: true);
            // SQLite reads synchronously. Keep large folders off the dispatcher.
            var messages = await Task.Run(async () =>
            {
                IEnumerable<MessageListItem> rows = [];
                if (item.IsUnified)
                {
                    if (group)
                    {
                        var matches = search is null && filter == MessageFilter.All
                            ? null
                            : await _store.GetUnifiedInboxAsync(search, cancellationToken, filter, includeSent: search is not null);
                        // A broad result is cheaper to group in one pass than to expand recursively.
                        var seeds = matches is { Count: <= 5000 } ? matches.Select(row => row.Message.Id).ToArray() : null;
                        var context = await _store.GetUnifiedInboxAsync(null, cancellationToken,
                            includeSent: true, conversationSeeds: seeds);
                        rows = MessageConversations.Group(context, matches, cancellationToken);
                    }
                    else
                    {
                        var unified = await _store.GetUnifiedInboxAsync(search, cancellationToken, filter);
                        rows = unified.Select(u => new MessageListItem(u.Message, u.Account, u.Folder, isUnified: true));
                    }
                }
                else if (item.Folder is { } folder && item.Account is { } account)
                {
                    var summaries = await _store.GetMessagesAsync(folder.Id, search, cancellationToken, filter);
                    rows = summaries.Select(m => new MessageListItem(m, account, folder, isUnified: false));
                }

                var ordered = sort switch
                {
                    MessageSortOrder.OldestFirst => rows.OrderBy(row => row.Message.Date).ThenBy(row => row.Message.Id),
                    MessageSortOrder.SenderAscending => rows.OrderBy(row => row.SenderText, comparer),
                    MessageSortOrder.SenderDescending => rows.OrderByDescending(row => row.SenderText, comparer),
                    MessageSortOrder.SubjectAscending => rows.OrderBy(row => row.SubjectText, comparer),
                    MessageSortOrder.SubjectDescending => rows.OrderByDescending(row => row.SubjectText, comparer),
                    _ => rows.OrderByDescending(row => row.Message.Date).ThenByDescending(row => row.Message.Id),
                };
                if (sort is not (MessageSortOrder.NewestFirst or MessageSortOrder.OldestFirst))
                    ordered = ordered.ThenByDescending(row => row.Message.Date).ThenByDescending(row => row.Message.Id);

                return new ObservableCollection<MessageListItem>(ordered);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            FolderTitle = item.IsUnified ? LocalizationService.Instance["UnifiedInbox"] : item.Title;
            var previous = preserveSelection ? ReadingMessage : null;
            var readingId = previous?.Message.Id;
            var selection = previous is null ? null : messages.FirstOrDefault(row => row.ContainsMessage(previous.Message.Id));
            var removedIndex = removedMessageId is not null && readingId == removedMessageId
                ? ConversationMessageIndex : -1;
            if (selection is null && removedIndex >= 0)
            {
                var neighbors = ConversationMessages.Skip(removedIndex + 1).Concat(ConversationMessages.Take(removedIndex).Reverse());
                foreach (var neighbor in neighbors)
                {
                    selection = messages.FirstOrDefault(row => row.ContainsMessage(neighbor.Message.Id));
                    if (selection is not null)
                    {
                        readingId = neighbor.Message.Id;
                        break;
                    }
                }
            }

            if (preserveSelection && selection is null && SelectedMessage is { } oldRow)
                selection = messages.FirstOrDefault(row => row.ContainsMessage(oldRow.Message.Id));

            if (selection is not null && selection.Conversation.Count == 0 &&
                previous is { Conversation.Count: 0 } && previous.Message.Id == selection.Message.Id)
            {
                previous.RefreshFrom(selection);
                messages[messages.IndexOf(selection)] = previous;
                selection = previous;
            }

            _suppressMessageSelection = true;
            SelectedMessage = null;
            if (IsSelecting)
                EndSelection();
            Messages = messages;
            SelectedMessage = selection;
            _suppressMessageSelection = false;

            var reading = selection?.Conversation.FirstOrDefault(member => member.Message.Id == readingId)
                ?? selection;
            SetReadingSelection(selection, reading);
            HasMessages = Messages.Count > 0;
            IsMessageListFiltered = search is not null || filter != MessageFilter.All;
            UpdateFolderSubtitle();
        }
        catch (OperationCanceledException)
        {
            // A newer view was requested.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load messages");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _loadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private async Task<MessageBody> GetMessageBodyAsync(MessageListItem item)
    {
        var body = await _store.GetBodyAsync(item.Message.Id);
        var needsInlineImages = body is { InlineImagesLoaded: false, Html: { } html } &&
                                html.Contains("cid:", StringComparison.OrdinalIgnoreCase);
        var needsAttachmentRefresh = body is not null && item.Message.HasAttachments && !body.AttachmentsLoaded;
        var needsContentRefresh = body is null || body.ContentVersion < MessageBody.CurrentContentVersion;
        if (needsContentRefresh || needsAttachmentRefresh || needsInlineImages)
        {
            try
            {
                var refreshed = await _mailService.FetchBodyAsync(item.Account, item.Folder, item.Message);
                await _store.SaveBodyAsync(refreshed);
                if (refreshed.AttachmentsLoaded)
                {
                    item.Message.HasAttachments = refreshed.Attachments.Any(attachment => !attachment.IsInline);
                }
                ScheduleIndexUpdate();
                return refreshed;
            }
            catch (Exception ex) when (body is not null)
            {
                _logger.LogDebug(ex, "Could not refresh cached content for message {MessageId}", item.Message.Id);
            }
        }

        return body!;
    }

    private async Task OpenMessageAsync(MessageListItem item)
    {
        IsLoadingMessage = true;

        try
        {
            var body = await GetMessageBodyAsync(item);

            if (!ReferenceEquals(ReadingMessage, item))
            {
                return;
            }

            UpdateAttachments(body.Attachments);
            _readingBody = body;
            MessageHtml = MessageHtmlRenderer.Render(body, IsDarkTheme, remoteSources: _remoteImageSources);
            HasRemoteImages = _remoteImageSources.Count > 0;
            RemoteImageStatus = LocalizationService.Instance["RemoteImagesBlocked"];
            RemoteImageSenderTrusted = AppSettings.Current.RemoteImageSenders.Contains(item.Message.FromAddress.Trim());
            HasSelectedMessage = true;
            if (HasRemoteImages && RemoteImageSenderTrusted)
            {
                _ = ShowRemoteImagesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open a message");

            if (ReferenceEquals(ReadingMessage, item))
            {
                ClearAttachments();
                MessageHtml = MessageHtmlRenderer.RenderError(
                    $"{LocalizationService.Instance["MessageLoadError"]}\n\n{ex.Message}",
                    IsDarkTheme);
                HasSelectedMessage = true;
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(ReadingMessage, item))
            {
                IsLoadingMessage = false;
            }
        }

        // Updating the server flag may take longer than opening a cached message.
        if (item.IsUnread && ReferenceEquals(ReadingMessage, item))
            await SetReadStateAsync(item, true);
    }

    private async Task SetReadStateAsync(MessageListItem item, bool isRead)
    {
        if (item.Message.IsRead == isRead || !_updatingReadState.Add(item.Message.Id))
        {
            return;
        }

        try
        {
            var unreadCount = await _store.SetMessageReadAsync(item.Message.Id, isRead);
            if (unreadCount is null)
            {
                return;
            }

            item.SetRead(isRead);
            RemoveReadMessageFromUnreadList(item);
            if (_folders.TryGetValue(item.Message.FolderId, out var folder))
            {
                folder.UnreadCount = unreadCount.Value;
            }

            UpdateBadges();
            await _mailService.SetReadAsync(item.Account, item.Folder, item.Message, isRead);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update the read state for message {MessageId}", item.Message.Id);
            StatusText = LocalizationService.Instance["ReadStateUpdateError"];
        }
        finally
        {
            _updatingReadState.Remove(item.Message.Id);
        }
    }

    private void RemoveReadMessageFromUnreadList(MessageListItem item)
    {
        if (ActiveMessageFilter == MessageFilter.Unread && !item.HasUnreadMatch &&
            !ReferenceEquals(SelectedMessage, item) && Messages.Remove(item))
        {
            HasMessages = Messages.Count > 0;
            UpdateFolderSubtitle();
        }
    }

    private void ConfigureMailChecking(MailAccount account)
    {
        StopMailChecking(account.Id);
        if (_disposed || !account.IsEnabled)
            return;

        ScheduleNextMailCheck(account);
        if (!account.UseImapIdle)
            return;

        var cancellation = new CancellationTokenSource();
        _idleWatchers.Add(account.Id, cancellation);
        _ = Task.Run(() => MonitorInboxAsync(account, cancellation));
    }

    private void StopMailChecking(Guid accountId)
    {
        _nextMailChecks.Remove(accountId);
        _idleMailPending.Remove(accountId);
        if (_idleWatchers.Remove(accountId, out var cancellation))
            cancellation.Cancel();
    }

    private void ScheduleNextMailCheck(MailAccount account)
    {
        if (account.IsEnabled && account.CheckMailPeriodically)
            _nextMailChecks[account.Id] = DateTimeOffset.UtcNow.AddMinutes(account.CheckMailIntervalMinutes);
        else
            _nextMailChecks.Remove(account.Id);
    }

    private async Task MonitorInboxAsync(MailAccount account, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            var catchUp = account.CheckMailOnStartup;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _mailService.WatchInboxAsync(account, reconcileInbox =>
                        Dispatcher.UIThread.Post(async () =>
                        {
                            if (!token.IsCancellationRequested && !_disposed)
                            {
                                _idleMailPending[account.Id] = reconcileInbox ||
                                    _idleMailPending.GetValueOrDefault(account.Id);
                                await SyncDueAccountsAsync();
                            }
                        }), catchUp, token);
                    return;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "IMAP IDLE disconnected for account {AccountId}", account.Id);
                }

                catchUp = true;
                await Task.Delay(TimeSpan.FromMinutes(1), token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // The account was edited, removed, or the application closed.
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_idleWatchers.TryGetValue(account.Id, out var current) && ReferenceEquals(current, cancellation))
                    _idleWatchers.Remove(account.Id);
                cancellation.Dispose();
            });
        }
    }

    private Task SyncDueAccountsAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var due = _accounts.Values.Where(account => account.IsEnabled &&
            (_idleMailPending.ContainsKey(account.Id) ||
             _nextMailChecks.TryGetValue(account.Id, out var nextCheck) && nextCheck <= now)).ToArray();
        return SyncAllAsync(accounts: due);
    }

    private async Task SyncAllAsync(bool forceFullSync = false, IReadOnlyList<MailAccount>? accounts = null)
    {
        if (_disposed || IsSyncing)
            return;

        accounts ??= _accounts.Values.Where(account => account.IsEnabled).ToArray();
        if (accounts.Count == 0)
            return;

        IsSyncing = true;

        try
        {
            var errors = new List<string>();
            var newUnreadCount = 0;

            foreach (var account in accounts)
            {
                _idleMailPending.Remove(account.Id, out var reconcileInbox);
                StatusText = $"{LocalizationService.Instance["Syncing"]} {account.EmailAddress}";

                try
                {
                    if (account.MicrosoftClientId is null && await _credentials.GetPasswordAsync(account.Id) is null)
                    {
                        continue;
                    }

                    var progress = new Progress<SyncProgress>(UpdateSyncStatus);

                    var result = await _mailService.SyncAccountAsync(account, progress, forceFullSync: forceFullSync, reconcileInbox: reconcileInbox);
                    newUnreadCount += result.NewUnreadCount;
                    if (result.FailedFolders.Count > 0)
                    {
                        errors.Add($"{account.EmailAddress}: {string.Join(", ", result.FailedFolders)}");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to sync {Account}", account.EmailAddress);
                    errors.Add($"{account.EmailAddress}: {ex.Message}");
                }
                finally
                {
                    if (!_disposed && _accounts.TryGetValue(account.Id, out var currentAccount))
                        ScheduleNextMailCheck(currentAccount);
                }
            }

            if (newUnreadCount > 0)
            {
                NewMailReceived?.Invoke(this, newUnreadCount);
            }

            var current = SelectedSidebarItem;
            await ReloadSidebarAsync(current?.IsUnified == true, current?.Folder?.Id);
            await LoadMessagesAsync(preserveSelection: true);

            StatusText = errors.Count == 0
                ? $"{LocalizationService.Instance["SyncDone"]} {DateTime.Now:HH:mm}"
                : $"{LocalizationService.Instance["SyncFailed"]}: {string.Join("; ", errors)}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh the mailbox after synchronization");
            StatusText = $"{LocalizationService.Instance["SyncFailed"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    private void UpdateSyncStatus(SyncProgress progress)
    {
        if (!IsSyncing || string.IsNullOrEmpty(progress.FolderName))
            return;

        var loc = LocalizationService.Instance;
        StatusText = progress.MessagesTotal > 0
            ? loc.Format(progress.CheckingFlags ? "SyncCheckingFlags" : "SyncDownloadingMessages",
                progress.FolderName, progress.MessagesDone, progress.MessagesTotal)
            : $"{loc["Syncing"]} {progress.FolderName}";
    }

    private async Task SyncSingleAccountAsync(MailAccount account)
    {
        if (IsSyncing || !account.IsEnabled)
        {
            return;
        }

        IsSyncing = true;

        try
        {
            StatusText = $"{LocalizationService.Instance["Syncing"]} {account.EmailAddress}";
            var progress = new Progress<SyncProgress>(UpdateSyncStatus);
            var result = await _mailService.SyncAccountAsync(account, progress);
            if (result.NewUnreadCount > 0)
            {
                NewMailReceived?.Invoke(this, result.NewUnreadCount);
            }
            var loc = LocalizationService.Instance;
            StatusText = result.FailedFolders.Count == 0
                ? $"{loc["SyncDone"]} {DateTime.Now:HH:mm}"
                : $"{loc["SyncFailed"]}: {string.Join(", ", result.FailedFolders)}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sync {Account}", account.EmailAddress);
            StatusText = $"{LocalizationService.Instance["SyncFailed"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
            ScheduleIndexUpdate();
        }
    }

    [RelayCommand]
    private async Task ShowRemoteImagesAsync()
    {
        if (!HasRemoteImages || IsLoadingRemoteImages || RemoteImagesLoaded)
        {
            return;
        }

        var sources = _remoteImageSources.Where(source => !_remoteImageData.ContainsKey(source)).ToArray();
        using var cancellation = new CancellationTokenSource();
        _remoteImageCancellation = cancellation;
        IsLoadingRemoteImages = true;
        RemoteImageStatus = LocalizationService.Instance["RemoteImagesLoading"];
        try
        {
            var images = await RemoteMessageImages.LoadAsync(sources, cancellation.Token);
            if (!ReferenceEquals(_remoteImageCancellation, cancellation))
            {
                return;
            }

            foreach (var (source, dataUrl) in images)
            {
                _remoteImageData[source] = dataUrl;
            }

            RemoteImagesLoaded = _remoteImageData.Count == _remoteImageSources.Count;
            RemoteImageStatus = LocalizationService.Instance[
                RemoteImagesLoaded ? "RemoteImagesShown" : "RemoteImagesUnavailable"];
            if (images.Count > 0)
            {
                RenderReadingBody();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The message changed or the user revoked permission.
        }
        finally
        {
            if (ReferenceEquals(_remoteImageCancellation, cancellation))
            {
                _remoteImageCancellation = null;
                IsLoadingRemoteImages = false;
            }
        }
    }

    [RelayCommand]
    private Task AlwaysShowRemoteImagesAsync()
    {
        if (!HasRemoteImages || !CanAlwaysShowRemoteImages || ReadingMessage is not { } item)
        {
            return Task.CompletedTask;
        }

        AppSettings.Current.RemoteImageSenders.Add(item.Message.FromAddress.Trim());
        AppSettings.Save();
        RemoteImageSenderTrusted = true;
        return ShowRemoteImagesAsync();
    }

    [RelayCommand]
    private void BlockRemoteImageSender()
    {
        if (ReadingMessage is not { } item || !AppSettings.Current.RemoteImageSenders.Remove(item.Message.FromAddress.Trim()))
        {
            return;
        }

        AppSettings.Save();
        CancelRemoteImageLoad();
        _remoteImageData.Clear();
        RemoteImageSenderTrusted = false;
        RemoteImagesLoaded = false;
        RemoteImageStatus = LocalizationService.Instance["RemoteImagesBlocked"];
        RenderReadingBody();
    }

    private void CancelRemoteImageLoad()
    {
        _remoteImageCancellation?.Cancel();
        _remoteImageCancellation = null;
        IsLoadingRemoteImages = false;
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
        foreach (var accountId in _idleWatchers.Keys.ToArray())
            StopMailChecking(accountId);
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _loadCancellation?.Cancel();
    }
}
