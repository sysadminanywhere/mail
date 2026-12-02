namespace Mail.Core.Domain;

/// <summary>A message together with its account and folder, used by the unified inbox.</summary>
public sealed class UnifiedMessage
{
    public required MessageSummary Message { get; init; }

    public required MailAccount Account { get; init; }

    public required MailFolder Folder { get; init; }
}
