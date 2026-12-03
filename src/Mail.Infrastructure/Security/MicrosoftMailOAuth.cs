using System.Security.Cryptography;
using System.Text;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using MailKit.Security;
using Microsoft.Identity.Client;
using Microsoft.Extensions.Logging;

namespace Mail.Infrastructure.Security;

public sealed class MicrosoftMailOAuth(ICredentialStore credentials, ILogger<MicrosoftMailOAuth>? logger = null)
{
    private static readonly string[] Scopes =
    [
        "https://outlook.office.com/IMAP.AccessAsUser.All",
        "https://outlook.office.com/SMTP.Send",
    ];

    private const string SignInRequired = "Sign in with Microsoft again in account settings.";
    private readonly SemaphoreSlim _cacheGate = new(1, 1);

    public static bool SupportsServers(MailAccount account) =>
        account.ImapHost.Equals("outlook.office365.com", StringComparison.OrdinalIgnoreCase) &&
        account.ImapPort == 993 && account.ImapUseSsl &&
        (account.SmtpHost.Equals("smtp.office365.com", StringComparison.OrdinalIgnoreCase) ||
         account.SmtpHost.Equals("smtp-mail.outlook.com", StringComparison.OrdinalIgnoreCase)) &&
        account.SmtpPort == 587 && !account.SmtpUseSsl;

    private static Guid CacheKey(MailAccount account)
    {
        var key = $"Mail.MicrosoftOAuth:{account.Id:D}:{account.MicrosoftClientId:D}:{account.UserName.ToUpperInvariant()}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    public async Task<Session> SignInAsync(MailAccount account, CancellationToken cancellationToken)
    {
        var client = CreateClient(account);
        var key = CacheKey(account);
        string? cache = null;
        client.UserTokenCache.SetAfterAccess(args =>
        {
            if (args.HasStateChanged)
                cache = Convert.ToBase64String(args.TokenCache.SerializeMsalV3());
        });

        try
        {
            var result = await client.AcquireTokenInteractive(Scopes)
                .WithUseEmbeddedWebView(false)
                .WithLoginHint(account.UserName)
                .ExecuteAsync(cancellationToken);
            if (!MatchesAccount(result.Account, account))
                throw new InvalidOperationException("The selected Microsoft account does not match the account username.");

            return new Session(key, result.AccessToken, result.ExpiresOn,
                cache ?? throw new InvalidOperationException(SignInRequired));
        }
        catch (MsalException ex)
        {
            throw new InvalidOperationException($"Microsoft sign-in failed ({ex.ErrorCode}).");
        }
    }

    public async Task SaveSessionAsync(MailAccount account, Session session, CancellationToken cancellationToken)
    {
        var key = CacheKey(account);
        if (session.Key != key)
            throw new InvalidOperationException(SignInRequired);

        await _cacheGate.WaitAsync(cancellationToken);
        try
        {
            await credentials.SetPasswordAsync(key, session.Cache, cancellationToken);
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    public async Task ForgetSessionAsync(MailAccount account, MailAccount? replacement = null)
    {
        if (account.MicrosoftClientId is null)
            return;

        var key = CacheKey(account);
        if (replacement?.MicrosoftClientId is not null && key == CacheKey(replacement))
            return;

        await _cacheGate.WaitAsync();
        try
        {
            await credentials.DeletePasswordAsync(key);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not remove a retired Microsoft credential cache for account {AccountId}", account.Id);
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    public async Task<string> GetAccessTokenAsync(MailAccount account, CancellationToken cancellationToken)
    {
        var client = CreateClient(account);
        var key = CacheKey(account);
        await _cacheGate.WaitAsync(cancellationToken);
        try
        {
            var cache = await credentials.GetPasswordAsync(key, cancellationToken);
            if (string.IsNullOrEmpty(cache))
                throw new InvalidOperationException(SignInRequired);

            var bytes = Convert.FromBase64String(cache);
            string? updated = null;
            client.UserTokenCache.SetBeforeAccess(args => args.TokenCache.DeserializeMsalV3(bytes, shouldClearExistingCache: true));
            client.UserTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                    updated = Convert.ToBase64String(args.TokenCache.SerializeMsalV3());
            });
            var identity = (await client.GetAccountsAsync()).FirstOrDefault(candidate => MatchesAccount(candidate, account))
                ?? throw new InvalidOperationException(SignInRequired);

            var result = await client.AcquireTokenSilent(Scopes, identity).ExecuteAsync(cancellationToken);
            if (updated is not null)
                await credentials.SetPasswordAsync(key, updated, cancellationToken);

            return result.AccessToken;
        }
        catch (MsalUiRequiredException)
        {
            throw new InvalidOperationException(SignInRequired);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException(SignInRequired);
        }
        catch (MsalException ex)
        {
            throw new InvalidOperationException($"Microsoft token refresh failed ({ex.ErrorCode}).");
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    public static Task AuthenticateAsync(MailKit.IMailService client, MailAccount account, string credential,
        CancellationToken cancellationToken)
    {
        if (account.MicrosoftClientId is null)
            return client.AuthenticateAsync(account.UserName, credential, cancellationToken);

        ValidateServers(account);
        return client.AuthenticateAsync(new SaslMechanismOAuth2(account.UserName, credential), cancellationToken);
    }

    private static IPublicClientApplication CreateClient(MailAccount account)
    {
        ValidateServers(account);
        var clientId = account.MicrosoftClientId ?? throw new InvalidOperationException("A Microsoft application ID is required.");
        return PublicClientApplicationBuilder.Create(clientId.ToString("D"))
            .WithAuthority(AzureCloudInstance.AzurePublic, AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
            .WithRedirectUri("http://localhost")
            .Build();
    }

    private static bool MatchesAccount(IAccount? identity, MailAccount account) =>
        string.Equals(identity?.Username, account.UserName, StringComparison.OrdinalIgnoreCase);

    private static void ValidateServers(MailAccount account)
    {
        if (!SupportsServers(account))
            throw new InvalidOperationException("Microsoft OAuth requires the Outlook or Microsoft 365 mail servers.");
    }

    // Keep an interactive session in memory until the account editor is saved.
    public sealed class Session
    {
        internal Session(Guid key, string accessToken, DateTimeOffset expiresOn, string cache)
        {
            Key = key;
            AccessToken = accessToken;
            ExpiresOn = expiresOn;
            Cache = cache;
        }

        internal Guid Key { get; }
        internal string Cache { get; }
        public string AccessToken { get; }
        public DateTimeOffset ExpiresOn { get; }

        public bool Matches(MailAccount account) => account.MicrosoftClientId is not null && Key == CacheKey(account);
    }
}
