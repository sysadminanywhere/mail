using Mail.App.Localization;

namespace Mail.App.ViewModels;

public sealed class ProviderPreset
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string ImapHost { get; init; } = string.Empty;

    public int ImapPort { get; init; } = 993;

    public bool ImapUseSsl { get; init; } = true;

    public string SmtpHost { get; init; } = string.Empty;

    public int SmtpPort { get; init; } = 465;

    public bool SmtpUseSsl { get; init; } = true;

    public bool SupportsMicrosoftOAuth => Id is "outlook" or "microsoft365";
    public bool HasServers => !string.IsNullOrEmpty(ImapHost);

    public static ProviderPreset[] CreateAll() =>
    [
        new()
        {
            Id = "custom",
            Name = LocalizationService.Instance["ProviderCustom"],
        },
        new()
        {
            Id = "gmail",
            Name = "Gmail",
            ImapHost = "imap.gmail.com",
            ImapPort = 993,
            ImapUseSsl = true,
            SmtpHost = "smtp.gmail.com",
            SmtpPort = 465,
            SmtpUseSsl = true,
        },
        new()
        {
            Id = "outlook",
            Name = "Outlook.com",
            ImapHost = "outlook.office365.com",
            SmtpHost = "smtp-mail.outlook.com",
            SmtpPort = 587,
            SmtpUseSsl = false,
        },
        new()
        {
            Id = "microsoft365",
            Name = "Microsoft 365",
            ImapHost = "outlook.office365.com",
            SmtpHost = "smtp.office365.com",
            SmtpPort = 587,
            SmtpUseSsl = false,
        },
        new()
        {
            Id = "yandex",
            Name = LocalizationService.Instance["ProviderYandex"],
            ImapHost = "imap.yandex.ru",
            ImapPort = 993,
            ImapUseSsl = true,
            SmtpHost = "smtp.yandex.ru",
            SmtpPort = 465,
            SmtpUseSsl = true,
        },
        new()
        {
            Id = "mailru",
            Name = "Mail.ru",
            ImapHost = "imap.mail.ru",
            ImapPort = 993,
            ImapUseSsl = true,
            SmtpHost = "smtp.mail.ru",
            SmtpPort = 465,
            SmtpUseSsl = true,
        },
    ];

    public static ProviderPreset? MatchEmail(IEnumerable<ProviderPreset> providers, string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1)
        {
            return null;
        }

        var domain = email[(at + 1)..].Trim().ToLowerInvariant();
        return domain switch
        {
            "gmail.com" or "googlemail.com" => Find(providers, "gmail"),
            "outlook.com" or "outlook.ru" or "hotmail.com" or "live.com" or "msn.com" => Find(providers, "outlook"),
            "yandex.ru" or "yandex.com" or "ya.ru" or "yandex.by" or "yandex.kz" => Find(providers, "yandex"),
            "mail.ru" or "inbox.ru" or "list.ru" or "bk.ru" or "internet.ru" => Find(providers, "mailru"),
            _ => null,
        };
    }

    public static ProviderPreset? MatchHosts(IEnumerable<ProviderPreset> providers, string imapHost, string smtpHost)
    {
        var matches = providers.Where(p => p.HasServers);
        return matches.FirstOrDefault(p => string.Equals(p.SmtpHost, smtpHost, StringComparison.OrdinalIgnoreCase))
            ?? matches.FirstOrDefault(p => string.Equals(p.ImapHost, imapHost, StringComparison.OrdinalIgnoreCase));
    }

    private static ProviderPreset? Find(IEnumerable<ProviderPreset> providers, string id) =>
        providers.FirstOrDefault(p => p.Id == id);
}
