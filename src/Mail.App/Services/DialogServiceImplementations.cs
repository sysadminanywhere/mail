using Mail.App.ViewModels;
using Mail.App.Views;
using Mail.Core.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.App.Services;

public sealed class AccountEditorService(IServiceProvider services) : IAccountEditorService
{
    public async Task<MailAccount?> ShowEditorAsync(MailAccount? account)
    {
        var viewModel = services.GetRequiredService<AccountEditorViewModel>();
        viewModel.Load(account);
        var window = new AccountEditorWindow(viewModel);
        return await window.ShowDialog<bool>(DesktopDialogs.Owner) ? viewModel.SavedAccount : null;
    }
}

public sealed class ComposeService(IServiceProvider services) : IComposeService
{
    public async Task<ComposeOutcome> ShowComposeAsync(MailAccount? account, string to, string subject, string body,
        IReadOnlyList<string>? attachmentPaths = null, string? cc = null, MailDraft? draft = null,
        MailReplyThread? replyThread = null, string? htmlBody = null)
    {
        var viewModel = services.GetRequiredService<ComposeViewModel>();
        viewModel.Load(account, to, subject, body, attachmentPaths, cc, draft, replyThread, htmlBody);
        await new ComposeWindow(viewModel).ShowDialog(DesktopDialogs.Owner);
        return viewModel.Outcome;
    }
}

public sealed class MessageViewerService : IMessageViewerService
{
    public Task ShowMessageSourceAsync(string title, string headers, string source) =>
        new MessageSourceWindow(title, headers, source).ShowDialog(DesktopDialogs.Owner);
}
