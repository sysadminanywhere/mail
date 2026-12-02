using System.Windows;
using Mail.App.ViewModels;
using Mail.App.Views;
using Mail.Core.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.App.Services;

public sealed class AccountEditorService : IAccountEditorService
{
    private readonly IServiceProvider _services;

    public AccountEditorService(IServiceProvider services)
    {
        _services = services;
    }

    public MailAccount? ShowEditor(MailAccount? account)
    {
        var viewModel = _services.GetRequiredService<AccountEditorViewModel>();
        viewModel.Load(account);

        var window = new AccountEditorWindow(viewModel)
        {
            Owner = Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault() ?? Application.Current.MainWindow,
        };

        return window.ShowDialog() == true ? viewModel.SavedAccount : null;
    }
}

public sealed class ComposeService : IComposeService
{
    private readonly IServiceProvider _services;

    public ComposeService(IServiceProvider services)
    {
        _services = services;
    }

    public ComposeOutcome ShowCompose(MailAccount? account, string to, string subject, string body,
        IReadOnlyList<string>? attachmentPaths = null, string? cc = null, MailDraft? draft = null,
        MailReplyThread? replyThread = null)
    {
        var viewModel = _services.GetRequiredService<ComposeViewModel>();
        viewModel.Load(account, to, subject, body, attachmentPaths, cc, draft, replyThread);

        var window = new ComposeWindow(viewModel)
        {
            Owner = Application.Current.MainWindow,
        };

        window.ShowDialog();
        return viewModel.Outcome;
    }
}
