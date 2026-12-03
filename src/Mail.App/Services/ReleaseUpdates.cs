using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Mail.App.Services;

public sealed class ReleaseUpdates(HttpClient client) : IDisposable
{
    private const string Repository = "sysadminanywhere/mail";
    private const long MaximumInstallerSize = 512 * 1024 * 1024;

    private static readonly Uri ReleasesApi = new($"https://api.github.com/repos/{Repository}/releases?per_page=50");

    public async Task<ReleaseUpdate?> CheckAsync(UpdateVersion current, string installerSuffix, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
        request.Headers.UserAgent.ParseAdd("Mail-Desktop-Update");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var releases = await response.Content.ReadFromJsonAsync<GitHubRelease[]>(cancellationToken) ?? [];

        ReleaseUpdate? newest = null;
        foreach (var release in releases)
        {
            if (release.Draft || release.Prerelease || !UpdateVersion.TryParseTag(release.Tag, out var version) ||
                version.CompareTo(newest?.Version ?? current) <= 0)
                continue;

            var filename = $"Mail-{version.Version}-{installerSuffix}";
            var asset = release.Assets?.FirstOrDefault(candidate => candidate.Name == filename && candidate.State == "uploaded");
            if (asset is null || asset.Size <= 0 || asset.Size > MaximumInstallerSize ||
                asset.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                !digest[7..].All(Uri.IsHexDigit))
                continue;

            var url = new Uri($"https://github.com/{Repository}/releases/download/{release.Tag}/{filename}");
            newest = new ReleaseUpdate(version, filename, url, asset.Size, digest[7..]);
        }

        return newest;
    }

    public async Task<FileInfo> DownloadAsync(
        ReleaseUpdate update, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        if (update.FileName != Path.GetFileName(update.FileName) || update.Size <= 0 ||
            update.Size > MaximumInstallerSize || update.Sha256.Length != 64 || !update.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid update asset metadata.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("mail-update-");
        var path = Path.Combine(directory.FullName, update.FileName);
        try
        {
            using var response = await GetInstallerAsync(update.Url, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != update.Size)
                throw new InvalidDataException("The update size does not match the release.");

            await using var source = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, useAsync: true);
            var buffer = new byte[64 * 1024];
            long total = 0;
            var percentage = -1;
            int read;
            while ((read = await source.ReadAsync(buffer, token)) != 0)
            {
                total += read;
                if (total > update.Size)
                    throw new InvalidDataException("The update is larger than advertised.");

                await destination.WriteAsync(buffer.AsMemory(0, read), token);
                hash.AppendData(buffer, 0, read);
                var next = (int)(100 * total / update.Size);
                if (percentage != next)
                    progress?.Report(percentage = next);
            }

            var actual = hash.GetHashAndReset();
            if (total != update.Size || !CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(update.Sha256)))
                throw new InvalidDataException("The update did not pass its SHA-256 integrity check.");

            return new FileInfo(path);
        }
        catch
        {
            try
            {
                File.Delete(path);
                directory.Delete();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public static string? InstallerSuffix() => (RuntimeInformation.OSArchitecture, RuntimeInformation.ProcessArchitecture) switch
    {
        (Architecture.X64 or Architecture.Arm64, Architecture.X64) when OperatingSystem.IsWindows() => "win-x64-setup.exe",
        (Architecture.Arm64, _) when OperatingSystem.IsMacOS() => "osx-arm64.pkg",
        (Architecture.X64, _) when OperatingSystem.IsMacOS() => "osx-x64.pkg",
        (Architecture.X64, _) when OperatingSystem.IsLinux() && File.Exists("/usr/bin/dpkg") => "linux-x64.deb",
        _ => null,
    };

    private async Task<HttpResponseMessage> GetInstallerAsync(Uri address, CancellationToken cancellationToken)
    {
        for (var redirects = 0; redirects < 5; redirects++)
        {
            if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || address.UserInfo.Length != 0 ||
                address.IdnHost is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("The installer download points outside GitHub.");

            var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;

            using (response)
            {
                var location = response.Headers.Location ?? throw new InvalidDataException("The installer redirect has no destination.");
                address = new Uri(address, location);
            }
        }

        throw new InvalidDataException("Too many installer download redirects.");
    }

    public void Dispose() => client.Dispose();

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease, GitHubAsset[]? Assets);

    private sealed record GitHubAsset(string? Name, string? State, long Size, string? Digest);
}

public sealed record ReleaseUpdate(UpdateVersion Version, string FileName, Uri Url, long Size, string Sha256);
