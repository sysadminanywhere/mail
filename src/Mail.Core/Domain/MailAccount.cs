namespace Mail.Core.Domain;

public sealed class MailAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string DisplayName { get; set; } = string.Empty;

    public string EmailAddress { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string ImapHost { get; set; } = string.Empty;

    public int ImapPort { get; set; } = 993;

    public string SmtpHost { get; set; } = string.Empty;

    public int SmtpPort { get; set; } = 465;

    public bool ImapUseSsl { get; set; } = true;

    public bool SmtpUseSsl { get; set; } = true;

    public string Color { get; set; } = "#0078D4";
    public string Signature { get; set; } = string.Empty;

    public string? SignatureRtf { get; set; }

    public Guid? MicrosoftClientId { get; set; }

    public bool IsEnabled { get; set; } = true;

    public bool CheckMailOnStartup { get; set; } = true;

    public bool CheckMailPeriodically { get; set; } = true;

    public int CheckMailIntervalMinutes { get; set; } = 10;

    public bool UseImapIdle { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string Initials
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(DisplayName) ? EmailAddress : DisplayName;
            if (string.IsNullOrWhiteSpace(name))
            {
                return "?";
            }

            var parts = name.Split([' ', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return string.Concat(parts[0][0], parts[1][0]).ToUpperInvariant();
            }

            return name[..1].ToUpperInvariant();
        }
    }
}
