using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Mail.App;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Data;
using Mail.Infrastructure.Mail;
using Mail.Infrastructure.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using MimeKit;

public class ScheduleProbe : DispatchProxy
{
    public List<(Guid AccountId, bool ForceFullSync)> Checks { get; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == nameof(IMailService.SyncAccountAsync) && args is [MailAccount account, _, _, bool force, _])
        {
            Checks.Add((account.Id, force));
            return Task.FromResult(new AccountSyncResult(0, []));
        }

        throw new NotSupportedException(method?.Name);
    }
}

public class AuthenticationProbe : DispatchProxy
{
    public string? Method { get; private set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != nameof(MailKit.IMailService.AuthenticateAsync))
            throw new NotSupportedException(method?.Name);

        Method = args?[0] is MailKit.Security.SaslMechanism mechanism ? mechanism.MechanismName : "password";
        return Task.CompletedTask;
    }
}

public class PartialSync : DispatchProxy
{
    public Guid? FailingAccount { get; set; }
    public IReadOnlyList<string> SyncFailures { get; set; } = ["Archive"];
    public List<uint[]> Batches { get; } = [];
    public List<(long Target, long[] Ids)> Moves { get; } = [];
    public List<(long Source, long Target, uint[] Uids)> MoveCalls { get; } = [];
    public List<(long Source, long Target, uint Uid)> SingleMoves { get; } = [];

    private Task<IReadOnlyDictionary<uint, uint>> ApplyMove(object?[] args)
    {
        var source = (MailFolder)args[1]!;
        var target = (MailFolder)args[2]!;
        var messages = (MessageSummary[])args[3]!;
        Moves.Add((target.Id, messages.Select(m => m.Id).ToArray()));
        MoveCalls.Add((source.Id, target.Id, messages.Select(m => m.Uid).ToArray()));
        return Task.FromResult<IReadOnlyDictionary<uint, uint>>(
            messages.ToDictionary(message => message.Uid, message => message.Uid + 10_000));
    }

    private Task<uint?> ApplySingleMove(object?[] args)
    {
        var source = (MailFolder)args[1]!;
        var target = (MailFolder)args[2]!;
        var message = (MessageSummary)args[3]!;
        SingleMoves.Add((source.Id, target.Id, message.Uid));
        return Task.FromResult<uint?>(message.Uid + 10_000);
    }

    private Task ApplyBatch(object?[] args)
    {
        Batches.Add((uint[])args[2]!);
        return ((MailAccount)args[0]!).Id == FailingAccount
            ? Task.FromException(new IOException("Simulated unavailable account"))
            : Task.CompletedTask;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == nameof(IMailService.MoveMessagesAsync) ? ApplyMove(args!) :
        method?.Name == nameof(IMailService.MoveMessageAsync) ? ApplySingleMove(args!) :
        method?.Name == nameof(IMailService.ChangeStateAsync) ? ApplyBatch(args!) :
        method?.Name is nameof(IMailService.SetFlaggedAsync) or nameof(IMailService.SetReadAsync)
            or nameof(IMailService.DeleteMessageAsync) or nameof(IMailService.SyncFolderAsync)
            ? Task.CompletedTask
            : method?.Name == nameof(IMailService.SyncAccountAsync)
            ? Task.FromResult(new AccountSyncResult(0, SyncFailures))
            : throw new NotSupportedException(method?.Name);
}

internal sealed class Credentials : ICredentialStore
{
    public Task<string?> GetPasswordAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>("fixture");
    public Task SetPasswordAsync(Guid accountId, string password, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task DeletePasswordAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public class BodyProbe : DispatchProxy
{
    public int FetchCount { get; private set; }
    public int Downloads { get; private set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == nameof(IMailService.DownloadAttachmentAsync))
        {
            Downloads++;
            var destination = (Stream)args![4]!;
            var bytes = "attachment bytes"u8.ToArray();
            destination.Write(bytes);
            return Task.CompletedTask;
        }

        if (method?.Name != nameof(IMailService.FetchBodyAsync))
            throw new NotSupportedException(method?.Name);
        FetchCount++;
        var message = (MessageSummary)args![2]!;
        return Task.FromResult(new MessageBody { MessageId = message.Id, Text = "Refreshed body" });
    }
}

public class FolderProbe : DispatchProxy
{
    public List<(string Method, MailFolder Folder)> Calls { get; } = [];
    public string? ThrowOn { get; set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name is not (nameof(IMailService.DeleteFolderAsync)
            or nameof(IMailService.MarkFolderReadAsync)
            or nameof(IMailService.EmptyFolderAsync)))
        {
            throw new NotSupportedException(method?.Name);
        }

        var folder = (MailFolder)args![1]!;
        Calls.Add((method.Name, folder));
        return ThrowOn == method.Name
            ? Task.FromException(new IOException("Simulated folder operation failure"))
            : Task.CompletedTask;
    }
}

public class RecordingSender : DispatchProxy
{
    public int Calls { get; private set; }
    public string? LastTo { get; private set; }
    public string? LastCc { get; private set; }
    public string? LastBcc { get; private set; }
    public string? LastSubject { get; private set; }
    public string? LastBody { get; private set; }
    public IReadOnlyList<string>? LastAttachments { get; private set; }
    public string? LastHtmlBody { get; private set; }
    public Exception? Failure { get; set; }
    public bool Result { get; set; }
    public Action? OnSend { get; set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != nameof(IMailSender.SendAsync))
            throw new NotSupportedException(method?.Name);
        Calls++;
        LastTo = args![1] as string;
        LastSubject = args[2] as string;
        LastBody = args[3] as string;
        LastAttachments = args[4] as IReadOnlyList<string>;
        LastCc = args[6] as string;
        LastBcc = args[7] as string;
        LastHtmlBody = args[9] as string;
        OnSend?.Invoke();
        return Failure is null ? Task.FromResult(Result) : Task.FromException<bool>(Failure);
    }
}

public class MissingSentCopy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == nameof(IMailSender.SendAsync)
            ? Task.FromResult(false)
            : throw new NotSupportedException(method?.Name);
}

public sealed record ComposeCall(
    MailAccount? Account,
    string To,
    string Subject,
    string Body,
    IReadOnlyList<string> AttachmentPaths,
    string? Cc,
    MailDraft? Draft,
    MailReplyThread? ReplyThread,
    string? HtmlBody);

public sealed class RecordingComposeService : IComposeService
{
    public List<ComposeCall> Calls { get; } = [];
    public Action<ComposeCall>? OnShow { get; set; }

    public Task<ComposeOutcome> ShowComposeAsync(MailAccount? account, string to, string subject, string body,
        IReadOnlyList<string>? attachmentPaths = null, string? cc = null, MailDraft? draft = null,
        MailReplyThread? replyThread = null, string? htmlBody = null)
    {
        var call = new ComposeCall(account, to, subject, body, attachmentPaths?.ToArray() ?? [], cc, draft,
            replyThread, htmlBody);
        Calls.Add(call);
        OnShow?.Invoke(call);
        return Task.FromResult(ComposeOutcome.Closed);
    }
}

public sealed record ViewerCall(string Title, string Headers, string Source);

public sealed class RecordingMessageViewer : IMessageViewerService
{
    public List<ViewerCall> Calls { get; } = [];

    public Task ShowMessageSourceAsync(string title, string headers, string source)
    {
        Calls.Add(new ViewerCall(title, headers, source));
        return Task.CompletedTask;
    }
}

public class ReaderProbe : DispatchProxy
{
    public byte[] MessageBytes { get; set; } = [];
    public Dictionary<string, byte[]> AttachmentBytes { get; } = [];
    public int MessageDownloads { get; private set; }
    public int AttachmentDownloads { get; private set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == nameof(IMailService.DownloadMessageAsync))
        {
            MessageDownloads++;
            ((Stream)args![3]!).Write(MessageBytes);
            return Task.CompletedTask;
        }

        if (method?.Name == nameof(IMailService.DownloadAttachmentAsync))
        {
            AttachmentDownloads++;
            var attachment = (MailAttachment)args![3]!;
            if (!AttachmentBytes.TryGetValue(attachment.PartSpecifier ?? string.Empty, out var bytes))
                bytes = [];
            ((Stream)args[4]!).Write(bytes);
            return Task.CompletedTask;
        }

        if (method?.Name == nameof(IMailService.SetReadAsync))
            return Task.CompletedTask;

        throw new NotSupportedException(method?.Name);
    }
}

public class DraftProbe : DispatchProxy
{
    public List<MailDraft> Saves { get; } = [];
    public string? Html { get; private set; }
    public bool Offline { get; set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != nameof(IMailService.SaveDraftAsync) || args is not [MailDraft draft, var html, _])
            throw new NotSupportedException();
        if (Offline)
            throw new IOException("Offline");
        Saves.Add(draft);
        Html = (string?)html;
        return Task.CompletedTask;
    }
}
