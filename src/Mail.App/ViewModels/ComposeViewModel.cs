using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Localization;
using Mail.App.Services;
using System.IO;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Microsoft.Extensions.Logging;

namespace Mail.App.ViewModels;

public sealed partial class ComposeViewModel : ObservableObject
{
    private readonly IMailStore _store;
    private readonly IMailSender _mailSender;
    private readonly ILogger<ComposeViewModel>? _logger;
    private Guid? _draftId;
    private MailDraft? _original;
    private readonly IMailService? _mailService;
    private readonly Dictionary<ComposeAttachmentItem, string> _copies = [];
    private Task _saving = Task.CompletedTask;
    private CancellationTokenSource? _undo;

    [ObservableProperty]
    private bool canUndoSend;

    [RelayCommand]
    private void UndoSend() => _undo?.Cancel();

    private string AttachmentPath(ComposeAttachmentItem item) => _copies.GetValueOrDefault(item, item.FilePath);
    private MailReplyThread? _replyThread;
    private string _quotedBody = string.Empty;
    private string _insertedSignature = string.Empty;
    private bool _manageSignature = true;

    public ComposeViewModel(IMailStore store, IMailSender mailSender, ILogger<ComposeViewModel>? logger = null,
        IMailService? mailService = null)
    {
        _store = store;
        _mailSender = mailSender;
        _logger = logger;
        _mailService = mailService;
    }

    public event EventHandler<bool>? RequestClose;

    public string? DraftRichText { get; private set; }

    public string? InitialHtml { get; private set; }

    internal (int Start, int PreviousLength, string Text, string? Rtf)? AutomaticSignature { get; private set; }

    public Func<string>? ReadBody { get; set; }

    public Func<string?>? ReadHtml { get; set; }
    public Func<string?>? ReadRichText { get; set; }

    public ObservableCollection<MailAccount> Accounts { get; } = [];

    public ObservableCollection<ComposeAttachmentItem> Attachments { get; } = [];

    public ObservableCollection<RecipientContact> RecipientContacts { get; } = [];

    [ObservableProperty]
    private bool hasAttachments;

    [ObservableProperty]
    private DateTimeOffset? scheduledAt;

    [ObservableProperty]
    private bool isAutoSaving;

    [ObservableProperty]
    private bool isSavedDraft;

    [ObservableProperty]
    private bool isCcVisible;

    [ObservableProperty]
    private bool isBccVisible;

    [ObservableProperty]
    private MailAccount? selectedAccount;

    [ObservableProperty]
    private string to = string.Empty;

    [ObservableProperty]
    private string cc = string.Empty;

    [ObservableProperty]
    private string bcc = string.Empty;

    [ObservableProperty]
    private string subject = string.Empty;

    [ObservableProperty]
    private string body = string.Empty;

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool hasStatus;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    [ObservableProperty]
    private InfoBarSeverity statusSeverity = InfoBarSeverity.Informational;

    public void Load(MailAccount? preferredAccount, string to, string subject, string body,
        IReadOnlyList<string>? attachmentPaths = null, string? cc = null, MailDraft? draft = null,
        MailReplyThread? replyThread = null, string? htmlBody = null)
    {
        SelectedAccount = null;
        HasAutoSave = false;
        _original = draft;
        _copies.Clear();
        _draftId = draft?.Id;
        _replyThread = draft?.ReplyThread ?? replyThread;
        InitialHtml = htmlBody;
        IsSavedDraft = draft is not null;
        _quotedBody = body.ReplaceLineEndings("\n");
        _insertedSignature = string.Empty;
        AutomaticSignature = null;
        _manageSignature = draft is null;
        To = draft?.To ?? to;
        Cc = draft?.Cc ?? cc ?? string.Empty;
        Bcc = draft?.Bcc ?? string.Empty;
        IsCcVisible = !string.IsNullOrWhiteSpace(Cc);
        IsBccVisible = !string.IsNullOrWhiteSpace(Bcc);
        Subject = draft?.Subject ?? subject;
        DraftRichText = draft?.RichText;
        Body = draft?.Body ?? _quotedBody;
        Attachments.Clear();
        foreach (var path in draft?.AttachmentPaths ?? attachmentPaths ?? [])
        {
            Attachments.Add(new ComposeAttachmentItem(path));
        }

        HasAttachments = Attachments.Count > 0;
        HasStatus = false;
        StatusMessage = string.Empty;
        Outcome = ComposeOutcome.Closed;
        _ = LoadAccountsAsync(preferredAccount);
    }

    public ComposeOutcome Outcome { get; private set; }

    internal void KeepEditedSignature()
    {
        _manageSignature = false;
        AutomaticSignature = null;
    }

    partial void OnSelectedAccountChanged(MailAccount? value)
    {
        if (value is null || !_manageSignature)
        {
            return;
        }

        var body = (ReadBody?.Invoke() ?? Body).ReplaceLineEndings("\n");
        var quoteStart = body.Length;
        if (_quotedBody.Length > 0 && body.EndsWith(_quotedBody, StringComparison.Ordinal))
        {
            quoteStart -= _quotedBody.Length;
        }

        var signatureStart = quoteStart - _insertedSignature.Length;
        if (signatureStart < 0 ||
            !body.AsSpan(signatureStart, _insertedSignature.Length).SequenceEqual(_insertedSignature.AsSpan()))
        {
            // Preserve a signature the sender has edited or removed.
            KeepEditedSignature();
            return;
        }

        const string separator = "\n\n-- \n";
        var text = value.Signature.ReplaceLineEndings("\n");
        var signature = string.IsNullOrWhiteSpace(text) ? string.Empty : separator + text;
        AutomaticSignature = (signatureStart, _insertedSignature.Length, signature, value.SignatureRtf);
        Body = body[..signatureStart] + signature + body[quoteStart..];
        _insertedSignature = signature;
        OnPropertyChanged(nameof(AutomaticSignature));
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (SelectedAccount is null)
        {
            ShowStatus(LocalizationService.Instance["SelectAccount"], InfoBarSeverity.Error);
            return;
        }

        var to = RecipientAddress.ParseList(To);
        var cc = RecipientAddress.ParseList(Cc);
        var bcc = RecipientAddress.ParseList(Bcc);
        if (!to.IsValid || !cc.IsValid || !bcc.IsValid)
        {
            ShowStatus(LocalizationService.Instance["InvalidEmail"], InfoBarSeverity.Error);
            return;
        }

        if (to.Contacts.Count == 0 && cc.Contacts.Count == 0 && bcc.Contacts.Count == 0)
        {
            ShowStatus(LocalizationService.Instance["NoRecipients"], InfoBarSeverity.Error);
            return;
        }

        IsBusy = true;
        IsAutoSaving = true;
        try
        {
            using var undo = new CancellationTokenSource();
            _undo = undo;
            CanUndoSend = true;
            try
            {
                for (var seconds = 5; seconds > 0; seconds--)
                {
                    ShowStatus(string.Format(LocalizationService.Instance["SendCountdown"], seconds), InfoBarSeverity.Informational);
                    await Task.Delay(1000, undo.Token);
                }
                undo.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (undo.IsCancellationRequested)
            {
                HasStatus = false;
                return;
            }
            finally
            {
                CanUndoSend = false;
                _undo = null;
            }

            ShowStatus(LocalizationService.Instance["Sending"], InfoBarSeverity.Informational);
            await _saving;
            var loc = LocalizationService.Instance;
            var toList = RecipientAddress.FormatList(to.Contacts);
            var ccList = RecipientAddress.FormatList(cc.Contacts);
            var bccList = RecipientAddress.FormatList(bcc.Contacts);
            var body = ReadBody?.Invoke() ?? Body;
            var htmlBody = ReadHtml?.Invoke();
            var richText = ReadRichText?.Invoke();
            var draft = await PersistAsync(richText, body);

            bool savedToSent;
            try
            {
                savedToSent = await _mailSender.SendAsync(SelectedAccount, toList, Subject, body,
                    draft.AttachmentPaths, cc: ccList, bcc: bccList, replyThread: _replyThread, htmlBody: htmlBody);
            }
            catch (Exception ex)
            {
                var failedDraft = draft;
                try
                {
                    failedDraft = await PersistAsync(richText, body);
                }
                catch (Exception saveEx)
                {
                    _logger?.LogWarning(saveEx, "Could not save the draft after an SMTP send failure");
                }

                if (AppSettings.Current.UseOutboxQueue)
                {
                    try
                    {
                        if (ScheduledAt.HasValue)
                        {
                            var scheduledItem = (await _store.GetOutboxAsync())
                                .FirstOrDefault(item => item.DraftId == failedDraft.Id && item.ScheduledAt == ScheduledAt.Value);
                            var scheduled = scheduledItem is null
                                ? new MailOutboxItem(Guid.NewGuid(), SelectedAccount.Id, To, Cc, Bcc, Subject,
                                    body, failedDraft.AttachmentPaths, QueuedAt: DateTimeOffset.UtcNow,
                                    ScheduledAt: ScheduledAt.Value,
                                    AttemptCount: 1, LastAttemptAt: DateTimeOffset.UtcNow,
                                    LastError: ex.Message, HtmlBody: htmlBody, ReplyThread: _replyThread,
                                    DraftId: failedDraft.Id)
                                : scheduledItem with
                                {
                                    AccountId = SelectedAccount.Id,
                                    To = To,
                                    Cc = Cc,
                                    Bcc = Bcc,
                                    Subject = Subject,
                                    Body = body,
                                    AttachmentPaths = failedDraft.AttachmentPaths,
                                    QueuedAt = DateTimeOffset.UtcNow,
                                    AttemptCount = scheduledItem.AttemptCount + 1,
                                    LastAttemptAt = DateTimeOffset.UtcNow,
                                    LastError = ex.Message,
                                    HtmlBody = htmlBody,
                                    ReplyThread = _replyThread,
                                    DraftId = failedDraft.Id,
                                };
                            await _store.SaveOutboxItemAsync(scheduled);
                            Outcome = ComposeOutcome.Scheduled;
                            RequestClose?.Invoke(this, true);
                            return;
                        }

                        var now = DateTimeOffset.UtcNow;
                        var existing = (await _store.GetOutboxAsync())
                            .FirstOrDefault(item => item.DraftId == failedDraft.Id);
                        var queued = existing is null
                            ? new MailOutboxItem(Guid.NewGuid(), SelectedAccount.Id, To, Cc, Bcc, Subject,
                                body, failedDraft.AttachmentPaths, now, AttemptCount: 1, LastAttemptAt: now,
                                LastError: ex.Message, HtmlBody: htmlBody, ReplyThread: _replyThread,
                                DraftId: failedDraft.Id)
                            : existing with
                            {
                                AccountId = SelectedAccount.Id,
                                To = To,
                                Cc = Cc,
                                Bcc = Bcc,
                                Subject = Subject,
                                Body = body,
                                AttachmentPaths = failedDraft.AttachmentPaths,
                                QueuedAt = now,
                                AttemptCount = existing.AttemptCount + 1,
                                LastAttemptAt = now,
                                LastError = ex.Message,
                                HtmlBody = htmlBody,
                                ReplyThread = _replyThread,
                                DraftId = failedDraft.Id,
                            };
                        await _store.SaveOutboxItemAsync(queued);
                        Outcome = ComposeOutcome.Queued;
                        RequestClose?.Invoke(this, true);
                        return;
                    }
                    catch (Exception queueEx)
                    {
                        _logger?.LogWarning(queueEx, "Could not queue the message after an SMTP failure");
                        ShowStatus($"{loc["SendFailed"]}: {ex.Message}. {loc["OutboxQueueFailed"]}: {queueEx.Message}",
                            InfoBarSeverity.Error);
                        return;
                    }
                }

                ShowStatus($"{loc["SendFailed"]}: {ex.Message}", InfoBarSeverity.Error);
                return;
            }

            var sentContacts = to.Contacts.Concat(cc.Contacts).Concat(bcc.Contacts)
                .GroupBy(contact => contact.Address, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray();
            try
            {
                await _store.RecordSentRecipientsAsync(sentContacts);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Sent the message but could not update recipient history");
            }

            if (_draftId is { } draftId)
            {
                try
                {
                    foreach (var queued in (await _store.GetOutboxAsync())
                                 .Where(item => item.DraftId == draftId))
                    {
                        await _store.DeleteOutboxItemAsync(queued.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Sent the message but could not remove queued copies for draft {DraftId}",
                        draftId);
                }

                try
                {
                    await _store.DeleteDraftAsync(draftId);
                    if (_original?.RemoteAccountId is Guid remote && _mailService is not null)
                        await _mailService.DeleteDraftAsync(remote, draftId);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Sent the message but could not remove draft {DraftId}", draftId);
                }
            }

            Outcome = savedToSent ? ComposeOutcome.Sent : ComposeOutcome.SentWithoutCopy;
            RequestClose?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            ShowStatus(
                $"{LocalizationService.Instance["SendFailed"]}: {ex.Message}",
                InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
            IsAutoSaving = false;
        }
    }

    public bool HasAutoSave { get; private set; }

    public async Task<bool> AutoSaveAsync(string? richText = null)
    {
        if (IsBusy || SelectedAccount is null || !_saving.IsCompleted)
            return false;

        var success = false;
        async Task SaveAsync()
        {
            try
            {
                await PersistAsync(richText);
                success = true;
            }
            catch (Exception ex)
            {
                ShowStatus(ex.Message, InfoBarSeverity.Error);
            }
        }

        HasAutoSave = true;
        _saving = SaveAsync();
        await _saving;
        return success;
    }

    private async Task<MailDraft> PersistAsync(string? richText = null, string? bodyText = null)
    {
        var items = Attachments.ToArray();
        var paths = new string[items.Length];
        var draft = new MailDraft(_draftId ?? Guid.NewGuid(), SelectedAccount!.Id, To, Cc, Bcc, Subject,
            bodyText ?? ReadBody?.Invoke() ?? Body, paths, DateTimeOffset.UtcNow, _replyThread,
            richText ?? ReadRichText?.Invoke(), _original?.RemoteAccountId);
        var root = Path.Combine(AppPaths.DataDirectory, "DraftAttachments");
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var source = AttachmentPath(item);
            if (Path.GetDirectoryName(Path.GetDirectoryName(source)) == root && File.Exists(source))
            {
                paths[i] = source;
                continue;
            }

            var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            var destination = Path.Combine(directory, item.FileName);
            await Task.Run(() =>
            {
                using var input = File.OpenRead(source);
                Directory.CreateDirectory(directory);
                using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
                input.CopyTo(output);
            });
            _copies[item] = paths[i] = destination;
        }

        await _store.SaveDraftAsync(draft);
        _draftId = draft.Id;
        IsSavedDraft = true;
        return draft;
    }

    public async Task<bool> DiscardChangesAsync()
    {
        IsBusy = true;
        try
        {
            await _saving;
            if (_draftId is { } id)
            {
                if (_original is null)
                    await _store.DeleteDraftAsync(id);
                else
                    await _store.SaveDraftAsync(_original);
            }
            return true;
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, InfoBarSeverity.Error);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveDraftAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (SelectedAccount is null)
        {
            ShowStatus(LocalizationService.Instance["SelectAccount"], InfoBarSeverity.Error);
            return;
        }

        IsBusy = true;
        try
        {
            await _saving;
            var html = ReadHtml?.Invoke();
            var draft = await PersistAsync();
            if (_mailService is not null)
            {
                try
                {
                    await _mailService.SaveDraftAsync(draft, html);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Could not synchronize draft {DraftId}", draft.Id);
                    ShowStatus(LocalizationService.Instance["DraftSyncFailed"], InfoBarSeverity.Error);
                    return;
                }
                _original = draft with { RemoteAccountId = draft.AccountId };
                await _store.SaveDraftAsync(_original);
            }
            RequestClose?.Invoke(this, false);
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteDraftAsync()
    {
        if (IsBusy || _draftId is not { } draftId)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        if (!await DesktopDialogs.ConfirmAsync(loc["DeleteDraftConfirm"], loc["DeleteDraft"]))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _saving;
            if (_original?.RemoteAccountId is Guid remote && _mailService is not null)
                await _mailService.DeleteDraftAsync(remote, draftId);
            await _store.DeleteDraftAsync(draftId);
            RequestClose?.Invoke(this, false);
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddAttachmentAsync()
    {
        AddAttachments(await DesktopDialogs.OpenFilesAsync(LocalizationService.Instance["Attach"]));
    }

    internal void AddAttachments(IEnumerable<string> paths)
    {
        if (IsBusy)
            return;

        foreach (var path in paths)
        {
            if (!File.Exists(path) || Attachments.Any(a => string.Equals(a.FilePath, path,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            {
                continue;
            }

            Attachments.Add(new ComposeAttachmentItem(path));
        }

        HasAttachments = Attachments.Count > 0;
    }

    [RelayCommand]
    private void RemoveAttachment(ComposeAttachmentItem? item)
    {
        if (IsBusy || item is null)
        {
            return;
        }

        Attachments.Remove(item);
        HasAttachments = Attachments.Count > 0;
    }

    private async Task LoadAccountsAsync(MailAccount? preferredAccount)
    {
        var contactsTask = LoadRecipientContactsAsync();
        try
        {
            var accounts = await _store.GetAccountsAsync();
            Accounts.Clear();
            foreach (var account in accounts)
            {
                Accounts.Add(account);
            }

            SelectedAccount = preferredAccount is null
                ? Accounts.FirstOrDefault()
                : Accounts.FirstOrDefault(a => a.Id == preferredAccount.Id) ?? Accounts.FirstOrDefault();
        }
        catch
        {
            // The compose window can still open; sending will report the error.
        }

        await contactsTask;
    }

    private async Task LoadRecipientContactsAsync()
    {
        try
        {
            var contacts = await _store.GetRecipientContactsAsync(limit: 300);
            RecipientContacts.Clear();
            foreach (var contact in contacts)
                RecipientContacts.Add(contact);
        }
        catch
        {
            // Suggestions are optional; the recipient fields still accept manual input.
        }
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusMessage = message;
        StatusSeverity = severity;
        HasStatus = true;
    }
}
