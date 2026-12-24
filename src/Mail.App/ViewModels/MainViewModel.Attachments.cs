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
}
