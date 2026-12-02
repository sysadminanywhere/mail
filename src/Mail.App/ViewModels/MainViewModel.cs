using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.Views;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly Regex HtmlTags = new("<[^>]+>", RegexOptions.Compiled);

    private readonly IMailStore _store;
    private readonly IMailService _mailService;
    private readonly ICredentialStore _credentials;
    private readonly IAccountEditorService _accountEditor;
    private readonly IComposeService _composeService;
    private readonly ILogger<MainViewModel> _logger;
    private readonly DispatcherTimer _syncTimer;
    private readonly Dictionary<Guid, MailAccount> _accounts = [];
    private readonly Dictionary<long, MailFolder> _folders = [];
    private readonly HashSet<long> _movingOrDeletingMessages = [];
    private readonly HashSet<long> _updatingReadState = [];

    private CancellationTokenSource? _loadCancellation;
    private bool _suppressSelection;
    private bool _suppressMessageSelection;
    private bool _initialized;

    public MainViewModel(
        IMailStore store,
        IMailService mailService,
        ICredentialStore credentials,
        IAccountEditorService accountEditor,
        IComposeService composeService,
        ILogger<MainViewModel> logger)
    {
        _store = store;
        _mailService = mailService;
        _credentials = credentials;
        _accountEditor = accountEditor;
        _composeService = composeService;
        _logger = logger;

        isDarkTheme = ThemeService.IsDark;
        settingsLanguage = LocalizationService.Instance.LanguageCode;
        settingsTheme = AppSettings.Current.Theme is "Light" or "Dark" ? AppSettings.Current.Theme : "System";

        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        _syncTimer.Tick += async (_, _) => await SyncAllAsync();

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public ObservableCollection<SidebarItem> SidebarItems { get; } = [];

    public event EventHandler<int>? NewMailReceived;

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
    private SidebarItem? selectedSidebarItem;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ArchiveMessageCommand))]
    private MessageListItem? selectedMessage;

    [ObservableProperty]
    private string messageHtml = string.Empty;

    [ObservableProperty]
    private bool hasSelectedMessage;

    [ObservableProperty]
    private bool isLoadingMessage;

    [ObservableProperty]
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
    private bool isMessageListFiltered;


    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    partial void OnActiveMessageFilterChanged(MessageFilter value) => _ = LoadMessagesAsync();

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
            await ReloadSidebarAsync(selectUnified: true);
            await LoadMessagesAsync();
            _syncTimer.Start();
            _ = SyncAllAsync();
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
        await SyncAllAsync();
    }

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        var saved = _accountEditor.ShowEditor(null);
        if (saved is null)
        {
            return;
        }

        await SyncSingleAccountAsync(saved);
        await ReloadSidebarAsync(selectUnified: false, selectAccountId: saved.Id);
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private async Task EditAccountAsync(MailAccount? account)
    {
        if (account is null)
        {
            return;
        }

        var saved = _accountEditor.ShowEditor(account);
        if (saved is null)
        {
            return;
        }

        await SyncSingleAccountAsync(saved);
        await ReloadSidebarAsync(
            selectUnified: false,
            selectFolderId: SelectedSidebarItem?.Folder?.Id,
            selectAccountId: saved.Id);
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private async Task DeleteAccountAsync(MailAccount? account)
    {
        if (account is null)
        {
            return;
        }

        var answer = MessageBox.Show(
            Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault() ?? Application.Current.MainWindow,
            LocalizationService.Instance["DeleteAccountConfirm"],
            LocalizationService.Instance["DeleteAccount"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _store.DeleteAccountAsync(account.Id);
            if (AppSettings.Current.CollapsedAccountIds.Remove(account.Id))
            {
                AppSettings.Save();
            }

            await _credentials.DeletePasswordAsync(account.Id);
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
        item ??= SelectedMessage;
        if (item is null)
        {
            return;
        }

        var next = !item.IsFlagged;
        item.SetFlagged(next);

        try
        {
            await _store.SetMessageFlaggedAsync(item.Message.Id, next);
            await _mailService.SetFlaggedAsync(item.Account, item.Folder, item.Message, next);
        }
        catch (Exception ex)
        {
            item.SetFlagged(!next);
            await _store.SetMessageFlaggedAsync(item.Message.Id, !next);
            _logger.LogWarning(ex, "Failed to change the flagged state");
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleReadAsync(MessageListItem? item)
    {
        item ??= SelectedMessage;
        if (item is null)
        {
            return;
        }

        await SetReadStateAsync(item, item.IsUnread);
    }

    [RelayCommand]
    private async Task OpenAttachmentAsync(AttachmentItem? item)
    {
        if (item is null || SelectedMessage is not { } message || !Attachments.Contains(item))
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
        if (item is null || SelectedMessage is not { } message || !Attachments.Contains(item))
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            FileName = item.FileName,
            Title = LocalizationService.Instance["SaveAttachment"],
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await WriteAttachmentAsync(message, item.Attachment, dialog.FileName, overwrite: true);
            StatusText = $"{LocalizationService.Instance["AttachmentSaved"]}: {dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusText = $"{LocalizationService.Instance["ErrorTitle"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveAllAttachmentsAsync()
    {
        if (SelectedMessage is not { } message || Attachments.Count == 0)
        {
            return;
        }

        var attachments = Attachments.Select(item => item.Attachment).ToArray();
        var loc = LocalizationService.Instance;
        var dialog = new OpenFolderDialog { Title = loc["SaveAllAttachments"] };
        if (dialog.ShowDialog() != true)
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
                var destination = GetUnusedAttachmentPath(dialog.FolderName, name);
                await WriteAttachmentAsync(message, attachment, destination, overwrite: false);
                saved++;
            }
            catch (Exception ex)
            {
                firstFailed ??= attachment.FileName;
                _logger.LogWarning(ex, "Could not save an attachment from message {MessageId}", message.Message.Id);
            }
        }

        StatusText = firstFailed is null
            ? loc.Format("AllAttachmentsSaved", saved, dialog.FolderName)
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
        StatusText = LocalizationService.Instance["AttachmentDownloaded"];
        return path;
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
        if (SelectedMessage is not { } item)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        var invalid = Path.GetInvalidFileNameChars();
        var subject = string.Concat(item.SubjectText.EnumerateRunes().Take(96)
            .Select(rune => rune.IsAscii && invalid.Contains((char)rune.Value) ? "_" : rune.ToString()))
            .Trim().TrimEnd('.');
        var dialog = new SaveFileDialog
        {
            Title = loc["ExportMessage"],
            FileName = $"{item.Message.Date.LocalDateTime:yyyy-MM-dd} {subject}.eml",
            Filter = loc["EmlFileFilter"],
            DefaultExt = ".eml",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            StatusText = loc["ExportingMessage"];
            await WriteDownloadAsync(dialog.FileName, overwrite: true,
                output => _mailService.DownloadMessageAsync(item.Account, item.Folder, item.Message, output));
            StatusText = loc.Format("MessageExported", dialog.FileName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not export message {MessageId}", item.Message.Id);
            StatusText = $"{loc["ErrorTitle"]}: {ex.Message}";
        }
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
        item ??= SelectedMessage;
        if (item is null)
        {
            return;
        }

        var trash = _folders.Values.FirstOrDefault(
            f => f.AccountId == item.Account.Id && f.Role == FolderRole.Trash && f.Id != item.Folder.Id);

        await RemoveMessageAsync(item, () => _mailService.DeleteMessageAsync(item.Account, item.Folder, trash, item.Message));
    }

    [RelayCommand]
    private async Task CreateFolderAsync()
    {
        if (IsSyncing)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        var account = GetCurrentAccount() ?? MailChoiceWindow.Select(
            loc["SelectAccount"], loc["Select"], _accounts.Values, value => value.EmailAddress);
        if (account is null || FolderNameWindow.Prompt(loc["NewFolder"], loc["CreateFolder"]) is not { } name)
        {
            return;
        }

        await ChangeFolderAsync(() => _mailService.CreateFolderAsync(account, name), "FolderCreated", name);
    }

    [RelayCommand]
    private async Task RenameFolderAsync()
    {
        var loc = LocalizationService.Instance;
        if (IsSyncing)
        {
            return;
        }

        if (SelectedSidebarItem is not { Folder: { Role: FolderRole.Other } folder, Account: { } account })
        {
            StatusText = loc["SelectRegularFolder"];
            return;
        }

        if (FolderNameWindow.Prompt(loc["RenameFolder"], loc["Rename"], folder.DisplayName) is not { } name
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
        }
    }

    [RelayCommand]
    private async Task MoveMessageAsync()
    {
        var item = SelectedMessage;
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

        var target = MailChoiceWindow.Select(loc["MoveMessage"], loc["Move"], folders, folder => folder.FullName);
        if (target is not null)
        {
            await MoveToFolderAsync(item, target);
        }
    }

    private bool CanArchiveMessage() => SelectedMessage is { Folder.Role: not FolderRole.Archive };

    [RelayCommand(CanExecute = nameof(CanArchiveMessage))]
    private async Task ArchiveMessageAsync()
    {
        if (SelectedMessage is { } item && CanArchiveMessage())
        {
            await MoveToSpecialFolderAsync(item, FolderRole.Archive, "NoArchiveFolder");
        }
    }

    [RelayCommand]
    private async Task ToggleJunkAsync()
    {
        if (SelectedMessage is not { } item)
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

    private async Task MoveToSpecialFolderAsync(MessageListItem item, FolderRole role, string missingFolderKey)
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

    private async Task MoveToFolderAsync(MessageListItem item, MailFolder target)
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
            if (selection?.Folder?.Id == target.Id || selection?.IsUnified == true && target.Role == FolderRole.Inbox)
            {
                await LoadMessagesAsync();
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
        if (!_movingOrDeletingMessages.Add(item.Message.Id))
        {
            return false;
        }

        var wasUnread = item.IsUnread;
        try
        {
            await changeOnServer();
            await _store.DeleteMessageAsync(item.Message.Id);

            if (SelectedMessage == item)
            {
                _suppressMessageSelection = true;
                SelectedMessage = null;
                _suppressMessageSelection = false;
                HasSelectedMessage = false;
                IsLoadingMessage = false;
                MessageHtml = string.Empty;
                ClearAttachments();
            }

            Messages.Remove(item);
            HasMessages = Messages.Count > 0;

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
    private async Task SearchAsync()
    {
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private async Task ClearSearchAsync()
    {
        SearchText = string.Empty;
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        SettingsAccount = SettingsAccounts.FirstOrDefault(account => account.Id == GetCurrentAccount()?.Id)
                          ?? SettingsAccounts.FirstOrDefault();
        new SettingsWindow(this) { Owner = Application.Current.MainWindow }.ShowDialog();
    }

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
        _ = RerenderMessageAsync();
    }

    partial void OnSettingsLanguageChanged(string value)
    {
        if (value is "ru" or "en")
        {
            LocalizationService.Instance.SetLanguage(value);
        }
    }

    [RelayCommand]
    private void Compose()
    {
        if (_composeService.ShowCompose(GetCurrentAccount(), string.Empty, string.Empty, string.Empty))
        {
            StatusText = LocalizationService.Instance["MessageSent"];
        }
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

            var draft = MailChoiceWindow.Select(loc["LocalDrafts"], loc["OpenDraft"], drafts,
                value => $"{value.UpdatedAt.ToLocalTime():g}   {(string.IsNullOrWhiteSpace(value.Subject) ? loc["NoSubject"] : value.Subject)}");
            if (draft is null)
            {
                return;
            }

            var account = await _store.GetAccountAsync(draft.AccountId);
            if (account is not null &&
                _composeService.ShowCompose(account, string.Empty, string.Empty, string.Empty, draft: draft))
            {
                StatusText = loc["MessageSent"];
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
        var item = SelectedMessage;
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

        if (replyInfo is null && ReferenceEquals(SelectedMessage, item))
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

        if (ReferenceEquals(SelectedMessage, item) &&
            _composeService.ShowCompose(item.Account, to, subject, bodyText, cc: cc, replyThread: thread))
        {
            StatusText = LocalizationService.Instance["MessageSent"];
        }
    }

    [RelayCommand]
    private async Task ForwardAsync()
    {
        var item = SelectedMessage;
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

        if (!ReferenceEquals(SelectedMessage, item))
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

            if (!ReferenceEquals(SelectedMessage, item))
            {
                return;
            }
        }

        var subject = item.Message.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
            || item.Message.Subject.StartsWith("Fw:", StringComparison.OrdinalIgnoreCase)
            ? item.Message.Subject
            : $"Fwd: {item.Message.Subject}";
        var header = LocalizationService.Instance.Format(
            "ForwardHeader", item.FromLine, item.FullDateText, item.Message.Subject);
        var originalText = string.IsNullOrWhiteSpace(body.Text) ? StripHtml(body.Html) : body.Text;

        if (_composeService.ShowCompose(item.Account, string.Empty, subject, $"\n\n{header}\n\n{originalText}", paths))
        {
            StatusText = LocalizationService.Instance["MessageSent"];
        }
    }

    partial void OnSelectedSidebarItemChanged(SidebarItem? value)
    {
        if (_suppressSelection || value is not { IsSelectable: true })
        {
            return;
        }

        _ = LoadMessagesAsync();
    }

    partial void OnSelectedMessageChanged(MessageListItem? value)
    {
        if (_suppressMessageSelection)
        {
            return;
        }

        if (value is null)
        {
            HasSelectedMessage = false;
            IsLoadingMessage = false;
            MessageHtml = string.Empty;
            ClearAttachments();
            return;
        }

        HasSelectedMessage = true;
        _ = OpenMessageAsync(value);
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

    private async Task LoadMessagesAsync()
    {
        var item = SelectedSidebarItem;
        if (item is not { IsSelectable: true })
        {
            return;
        }

        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var cancellationToken = cancellation.Token;

        try
        {
            var search = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
            var filter = ActiveMessageFilter;
            // SQLite reads synchronously. Keep large folders off the dispatcher.
            var messages = await Task.Run(async () =>
            {
                if (item.IsUnified)
                {
                    var unified = await _store.GetUnifiedInboxAsync(search, cancellationToken, filter);
                    return new ObservableCollection<MessageListItem>(
                        unified.Select(u => new MessageListItem(u.Message, u.Account, u.Folder, isUnified: true)));
                }

                if (item.Folder is { } folder && item.Account is { } account)
                {
                    var summaries = await _store.GetMessagesAsync(folder.Id, search, cancellationToken, filter);
                    return new ObservableCollection<MessageListItem>(
                        summaries.Select(m => new MessageListItem(m, account, folder, isUnified: false)));
                }

                return new ObservableCollection<MessageListItem>();
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            FolderTitle = item.IsUnified ? LocalizationService.Instance["UnifiedInbox"] : item.Title;
            _suppressMessageSelection = true;
            SelectedMessage = null;
            Messages = messages;
            _suppressMessageSelection = false;

            HasSelectedMessage = false;
            IsLoadingMessage = false;
            MessageHtml = string.Empty;
            ClearAttachments();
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
        if (body is null || item.Message.HasAttachments && !body.AttachmentsLoaded || needsInlineImages)
        {
            try
            {
                var refreshed = await _mailService.FetchBodyAsync(item.Account, item.Folder, item.Message);
                await _store.SaveBodyAsync(refreshed);
                return refreshed;
            }
            catch (Exception ex) when (body is not null && needsInlineImages)
            {
                _logger.LogDebug(ex, "Could not refresh inline images for message {MessageId}", item.Message.Id);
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

            if (!ReferenceEquals(SelectedMessage, item))
            {
                return;
            }

            UpdateAttachments(body.Attachments);
            MessageHtml = MessageHtmlRenderer.Render(body, IsDarkTheme);
            HasSelectedMessage = true;

            if (item.IsUnread)
            {
                await SetReadStateAsync(item, true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open a message");

            if (ReferenceEquals(SelectedMessage, item))
            {
                ClearAttachments();
                MessageHtml = MessageHtmlRenderer.RenderError(
                    $"{LocalizationService.Instance["MessageLoadError"]}\n\n{ex.Message}",
                    IsDarkTheme);
                HasSelectedMessage = true;
            }
        }
        finally
        {
            if (ReferenceEquals(SelectedMessage, item))
            {
                IsLoadingMessage = false;
            }
        }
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

    private async Task SyncAllAsync()
    {
        if (IsSyncing)
        {
            return;
        }

        IsSyncing = true;

        try
        {
            var accounts = _accounts.Values.ToList();
            var errors = new List<string>();
            var newUnreadCount = 0;

            foreach (var account in accounts)
            {
                var password = await _credentials.GetPasswordAsync(account.Id);
                if (password is null)
                {
                    continue;
                }

                StatusText = $"{LocalizationService.Instance["Syncing"]} {account.EmailAddress}";

                try
                {
                    var progress = new Progress<SyncProgress>(p =>
                    {
                        if (!string.IsNullOrEmpty(p.FolderName))
                        {
                            StatusText = $"{LocalizationService.Instance["Syncing"]} {p.FolderName}";
                        }
                    });

                    newUnreadCount += await _mailService.SyncAccountAsync(account, progress);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to sync {Account}", account.EmailAddress);
                    errors.Add($"{account.EmailAddress}: {ex.Message}");
                }
            }

            if (newUnreadCount > 0)
            {
                NewMailReceived?.Invoke(this, newUnreadCount);
            }

            var current = SelectedSidebarItem;
            await ReloadSidebarAsync(current?.IsUnified == true, current?.Folder?.Id);
            await LoadMessagesAsync();

            StatusText = errors.Count == 0
                ? $"{LocalizationService.Instance["SyncDone"]} {DateTime.Now:HH:mm}"
                : $"{LocalizationService.Instance["SyncFailed"]}: {string.Join("; ", errors)}";
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private async Task SyncSingleAccountAsync(MailAccount account)
    {
        if (IsSyncing)
        {
            return;
        }

        IsSyncing = true;

        try
        {
            StatusText = $"{LocalizationService.Instance["Syncing"]} {account.EmailAddress}";
            var progress = new Progress<SyncProgress>(p => StatusText = $"{LocalizationService.Instance["Syncing"]} {p.FolderName}");
            var newUnreadCount = await _mailService.SyncAccountAsync(account, progress);
            if (newUnreadCount > 0)
            {
                NewMailReceived?.Invoke(this, newUnreadCount);
            }
            StatusText = $"{LocalizationService.Instance["SyncDone"]} {DateTime.Now:HH:mm}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sync {Account}", account.EmailAddress);
            StatusText = $"{LocalizationService.Instance["SyncFailed"]}: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private async Task RerenderMessageAsync()
    {
        var item = SelectedMessage;
        if (item is null)
        {
            return;
        }

        var body = await _store.GetBodyAsync(item.Message.Id);
        if (body is not null && ReferenceEquals(SelectedMessage, item))
        {
            MessageHtml = MessageHtmlRenderer.Render(body, IsDarkTheme);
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
        if (SelectedSidebarItem?.IsUnified == true)
        {
            FolderTitle = LocalizationService.Instance["UnifiedInbox"];
        }

        FolderSubtitle = $"{Messages.Count} {LocalizationService.Instance["Messages"]}";
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _ = ReloadForLanguageAsync();
    }

    private async Task ReloadForLanguageAsync()
    {
        var current = SelectedSidebarItem;
        await ReloadSidebarAsync(current?.IsUnified == true, current?.Folder?.Id);
        await LoadMessagesAsync();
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
        _syncTimer.Stop();
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
    }
}
