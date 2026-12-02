using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mail.Core;
using Mail.Core.Abstractions;

namespace Mail.Infrastructure.Security;

[SupportedOSPlatform("windows")]
public sealed class DpapiCredentialStore : ICredentialStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, string>? _cache;

    public async Task<string?> GetPasswordAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var secrets = await LoadAsync(cancellationToken);
            if (!secrets.TryGetValue(accountId.ToString("D"), out var encrypted))
            {
                return null;
            }

            try
            {
                var bytes = ProtectedData.Unprotect(
                    Convert.FromBase64String(encrypted),
                    null,
                    DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (CryptographicException)
            {
                return null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetPasswordAsync(
        Guid accountId,
        string password,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var secrets = await LoadAsync(cancellationToken);
            var bytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(password),
                null,
                DataProtectionScope.CurrentUser);
            secrets[accountId.ToString("D")] = Convert.ToBase64String(bytes);
            await SaveAsync(secrets, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeletePasswordAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var secrets = await LoadAsync(cancellationToken);
            if (secrets.Remove(accountId.ToString("D")))
            {
                await SaveAsync(secrets, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null)
        {
            return _cache;
        }

        if (!File.Exists(AppPaths.SecretsPath))
        {
            _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return _cache;
        }

        try
        {
            await using var stream = File.OpenRead(AppPaths.SecretsPath);
            _cache = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream, cancellationToken: cancellationToken)
                     ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _cache = new Dictionary<string, string>(_cache, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        return _cache;
    }

    private static async Task SaveAsync(Dictionary<string, string> secrets, CancellationToken cancellationToken)
    {
        AppPaths.EnsureCreated();
        var temporaryPath = AppPaths.SecretsPath + ".tmp";
        await using (var stream = File.Create(temporaryPath))
        {
            await JsonSerializer.SerializeAsync(stream, secrets, cancellationToken: cancellationToken);
        }

        File.Move(temporaryPath, AppPaths.SecretsPath, overwrite: true);
    }
}
