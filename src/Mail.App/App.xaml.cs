using System.IO;
using System.Windows;
using System.Windows.Threading;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;
using Mail.App.Views;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Infrastructure.Data;
using Mail.Infrastructure.Mail;
using Mail.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mail.App;

public partial class App : Application
{
    private readonly IHost _host;

    public App()
    {
        AppSettings.Load();
        LocalizationService.Instance.SetLanguage(AppSettings.Current.Language, persist: false);

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddDebug();
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton<IMailStore>(_ => new SqliteMailStore());
                services.AddSingleton<ICredentialStore, DpapiCredentialStore>();
                services.AddSingleton<IMailService, ImapMailService>();
                services.AddSingleton<IMailSender, SmtpMailSender>();

                services.AddSingleton<IAccountEditorService, AccountEditorService>();
                services.AddSingleton<IComposeService, ComposeService>();

                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();

                services.AddTransient<AccountEditorViewModel>();
                services.AddTransient<AccountEditorWindow>();
                services.AddTransient<ComposeViewModel>();
                services.AddTransient<ComposeWindow>();
            })
            .Build();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    public static IServiceProvider Services => ((App)Current)._host.Services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ThemeService.Apply(AppSettings.Current.Theme);

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _host.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logger = _host.Services.GetService<ILogger<App>>();
        logger?.LogError(e.Exception, "Unhandled UI exception");
        WriteCrashLog(e.Exception);

        MessageBox.Show(
            e.Exception.Message,
            LocalizationService.Instance["ErrorTitle"],
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }

    private static void WriteCrashLog(Exception exception)
    {
        try
        {
            AppPaths.EnsureCreated();
            File.AppendAllText(
                Path.Combine(AppPaths.DataDirectory, "crash.log"),
                $"[{DateTimeOffset.Now:O}]{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // Diagnostics must never take the application down.
        }
    }
}
