using System.Net.Mail;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Localization;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Security;

namespace Mail.App.ViewModels;

public sealed partial class AccountEditorViewModel : ObservableObject
{
    private readonly IMailStore _store;
    private readonly ICredentialStore _credentials;
    private readonly IMailService _mailService;
    private readonly MicrosoftMailOAuth _microsoftOAuth;
    private MicrosoftMailOAuth.Session? _microsoftSession;
    private CancellationTokenSource? _signInCancellation;
    private Guid _accountId;
    private MailAccount? _original;
    private bool _suppressProviderReset;
    private bool _providerChosenManually;
    private bool _requiresNewPassword;

    public AccountEditorViewModel(
        IMailStore store,
        ICredentialStore credentials,
        IMailService mailService,
        MicrosoftMailOAuth microsoftOAuth)
    {
        _store = store;
        _credentials = credentials;
        _mailService = mailService;
        _microsoftOAuth = microsoftOAuth;
    }

    public event EventHandler<bool>? RequestClose;

    public ProviderPreset[] Providers { get; } = ProviderPreset.CreateAll();

    [ObservableProperty]
    private ProviderPreset? selectedProvider;

    public string[] ColorOptions { get; } =
    [
        "#0078D4", "#2B579A", "#0F7B6C", "#498205", "#8764B8",
        "#C239B3", "#D13438", "#CA5010", "#8E562E", "#69797E",
    ];

    [ObservableProperty]
    private string title = string.Empty;

    [ObservableProperty]
    private bool isNew = true;

    [ObservableProperty]
    private string displayName = string.Empty;

    [ObservableProperty]
    private string emailAddress = string.Empty;

    [ObservableProperty]
    private string userName = string.Empty;

    [ObservableProperty]
    private string password = string.Empty;

    [ObservableProperty]
    private string passwordHint = string.Empty;

    [ObservableProperty]
    private bool useMicrosoftOAuth;

    [ObservableProperty]
    private string microsoftClientId = string.Empty;

    [ObservableProperty]
    private string imapHost = string.Empty;

    [ObservableProperty]
    private int imapPort = 993;

    [ObservableProperty]
    private bool imapUseSsl = true;

    [ObservableProperty]
    private string smtpHost = string.Empty;

    [ObservableProperty]
    private int smtpPort = 465;

    [ObservableProperty]
    private bool smtpUseSsl = true;

    [ObservableProperty]
    private bool checkMailOnStartup = true;

    [ObservableProperty]
    private bool checkMailPeriodically = true;

    [ObservableProperty]
    private decimal? checkMailIntervalMinutes = 10;

    [ObservableProperty]
    private bool useImapIdle = true;

    [ObservableProperty]
    private string color = "#0078D4";

    [ObservableProperty]
    private string signature = string.Empty;

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool hasStatus;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    [ObservableProperty]
    private InfoBarSeverity statusSeverity = InfoBarSeverity.Informational;

    public string? SignatureRtf { get; set; }

    public MailAccount? SavedAccount { get; private set; }

    public void Load(MailAccount? account)
    {
        _original = account;
        _accountId = account?.Id ?? Guid.NewGuid();
        _microsoftSession = null;
        UseMicrosoftOAuth = account?.MicrosoftClientId is not null;
        MicrosoftClientId = account?.MicrosoftClientId?.ToString("D") ?? string.Empty;
        IsNew = account is null;
        CheckMailOnStartup = account?.CheckMailOnStartup ?? true;
        CheckMailPeriodically = account?.CheckMailPeriodically ?? true;
        CheckMailIntervalMinutes = account?.CheckMailIntervalMinutes ?? 10;
        UseImapIdle = account?.UseImapIdle ?? true;
        _providerChosenManually = false;
        _requiresNewPassword = IsNew;
        Title = LocalizationService.Instance[IsNew ? "AddAccountTitle" : "EditAccountTitle"];
        PasswordHint = LocalizationService.Instance[IsNew ? "PasswordHint" : "PasswordKeepHint"];

        if (account is null)
        {
            ResetAccountFields();
            ApplyServerDefaults(Providers[0]);
        }
        else
        {
            DisplayName = account.DisplayName;
            EmailAddress = account.EmailAddress;
            UserName = account.UserName;
            Password = string.Empty;
            ImapHost = account.ImapHost;
            ImapPort = account.ImapPort;
            ImapUseSsl = account.ImapUseSsl;
            SmtpHost = account.SmtpHost;
            SmtpPort = account.SmtpPort;
            SmtpUseSsl = account.SmtpUseSsl;
            Color = account.Color;
            Signature = account.Signature;
            SignatureRtf = account.SignatureRtf;
        }

        var matched = account is null
            ? Providers[0]
            : ProviderPreset.MatchHosts(Providers, account.ImapHost, account.SmtpHost) ?? Providers[0];
        SelectProviderWithoutReset(matched);

        HasStatus = false;
        StatusMessage = string.Empty;
        SavedAccount = null;
    }

    [RelayCommand]
    private async Task SignInWithMicrosoftAsync()
    {
        if (IsBusy || !UseMicrosoftOAuth)
            return;

        var account = BuildAccount();
        if (!Validate(account))
            return;

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _signInCancellation = cancellation;
        IsBusy = true;
        ShowStatus(LocalizationService.Instance["MicrosoftSignInPending"], InfoBarSeverity.Informational);
        try
        {
            _microsoftSession = await _microsoftOAuth.SignInAsync(account, cancellation.Token);
            ShowStatus(LocalizationService.Instance["MicrosoftSignInComplete"], InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ShowError(LocalizationService.Instance["MicrosoftSignInCanceled"]);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _signInCancellation = null;
            IsBusy = false;
        }
    }

    internal void CancelPendingSignIn() => _signInCancellation?.Cancel();

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        var account = BuildAccount();
        if (!Validate(account))
        {
            return;
        }

        IsBusy = true;
        ShowStatus(LocalizationService.Instance["Testing"], InfoBarSeverity.Informational);

        try
        {
            string? credential;
            if (UseMicrosoftOAuth)
            {
                credential = _microsoftSession is { } session && session.Matches(account) && session.ExpiresOn > DateTimeOffset.UtcNow
                    ? session.AccessToken
                    : await _microsoftOAuth.GetAccessTokenAsync(account, CancellationToken.None);
            }
            else
            {
                credential = !string.IsNullOrEmpty(Password) || _requiresNewPassword
                    ? Password
                    : await _credentials.GetPasswordAsync(account.Id);
            }

            if (string.IsNullOrEmpty(credential))
            {
                ShowError(LocalizationService.Instance["AccountPasswordRequired"]);
                return;
            }

            var result = await _mailService.TestAccountAsync(account, credential);
            if (result.Success)
            {
                ShowStatus(LocalizationService.Instance["ConnectionOk"], InfoBarSeverity.Success);
            }
            else
            {
                ShowStatus(
                    $"{LocalizationService.Instance["ConnectionFailed"]}: {result.Error}",
                    InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var account = BuildAccount();
        if (!Validate(account))
        {
            return;
        }

        if (!UseMicrosoftOAuth && _requiresNewPassword && string.IsNullOrEmpty(Password))
        {
            ShowError(LocalizationService.Instance["AccountPasswordRequired"]);
            return;
        }

        IsBusy = true;
        try
        {
            if (UseMicrosoftOAuth)
            {
                if (_microsoftSession is { } session && session.Matches(account))
                    await _microsoftOAuth.SaveSessionAsync(account, session, CancellationToken.None);
                else
                    await _microsoftOAuth.GetAccessTokenAsync(account, CancellationToken.None);
            }
            else if (!string.IsNullOrEmpty(Password))
            {
                await _credentials.SetPasswordAsync(account.Id, Password);
            }
            else
            {
                var existing = await _credentials.GetPasswordAsync(account.Id);
                if (existing is null)
                {
                    ShowError(LocalizationService.Instance["AccountPasswordRequired"]);
                    return;
                }
            }

            await _store.SaveAccountAsync(account);
            SavedAccount = account;
            if (_original is not null)
                await _microsoftOAuth.ForgetSessionAsync(_original, account);

            _microsoftSession = null;
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        if (SavedAccount is not null)
            RequestClose?.Invoke(this, true);
    }

    internal bool CanClose => !IsBusy || _signInCancellation is not null;

    [RelayCommand]
    private void Cancel()
    {
        if (!CanClose)
            return;

        CancelPendingSignIn();
        _microsoftSession = null;
        RequestClose?.Invoke(this, false);
    }

    partial void OnSelectedProviderChanged(ProviderPreset? value)
    {
        if (_suppressProviderReset || value is null)
        {
            return;
        }

        _providerChosenManually = true;
        _requiresNewPassword = true;
        UseMicrosoftOAuth = value.SupportsMicrosoftOAuth;
        _microsoftSession = null;
        PasswordHint = LocalizationService.Instance["PasswordHint"];
        ResetAccountFields();
        ApplyServerDefaults(value);
        HasStatus = false;
        StatusMessage = string.Empty;
    }

    partial void OnEmailAddressChanged(string value)
    {
        if (!IsNew || _providerChosenManually || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (SelectedProvider is not { Id: "custom" })
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(ImapHost) || !string.IsNullOrWhiteSpace(SmtpHost))
        {
            return;
        }

        var match = ProviderPreset.MatchEmail(Providers, value);
        if (match is not null)
        {
            SelectProviderWithoutReset(match);
            ApplyServerDefaults(match);
            UseMicrosoftOAuth = match.SupportsMicrosoftOAuth;
        }
    }

    private void SelectProviderWithoutReset(ProviderPreset preset)
    {
        _suppressProviderReset = true;
        try
        {
            SelectedProvider = preset;
        }
        finally
        {
            _suppressProviderReset = false;
        }
    }

    private void ResetAccountFields()
    {
        DisplayName = string.Empty;
        EmailAddress = string.Empty;
        UserName = string.Empty;
        Password = string.Empty;
        Color = ColorOptions[0];
        Signature = string.Empty;
        SignatureRtf = null;
    }

    private void ApplyServerDefaults(ProviderPreset preset)
    {
        ImapHost = preset.ImapHost;
        ImapPort = preset.ImapPort;
        ImapUseSsl = preset.ImapUseSsl;
        SmtpHost = preset.SmtpHost;
        SmtpPort = preset.SmtpPort;
        SmtpUseSsl = preset.SmtpUseSsl;
    }

    private MailAccount BuildAccount()
    {
        var account = _original is null
            ? new MailAccount { Id = _accountId }
            : new MailAccount
            {
                Id = _original.Id,
                CreatedAt = _original.CreatedAt,
                IsEnabled = _original.IsEnabled,
            };

        account.DisplayName = string.IsNullOrWhiteSpace(DisplayName)
            ? EmailAddress.Trim()
            : DisplayName.Trim();
        account.EmailAddress = EmailAddress.Trim();
        account.UserName = string.IsNullOrWhiteSpace(UserName) ? account.EmailAddress : UserName.Trim();
        account.ImapHost = ImapHost.Trim();
        account.ImapPort = ImapPort;
        account.ImapUseSsl = ImapUseSsl;
        account.SmtpHost = SmtpHost.Trim();
        account.SmtpPort = SmtpPort;
        account.SmtpUseSsl = SmtpUseSsl;
        account.Color = IsValidColor(Color) ? Color : ColorOptions[0];
        account.Signature = SignatureRtf is null ? Signature.Trim() : Signature;
        account.SignatureRtf = SignatureRtf;
        account.CheckMailOnStartup = CheckMailOnStartup;
        account.CheckMailPeriodically = CheckMailPeriodically;
        var interval = CheckMailIntervalMinutes ?? _original?.CheckMailIntervalMinutes ?? 10;
        account.CheckMailIntervalMinutes = (int)Math.Round(Math.Clamp(interval, 1, 1440));
        account.UseImapIdle = UseImapIdle;
        if (UseMicrosoftOAuth && Guid.TryParse(MicrosoftClientId.Trim(), out var clientId) && clientId != Guid.Empty)
            account.MicrosoftClientId = clientId;
        return account;
    }

    private bool Validate(MailAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.EmailAddress)
            || string.IsNullOrWhiteSpace(account.ImapHost)
            || string.IsNullOrWhiteSpace(account.SmtpHost))
        {
            ShowError(LocalizationService.Instance["RequiredFields"]);
            return false;
        }

        if (!IsValidAddress(account.EmailAddress))
        {
            ShowError(LocalizationService.Instance["InvalidEmail"]);
            return false;
        }

        if (UseMicrosoftOAuth && account.MicrosoftClientId is null)
        {
            ShowError(LocalizationService.Instance["MicrosoftClientIdRequired"]);
            return false;
        }

        if (UseMicrosoftOAuth && !MicrosoftMailOAuth.SupportsServers(account))
        {
            ShowError(LocalizationService.Instance["MicrosoftServersRequired"]);
            return false;
        }

        if (account.ImapPort is < 1 or > 65535 || account.SmtpPort is < 1 or > 65535)
        {
            ShowError(LocalizationService.Instance["RequiredFields"]);
            return false;
        }

        return true;
    }

    private void ShowError(string message) => ShowStatus(message, InfoBarSeverity.Error);

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusMessage = message;
        StatusSeverity = severity;
        HasStatus = true;
    }

    private static bool IsValidAddress(string value)
    {
        try
        {
            var parsed = new MailAddress(value);
            return string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase)
                   && parsed.Host.Contains('.');
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsValidColor(string value)
    {
        try
        {
            _ = Avalonia.Media.Color.Parse(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
