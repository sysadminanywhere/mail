using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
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
                logging.AddProvider(new RotatingFileLoggerProvider(AppPaths.LogsDirectory));
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton<IMailStore>(_ => new SqliteMailStore());
                services.AddSingleton<ICredentialStore>(_ => OperatingSystem.IsWindows()
                    ? new DpapiCredentialStore() : new SystemCredentialStore());
                services.AddSingleton<MicrosoftMailOAuth>();
                services.AddSingleton<IMailService, ImapMailService>();
                services.AddSingleton<IMailSender, SmtpMailSender>();

                services.AddSingleton<IAccountEditorService, AccountEditorService>();
                services.AddSingleton<IComposeService, ComposeService>();
                services.AddSingleton<IMessageViewerService, MessageViewerService>();

                services.AddSingleton(_ => new ReleaseUpdates(new HttpClient(
                    new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25) }));
                services.AddSingleton<UpdateViewModel>();

                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();

                services.AddTransient<AccountEditorViewModel>();
                services.AddTransient<ComposeViewModel>();
            })
            .Build();

        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
    }

    public static IServiceProvider Services => ((App)Current!)._host.Services;

    public static IClassicDesktopStyleApplicationLifetime Desktop =>
        (IClassicDesktopStyleApplicationLifetime)((App)Current!).ApplicationLifetime!;

    public static Window MainWindow => Desktop.MainWindow!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        ThemeService.Apply(AppSettings.Current.Theme);

        Desktop.MainWindow = _host.Services.GetRequiredService<MainWindow>();
        Desktop.Exit += (_, _) => _host.Dispose();
        base.OnFrameworkInitializationCompleted();
    }

    private async void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logger = _host.Services.GetService<ILogger<App>>();
        logger?.LogError(e.Exception, "Unhandled UI exception");
        WriteCrashLog(e.Exception);
        e.Handled = true;
        await DesktopDialogs.ShowMessageAsync(e.Exception.Message, LocalizationService.Instance["ErrorTitle"]);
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