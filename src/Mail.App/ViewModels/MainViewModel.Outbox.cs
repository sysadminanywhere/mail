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
    private void ReportComposeOutcome(ComposeOutcome outcome)
    {
        var loc = LocalizationService.Instance;
        StatusText = outcome switch
        {
            ComposeOutcome.Sent => loc["MessageSent"],
            ComposeOutcome.SentWithoutCopy => loc["MessageSentWithoutCopy"],
            ComposeOutcome.Queued => loc["MessageQueued"],
            ComposeOutcome.Scheduled => loc["MessageScheduled"],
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

    private int _outboxTotalCount;
    private int _outboxScheduledCount;
    private int _outboxPendingRetryCount;
    private int _outboxFailedCount;

    public (int Total, int Scheduled, int PendingRetry, int Failed) OutboxStatistics
    {
        get => (_outboxTotalCount, _outboxScheduledCount, _outboxPendingRetryCount, _outboxFailedCount);
        set
        {
            (_outboxTotalCount, _outboxScheduledCount, _outboxPendingRetryCount, _outboxFailedCount) = value;
            OnPropertyChanged();
        }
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

            var outbox = await _store.GetOutboxAsync();
            var loc = LocalizationService.Instance;
            OutboxStatistics = (
                Total: outbox.Count,
                Scheduled: outbox.Count(item => item.ScheduledAt.HasValue && item.ScheduledAt > DateTimeOffset.UtcNow),
                PendingRetry: outbox.Count(item => !item.ScheduledAt.HasValue && item.LastError is not null),
                Failed: outbox.Count(item => item.LastError is not null && item.LastAttemptAt < DateTimeOffset.UtcNow.AddHours(-1))
            );
            foreach (var item in outbox)
            {
                // Skip items that are scheduled for future delivery
                if (item.ScheduledAt.HasValue && item.ScheduledAt > DateTimeOffset.UtcNow)
                {
                    continue;
                }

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
                                if (draft.RemoteAccountId is Guid remote)
                                    await _mailService.DeleteDraftAsync(remote, draftId);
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
}
