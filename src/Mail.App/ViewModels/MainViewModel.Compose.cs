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

public sealed partial class MainViewModel
{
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

}
