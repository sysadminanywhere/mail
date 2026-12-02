namespace Mail.Core.Domain;

public sealed record MailConnectionTestResult(bool ImapOk, bool SmtpOk, string? Error)
{
    public bool Success => ImapOk && SmtpOk;
}
