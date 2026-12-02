using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Mail.App.Html;

internal static class RemoteMessageImages
{
    internal const int MaxImages = 24;
    private const int MaxImageBytes = 2 * 1024 * 1024;
    private const int MaxRedirects = 4;

    private static readonly IPNetwork[] NonPublicIPv4 = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
        "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
    }.Select(IPNetwork.Parse).ToArray();

    private static readonly IPNetwork GlobalIPv6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] NonPublicIPv6 = new[]
    {
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20",
    }.Select(IPNetwork.Parse).ToArray();

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = ConnectAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    });

    internal static Uri? ParseSource(string source)
    {
        var value = WebUtility.HtmlDecode(source).Trim();
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            value = "https:" + value;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsSupported(uri) ? uri : null;
    }

    internal static async Task<IReadOnlyDictionary<Uri, string>> LoadAsync(
        IEnumerable<Uri> sources, CancellationToken cancellationToken)
    {
        var results = new ConcurrentDictionary<Uri, string>();
        await Parallel.ForEachAsync(sources.Take(MaxImages), new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken,
        }, async (source, token) =>
        {
            if (await DownloadAsync(source, token) is { } dataUrl)
            {
                results[source] = dataUrl;
            }
        });
        return results;
    }

    private static async Task<string?> DownloadAsync(Uri source, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var uri = source;

        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { } location ||
                        !Uri.TryCreate(uri, location, out var next) || !IsSupported(next) ||
                        uri.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
                    {
                        return null;
                    }

                    uri = next;
                    continue;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes ||
                    mediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif" or "image/svg+xml"))
                {
                    return null;
                }

                await response.Content.LoadIntoBufferAsync(MaxImageBytes, token);
                var bytes = await response.Content.ReadAsByteArrayAsync(token);
                return bytes.Length > 0 ? $"data:{mediaType};base64,{Convert.ToBase64String(bytes)}" : null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return null;
    }

    private static bool IsSupported(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            return false;
        }

        var host = uri.DnsSafeHost.TrimEnd('.');
        return IPAddress.TryParse(host, out var address)
            ? IsPublic(address)
            : uri.HostNameType == UriHostNameType.Dns && host.Contains('.') &&
              !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
              !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
              !host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetwork
            ? !NonPublicIPv4.Any(network => network.Contains(address))
            : GlobalIPv6.Contains(address) && !NonPublicIPv6.Any(network => network.Contains(address));
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken);
        // Connect to the checked addresses directly so DNS cannot change between validation and connection.
        foreach (var address in addresses.Where(IsPublic))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, endpoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("No public address was available for the image host.");
    }
}
