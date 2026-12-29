using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AdvancedPartyFinder.Core.Security;

/// <summary>
/// Pure security validation helpers for outbound venue web fetching:
/// - Strict HTTPS subdomain allowlist (*.carrd.co / *.crd.co) for background auto-fetch
/// - Redirect hop revalidation (no scheme downgrade, no off-allowlist redirects)
/// - Public IP validation (blocks loopback, RFC1918, CGNAT, link-local, 224.0.0.0/3 multicast/reserved, IPv6 non-public)
/// - Pre-decode image pixel dimension validation (blocks decompression bombs)
/// </summary>
public static class WebFetchGuard
{
    public const int DefaultMaxImageWidth = 4096;
    public const int DefaultMaxImageHeight = 4096;
    public const long DefaultMaxImagePixels = 16_777_216; // 16 MP

    private static readonly string[] AutoFetchAllowedSuffixes = [".carrd.co", ".crd.co"];

    private static readonly HashSet<string> SkippedManualScanHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord.gg", "discord.com", "discordapp.com", "discordapp.net",
        "ffxivvenues.com", "api.ffxivvenues.com", "images.ffxivvenues.com",
        "partake.gg", "api.partake.gg",
        "twitch.tv", "www.twitch.tv",
        "youtube.com", "www.youtube.com", "youtu.be",
        "twitter.com", "www.twitter.com", "x.com", "www.x.com", "bsky.app",
        "instagram.com", "www.instagram.com", "tiktok.com", "www.tiktok.com",
        "imgur.com", "i.imgur.com",
        "spotify.com", "open.spotify.com", "soundcloud.com", "mixcloud.com",
    };

    /// <summary>
    /// Returns true ONLY if <paramref name="uri"/> is an HTTPS URI targeting a subdomain of carrd.co or crd.co
    /// on the default HTTPS port, with no userinfo, loopback, or UNC path.
    /// </summary>
    public static bool IsAutoFetchAllowedUri(Uri? uri)
    {
        if (!IsBasicSafeHttpsUri(uri))
            return false;

        var host = NormalizeHost(uri!);
        if (string.IsNullOrEmpty(host) || IPAddress.TryParse(host, out _))
            return false;

        foreach (var suffix in AutoFetchAllowedSuffixes)
        {
            if (IsValidSubdomainOf(host, suffix))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Normalizes a raw URL string from a PF ad or web directory for background auto-fetching.
    /// Accepts scheme-less strings (upgrades to https://) or https:// URLs ONLY if the parsed host
    /// is a valid subdomain of .carrd.co or .crd.co. Rejects explicit http:// or any other host.
    /// </summary>
    public static bool TryNormalizeAutoFetchUrl(string? raw, out Uri? normalizedUri)
    {
        normalizedUri = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = $"https://{trimmed}";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!IsAutoFetchAllowedUri(uri))
            return false;

        normalizedUri = uri;
        return true;
    }

    /// <summary>
    /// Normalizes a non-allowlisted venue website URL for explicit user-clicked scanning.
    /// Enforces HTTPS, default port, no userinfo/loopback/UNC, and skips known social/media hosts.
    /// </summary>
    public static bool TryNormalizeManualHttpsUrl(string? raw, out Uri? normalizedUri)
    {
        normalizedUri = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = $"https://{trimmed}";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!IsBasicSafeHttpsUri(uri))
            return false;

        var host = NormalizeHost(uri);
        if (string.IsNullOrEmpty(host) || SkippedManualScanHosts.Contains(host))
            return false;

        normalizedUri = uri;
        return true;
    }

    /// <summary>
    /// Validates a redirect Location header against the current URI.
    /// Never downgrades from HTTPS, rejects loopback/UNC/userinfo/non-default ports,
    /// and when <paramref name="requireAutoFetchAllowlist"/> is true rejects any redirect off *.carrd.co / *.crd.co.
    /// </summary>
    public static bool TryValidateRedirectUri(
        Uri currentUri,
        Uri locationHeader,
        bool requireAutoFetchAllowlist,
        out Uri? nextUri)
    {
        nextUri = null;
        if (currentUri is null || locationHeader is null)
            return false;

        Uri resolved;
        try
        {
            resolved = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(currentUri, locationHeader);
        }
        catch
        {
            return false;
        }

        if (!IsBasicSafeHttpsUri(resolved))
            return false;

        if (requireAutoFetchAllowlist && !IsAutoFetchAllowedUri(resolved))
            return false;

        nextUri = resolved;
        return true;
    }

    public static bool IsBasicSafeHttpsUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(uri.Host) ||
            uri.IsLoopback ||
            uri.IsUnc ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (!uri.IsDefaultPort && uri.Port != 443)
            return false;

        return true;
    }

    /// <summary>
    /// Returns true ONLY if <paramref name="ip"/> is a globally routable public unicast IPv4 or IPv6 address.
    /// Blocks loopback, unspecified, RFC1918 private, CGNAT, link-local, 224.0.0.0/3 (multicast + reserved/broadcast),
    /// and non-public IPv6 ranges (including IPv4-mapped IPv6).
    /// </summary>
    public static bool IsPublicIp(IPAddress ip)
    {
        if (ip is null)
            return false;

        if (IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip))
            return false;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return false;                              // 0.0.0.0/8 unspecified
            if (b[0] == 10) return false;                             // 10.0.0.0/8 private
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return false; // 100.64.0.0/10 CGNAT
            if (b[0] == 127) return false;                            // 127.0.0.0/8 loopback
            if (b[0] == 169 && b[1] == 254) return false;             // 169.254.0.0/16 link-local / metadata
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return false; // 172.16.0.0/12 private
            if (b[0] == 192 && b[1] == 168) return false;             // 192.168.0.0/16 private
            if (b[0] >= 224) return false;                            // 224.0.0.0/3 multicast (224/4) + reserved/broadcast (240/4)
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
                return false;

            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false; // fc00::/7 unique local
            if (b[0] == 0xFF) return false;          // ff00::/8 multicast
            return true;
        }

        return false;
    }

    /// <summary>
    /// Parses image headers (PNG, JPEG, GIF, WebP, BMP) before decoding and enforces strict pixel dimension bounds
    /// to prevent memory-exhausting decompression bombs.
    /// </summary>
    public static bool TryValidateImageDimensions(
        ReadOnlySpan<byte> data,
        out int width,
        out int height,
        int maxWidth = DefaultMaxImageWidth,
        int maxHeight = DefaultMaxImageHeight,
        long maxPixels = DefaultMaxImagePixels)
    {
        width = 0;
        height = 0;

        if (!TryReadImageDimensions(data, out width, out height))
            return false;

        if (width <= 0 || height <= 0)
            return false;

        if (width > maxWidth || height > maxHeight)
            return false;

        if ((long)width * height > maxPixels)
            return false;

        return true;
    }

    private static bool TryReadImageDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (data.Length < 10)
            return false;

        // PNG: 8-byte signature + IHDR chunk (length 13 + "IHDR" + 4-byte BE width + 4-byte BE height)
        if (data.Length >= 24 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A &&
            data[12] == (byte)'I' && data[13] == (byte)'H' && data[14] == (byte)'D' && data[15] == (byte)'R')
        {
            width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
            return width > 0 && height > 0;
        }

        // GIF: "GIF87a" or "GIF89a" + 2-byte LE width + 2-byte LE height
        if (data.Length >= 10 &&
            data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' &&
            data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a')
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
            return width > 0 && height > 0;
        }

        // WebP: "RIFF" + 4-byte size + "WEBP" + chunk ("VP8 ", "VP8L", "VP8X")
        if (data.Length >= 30 &&
            data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8')
            {
                if (data[15] == (byte)'X') // VP8X extended
                {
                    width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
                    height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
                    return width > 0 && height > 0;
                }

                if (data[15] == (byte)'L' && data[20] == 0x2F) // VP8L lossless
                {
                    var bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
                    width = (int)(bits & 0x3FFF) + 1;
                    height = (int)((bits >> 14) & 0x3FFF) + 1;
                    return width > 0 && height > 0;
                }

                if (data[15] == (byte)' ' && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A) // VP8 lossy
                {
                    width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
                    height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
                    return width > 0 && height > 0;
                }
            }

            return false;
        }

        // BMP: "BM" + 14-byte header + DIB header (width @ 18, height @ 22)
        if (data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14, 4));
            if (dibSize >= 40)
            {
                width = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
                var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
                if (rawHeight == int.MinValue)
                    return false;
                height = Math.Abs(rawHeight);
                return width > 0 && height > 0;
            }

            return false;
        }

        // JPEG: SOI (FF D8) -> scan markers for SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            var offset = 2;
            while (offset + 4 <= data.Length)
            {
                while (offset < data.Length && data[offset] != 0xFF)
                    offset++;
                while (offset < data.Length && data[offset] == 0xFF)
                    offset++;

                if (offset >= data.Length)
                    return false;

                var marker = data[offset++];
                if (marker == 0xD9 || marker == 0xDA) // EOI or SOS
                    return false;

                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) // standalone markers
                    continue;

                if (offset + 2 > data.Length)
                    return false;

                var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
                if (segLen < 2 || offset + segLen > data.Length)
                    return false;

                var isSof = (marker >= 0xC0 && marker <= 0xC3) ||
                            (marker >= 0xC5 && marker <= 0xC7) ||
                            (marker >= 0xC9 && marker <= 0xCB) ||
                            (marker >= 0xCD && marker <= 0xCF);
                if (isSof)
                {
                    if (segLen < 7)
                        return false;

                    height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 3, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 5, 2));
                    return width > 0 && height > 0;
                }

                offset += segLen;
            }
        }

        return false;
    }

    private static string NormalizeHost(Uri uri)
    {
        var rawHost = !string.IsNullOrEmpty(uri.IdnHost) ? uri.IdnHost : uri.Host;
        return rawHost.Trim().TrimEnd('.').ToLowerInvariant();
    }

    private static bool IsValidSubdomainOf(string host, string suffix)
    {
        if (!host.EndsWith(suffix, StringComparison.Ordinal) || host.Length <= suffix.Length)
            return false;

        var prefix = host[..^suffix.Length];
        if (prefix.Length == 0 || prefix[0] == '.' || prefix[^1] == '.' || prefix.Contains("..", StringComparison.Ordinal))
            return false;

        foreach (var ch in prefix)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '.')
                continue;
            return false;
        }

        return true;
    }
}
