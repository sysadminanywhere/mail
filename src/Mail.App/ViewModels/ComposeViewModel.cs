using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using InfoBarSeverity = Wpf.Ui.Controls.InfoBarSeverity;

namespace Mail.App.ViewModels;

public sealed partial class ComposeViewModel : ObservableObject
{
    private readonly IMailStore _store;
    private readonly IMailSender _mailSender;
    private readonly ILogger<ComposeViewModel>? _logger;
    private Guid? _draftId;
    private MailReplyThread? _replyThread;
    private string _quotedBody = string.Empty;
    private string _insertedSignature = string.Empty;
    private bool _manageSignature = true;

    public ComposeViewModel(IMailStore store, IMailSender mailSender, ILogger<ComposeViewModel>? logger = null)
    {
        _store = store;
        _mailSender = mailSender;
        _logger = logger;
    }

    public event EventHandler<bool>? RequestClose;

    public string? DraftRichText { get; private set; }

    public Func<(string? Html, string? RichText)>? ReadFormatting { get; set; }

    public ObservableCollection<MailAccount> Accounts { get; } = [];

    public ObservableCollection<ComposeAttachmentItem> Attachments { get; } = [];

    [ObservableProperty]
    private bool hasAttachments;

    [ObservableProperty]
    private bool isSavedDraft;

    [ObservableProperty]
    private bool areCopyRecipientsExpanded;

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
        MailReplyThread? replyThread = null)
    {
        SelectedAccount = null;
        _draftId = draft?.Id;
        _replyThread = draft?.ReplyThread ?? replyThread;
        IsSavedDraft = draft is not null;
        _quotedBody = body.ReplaceLineEndings("\n");
        _insertedSignature = string.Empty;
        _manageSignature = draft is null;
        To = draft?.To ?? to;
        Cc = draft?.Cc ?? cc ?? string.Empty;
        Bcc = draft?.Bcc ?? string.Empty;
        AreCopyRecipientsExpanded = !string.IsNullOrWhiteSpace(Cc) || !string.IsNullOrWhiteSpace(Bcc);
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

    partial void OnSelectedAccountChanged(MailAccount? value)
    {
        if (value is null || !_manageSignature)
        {
            return;
        }

        var body = Body.ReplaceLineEndings("\n");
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
            _manageSignature = false;
            return;
        }

        var signature = string.IsNullOrWhiteSpace(value.Signature)
            ? string.Empty
            : $"\n\n-- \n{value.Signature.ReplaceLineEndings("\n")}";
        Body = body[..signatureStart] + signature + body[quoteStart..];
        _insertedSignature = signature;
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

        if (string.IsNullOrWhiteSpace(To) && string.IsNullOrWhiteSpace(Cc) && string.IsNullOrWhiteSpace(Bcc))
        {
            ShowStatus(LocalizationService.Instance["NoRecipients"], InfoBarSeverity.Error);
            return;
        }

        IsBusy = true;
        ShowStatus(LocalizationService.Instance["Sending"], InfoBarSeverity.Informational);

        try
        {
            var paths = Attachments.Select(a => a.FilePath).ToList();
            var savedToSent = await _mailSender.SendAsync(SelectedAccount, To, Subject, Body, paths, cc: Cc, bcc: Bcc,
                replyThread: _replyThread, htmlBody: ReadFormatting?.Invoke().Html);
            if (_draftId is { } draftId)
            {
                try
                {
                    await _store.DeleteDraftAsync(draftId);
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
            var draft = new MailDraft(_draftId ?? Guid.NewGuid(), SelectedAccount.Id, To, Cc, Bcc, Subject, Body,
                Attachments.Select(attachment => attachment.FilePath).ToArray(), DateTimeOffset.UtcNow, _replyThread,
                ReadFormatting?.Invoke().RichText);
            await _store.SaveDraftAsync(draft);
            _draftId = draft.Id;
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
        var owner = Application.Current.Windows.OfType<Views.ComposeWindow>().FirstOrDefault(window => window.IsActive)
                    ?? Application.Current.MainWindow;
        if (MessageBox.Show(owner, loc["DeleteDraftConfirm"], loc["DeleteDraft"], MessageBoxButton.YesNo)
            != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        try
        {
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
    private void AddAttachment()
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Instance["Attach"],
            Multiselect = true,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        foreach (var path in dialog.FileNames)
        {
            if (Attachments.Any(a => string.Equals(a.FilePath, path, StringComparison.OrdinalIgnoreCase)))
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
        if (item is null)
        {
            return;
        }

        Attachments.Remove(item);
        HasAttachments = Attachments.Count > 0;
    }

    private async Task LoadAccountsAsync(MailAccount? preferredAccount)
    {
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
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusMessage = message;
        StatusSeverity = severity;
        HasStatus = true;
    }
}
