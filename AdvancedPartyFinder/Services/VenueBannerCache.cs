using System.Collections.Concurrent;
using System.Net.Http;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using AdvancedPartyFinder.Core.Security;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Lazy on-demand HTTPS image loader & LRU cache for venue banners displayed in the Detail Pane.
/// Uses the shared IP-pinning SocketsHttpHandler (ConnectCallback) with manual redirect revalidation,
/// 4 MB cap, pre-decode pixel dimension validation, strict body read timeout, and failed-entry eviction.
/// </summary>
public sealed class VenueBannerCache : IDisposable
{
    private const int MaxCachedBanners = 24;
    private const int MaxImageBytes = 4 * 1024 * 1024;
    private const int MaxRedirects = 3;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FailedEntryTtl = TimeSpan.FromMinutes(5);
    private const string UserAgent = PublicHttpClientFactory.DefaultUserAgent;

    private readonly ITextureProvider textureProvider;
    private readonly IPluginLog log;
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource disposeCts = new();
    private readonly object sync = new();

    private readonly Dictionary<string, CacheEntry> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<IDalamudTextureWrap> pendingDispose = new();
    private long accessCounter;

    private sealed class CacheEntry
    {
        public IDalamudTextureWrap? Wrap;
        public bool IsLoading;
        public bool Failed;
        public DateTimeOffset FailedUtc;
        public long LastAccess;
    }

    public VenueBannerCache(SocketsHttpHandler sharedHandler, ITextureProvider textureProvider, IPluginLog log)
    {
        this.textureProvider = textureProvider;
        this.log = log;
        this.httpClient = new HttpClient(sharedHandler, disposeHandler: false)
        {
            Timeout = RequestTimeout,
        };
        this.httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    public bool TryGetTexture(string? bannerUrl, out IDalamudTextureWrap? texture, out bool isLoading)
    {
        DrainPendingDisposes();

        texture = null;
        isLoading = false;
        if (string.IsNullOrWhiteSpace(bannerUrl) ||
            !Uri.TryCreate(bannerUrl, UriKind.Absolute, out var uri) ||
            !WebFetchGuard.IsBasicSafeHttpsUri(uri))
        {
            return false;
        }

        lock (sync)
        {
            if (cache.TryGetValue(bannerUrl, out var existing))
            {
                if (existing.Failed && (DateTimeOffset.UtcNow - existing.FailedUtc) >= FailedEntryTtl)
                {
                    cache.Remove(bannerUrl);
                }
                else
                {
                    existing.LastAccess = Interlocked.Increment(ref accessCounter);
                    if (existing.Wrap is not null)
                    {
                        texture = existing.Wrap;
                        return true;
                    }

                    isLoading = existing.IsLoading;
                    return false;
                }
            }

            if (disposeCts.IsCancellationRequested)
                return false;

            var entry = new CacheEntry
            {
                IsLoading = true,
                LastAccess = Interlocked.Increment(ref accessCounter),
            };
            cache[bannerUrl] = entry;
            EvictIfNeededLocked();
            isLoading = true;
            _ = Task.Run(() => FetchBannerAsync(uri, entry, disposeCts.Token));
            return false;
        }
    }

    private async Task FetchBannerAsync(Uri startUri, CacheEntry entry, CancellationToken ct)
    {
        try
        {
            var currentUri = startUri;
            HttpResponseMessage? response = null;

            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                using var hopTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hopTimeoutCts.CancelAfter(RequestTimeout);

                var resp = await httpClient.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, hopTimeoutCts.Token).ConfigureAwait(false);
                var status = (int)resp.StatusCode;
                if (status is >= 300 and <= 399 && resp.Headers.Location is { } loc)
                {
                    resp.Dispose();
                    if (hop == MaxRedirects)
                    {
                        MarkFailed(entry);
                        return;
                    }

                    if (!WebFetchGuard.TryValidateRedirectUri(currentUri, loc, requireAutoFetchAllowlist: false, out var nextUri) || nextUri is null)
                    {
                        MarkFailed(entry);
                        return;
                    }

                    currentUri = nextUri;
                    continue;
                }

                response = resp;
                break;
            }

            if (response is null)
            {
                MarkFailed(entry);
                return;
            }

            byte[] bytes;
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    MarkFailed(entry);
                    return;
                }

                bytes = await PublicHttpClientFactory.ReadBoundedBytesAsync(
                    response.Content,
                    MaxImageBytes,
                    RequestTimeout,
                    ct,
                    failIfExceedsMax: true).ConfigureAwait(false);
            }

            if (bytes.Length < 16 || !WebFetchGuard.TryValidateImageDimensions(bytes, out _, out _))
            {
                MarkFailed(entry);
                return;
            }

            var wrap = await textureProvider.CreateFromImageAsync(bytes, $"APF_Banner_{startUri.AbsoluteUri.GetHashCode():X}", ct).ConfigureAwait(false);
            if (disposeCts.IsCancellationRequested)
            {
                pendingDispose.Enqueue(wrap);
                return;
            }

            lock (sync)
            {
                entry.Wrap = wrap;
                entry.IsLoading = false;
                entry.Failed = false;
                entry.LastAccess = Interlocked.Increment(ref accessCounter);
                EvictIfNeededLocked();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            log.Debug(ex, "VenueBannerCache: could not load banner {Url}", startUri.AbsoluteUri);
            MarkFailed(entry);
        }
    }

    private void MarkFailed(CacheEntry entry)
    {
        lock (sync)
        {
            entry.IsLoading = false;
            entry.Failed = true;
            entry.FailedUtc = DateTimeOffset.UtcNow;
            EvictIfNeededLocked();
        }
    }

    private void EvictIfNeededLocked()
    {
        var now = DateTimeOffset.UtcNow;

        // First expire stale failed entries so failures never linger indefinitely
        List<string>? expiredFailed = null;
        foreach (var kv in cache)
        {
            if (kv.Value.Failed && !kv.Value.IsLoading && (now - kv.Value.FailedUtc) >= FailedEntryTtl)
            {
                expiredFailed ??= [];
                expiredFailed.Add(kv.Key);
            }
        }

        if (expiredFailed is not null)
        {
            foreach (var key in expiredFailed)
                cache.Remove(key);
        }

        // Enforce MaxCachedBanners: evict failed entries first, then oldest valid entries
        while (cache.Count > MaxCachedBanners)
        {
            string? candidateKey = null;
            var candidateIsFailed = false;
            var oldestAccess = long.MaxValue;

            foreach (var kv in cache)
            {
                if (kv.Value.IsLoading)
                    continue;

                if (kv.Value.Failed)
                {
                    if (!candidateIsFailed || kv.Value.LastAccess < oldestAccess)
                    {
                        candidateIsFailed = true;
                        oldestAccess = kv.Value.LastAccess;
                        candidateKey = kv.Key;
                    }
                }
                else if (!candidateIsFailed && kv.Value.LastAccess < oldestAccess)
                {
                    oldestAccess = kv.Value.LastAccess;
                    candidateKey = kv.Key;
                }
            }

            if (candidateKey is null)
                break;

            if (cache.Remove(candidateKey, out var removed) && removed.Wrap is not null)
                pendingDispose.Enqueue(removed.Wrap);
        }
    }

    private void DrainPendingDisposes()
    {
        while (pendingDispose.TryDequeue(out var wrap))
        {
            try
            {
                wrap.Dispose();
            }
            catch
            {
                // Ignore disposal races
            }
        }
    }

    public void Dispose()
    {
        try
        {
            disposeCts.Cancel();
        }
        catch
        {
            // Ignore
        }

        lock (sync)
        {
            foreach (var entry in cache.Values)
            {
                if (entry.Wrap is not null)
                    pendingDispose.Enqueue(entry.Wrap);
            }

            cache.Clear();
        }

        DrainPendingDisposes();
        disposeCts.Dispose();
        httpClient.Dispose();
    }
}
