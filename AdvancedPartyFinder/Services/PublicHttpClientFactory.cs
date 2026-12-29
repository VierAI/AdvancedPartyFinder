using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using AdvancedPartyFinder.Core.Security;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Provides a shared SSRF-hardened SocketsHttpHandler that validates and pins public IP addresses
/// inside ConnectCallback (preventing DNS rebinding), disables auto-redirects so callers must
/// revalidate every hop, and supplies bounded timeout-enforced response body readers.
/// </summary>
public static class PublicHttpClientFactory
{
    public const string DefaultUserAgent = "AdvancedPartyFinder/0.9.4 (Dalamud)";

    public static SocketsHttpHandler CreatePinnedPublicHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = ConnectToValidatedPublicIpAsync,
        };
    }

    private static async ValueTask<Stream> ConnectToValidatedPublicIpAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (!WebFetchGuard.IsPublicIp(literalIp))
                throw new HttpRequestException($"Blocked connection to non-public IP literal '{host}'.");

            addresses = [literalIp];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
                throw new HttpRequestException($"DNS resolution returned no addresses for '{host}'.");

            foreach (var ip in addresses)
            {
                if (!WebFetchGuard.IsPublicIp(ip))
                    throw new HttpRequestException($"Blocked connection to '{host}': resolved to non-public IP.");
            }
        }

        Exception? lastEx = null;
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                lastEx = ex;
            }
        }

        throw lastEx ?? new HttpRequestException($"Could not connect to any validated public IP for '{host}'.");
    }

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> from an HTTP response body with a strict read timeout.
    /// When <paramref name="failIfExceedsMax"/> is true, throws <see cref="InvalidDataException"/> if the body exceeds the cap;
    /// otherwise truncates cleanly at <paramref name="maxBytes"/>.
    /// </summary>
    public static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        TimeSpan readTimeout,
        CancellationToken ct,
        bool failIfExceedsMax = true)
    {
        if (failIfExceedsMax && content.Headers.ContentLength is { } declaredLen && declaredLen > maxBytes)
            throw new InvalidDataException($"Response Content-Length ({declaredLen}) exceeded limit ({maxBytes} bytes).");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(readTimeout);
        var linkedCt = timeoutCts.Token;

        await using var stream = await content.ReadAsStreamAsync(linkedCt).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, linkedCt).ConfigureAwait(false)) > 0)
        {
            if (total + read > maxBytes)
            {
                if (failIfExceedsMax)
                    throw new InvalidDataException($"Response body exceeded limit ({maxBytes} bytes).");

                var take = maxBytes - total;
                if (take > 0)
                {
                    ms.Write(buffer, 0, take);
                    total += take;
                }

                break;
            }

            ms.Write(buffer, 0, read);
            total += read;
        }

        return ms.ToArray();
    }

    public static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        TimeSpan readTimeout,
        CancellationToken ct,
        bool failIfExceedsMax = true)
    {
        var bytes = await ReadBoundedBytesAsync(content, maxBytes, readTimeout, ct, failIfExceedsMax).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }
}
