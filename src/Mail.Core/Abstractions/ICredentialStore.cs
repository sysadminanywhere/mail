namespace Mail.Core.Abstractions;

/// <summary>Stores account passwords encrypted with the current Windows user's DPAPI key.</summary>
public interface ICredentialStore
{
    Task<string?> GetPasswordAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task SetPasswordAsync(Guid accountId, string password, CancellationToken cancellationToken = default);

    Task DeletePasswordAsync(Guid accountId, CancellationToken cancellationToken = default);
}
