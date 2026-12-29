using System.Collections.Concurrent;
using System.Net.Http;
using Dalamud.Plugin.Services;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;
using AdvancedPartyFinder.Core.Security;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Politely fetches and scans venue Carrd pages (*.carrd.co / *.crd.co over HTTPS only) for PlayerSync (PSync),
/// Lightless (LL / MSS-), and Snowcloak (Snow) syncshells and client tags.
/// Arbitrary third-party venue websites are NEVER fetched automatically; they are only fetched when the user
/// explicitly clicks to scan them in the Detail Pane.
/// Uses the shared IP-pinning SocketsHttpHandler (ConnectCallback) with manual redirect revalidation,
/// 256 KB body cap, and strict read timeouts.
/// </summary>
public sealed class VenueWebsiteSyncScraper : IDisposable
{
    private const int MaxCachedUrls = 256;
    private const int MaxHtmlBytes = 256 * 1024;
    private const int MaxRedirects = 3;
    private const int MaxConcurrentFetches = 2;
    private const int PoliteDelayMs = 250;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
    private const string UserAgent = PublicHttpClientFactory.DefaultUserAgent;

    private readonly IPluginLog log;
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource disposeCts = new();
    private readonly SemaphoreSlim fetchGate = new(MaxConcurrentFetches, MaxConcurrentFetches);
    private readonly object sync = new();
    private readonly Dictionary<string, ScrapeEntry> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<(string Url, ScrapeEntry Entry)> backgroundQueue = new();
    private int workerRunning;
    private long completedRevision;

    private sealed class ScrapeEntry
    {
        public bool IsLoading;
        public IReadOnlyList<VenueSyncShell> Shells = Array.Empty<VenueSyncShell>();
        public IReadOnlyList<string> ClientTags = Array.Empty<string>();
        public VenueAddress? Address;
        public string? PageTitle;
    }

    public long CompletedRevision => Interlocked.Read(ref completedRevision);

    public VenueWebsiteSyncScraper(SocketsHttpHandler sharedHandler, IPluginLog log)
    {
        this.log = log;
        this.httpClient = new HttpClient(sharedHandler, disposeHandler: false)
        {
            Timeout = RequestTimeout,
        };
        this.httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        this.httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,text/plain;q=0.9,*/*;q=0.1");
    }

    /// <summary>
    /// Non-blocking cache lookup used during consolidation to fold discovered shells, client tags,
    /// fallback Carrd housing locations, and page title rescue into allVenues.
    /// </summary>
    public WebDirectoryParsers.WebsiteScrapedMetadata? TryGetCachedMetadata(IReadOnlyList<string> venueUrls)
    {
        var candidateUrl = SelectAutoFetchUrl(venueUrls) ?? SelectManualScanUrl(venueUrls);
        if (candidateUrl is null)
            return null;

        lock (sync)
        {
            if (cache.TryGetValue(candidateUrl, out var existing) &&
                !existing.IsLoading &&
                (existing.Shells.Count > 0 ||
                 existing.ClientTags.Count > 0 ||
                 existing.Address is { IsNavigable: true } ||
                 !string.IsNullOrWhiteSpace(existing.PageTitle)))
            {
                return new WebDirectoryParsers.WebsiteScrapedMetadata(
                    existing.Shells,
                    existing.ClientTags,
                    existing.Address,
                    existing.PageTitle);
            }
        }

        return null;
    }

    /// <summary>
    /// Politely queues uncached allowlisted (*.carrd.co / *.crd.co HTTPS) URLs for active venues.
    /// Never auto-fetches arbitrary domains from PF ads.
    /// </summary>
    public void QueueVenues(IReadOnlyList<ConsolidatedVenue> venues, string? priorityVenueKey)
    {
        if (disposeCts.IsCancellationRequested || venues.Count == 0)
            return;

        var queuedAny = false;
        void TryQueueUrl(string? url)
        {
            if (url is null)
                return;

            lock (sync)
            {
                if (cache.ContainsKey(url) || cache.Count >= MaxCachedUrls)
                    return;

                var entry = new ScrapeEntry { IsLoading = true };
                cache[url] = entry;
                backgroundQueue.Enqueue((url, entry));
                queuedAny = true;
            }
        }

        if (!string.IsNullOrEmpty(priorityVenueKey))
        {
            for (var i = 0; i < venues.Count; i++)
            {
                if (string.Equals(venues[i].ConsolidationKey, priorityVenueKey, StringComparison.OrdinalIgnoreCase))
                {
                    TryQueueUrl(SelectAutoFetchUrl(venues[i].Urls));
                    break;
                }
            }
        }

        for (var i = 0; i < venues.Count; i++)
        {
            if (!venues[i].IsWebOnly && venues[i].Urls.Count > 0)
                TryQueueUrl(SelectAutoFetchUrl(venues[i].Urls));
        }

        for (var i = 0; i < venues.Count; i++)
        {
            if (venues[i].IsWebOnly && venues[i].Urls.Count > 0)
                TryQueueUrl(SelectAutoFetchUrl(venues[i].Urls));
        }

        if (queuedAny)
            EnsureBackgroundWorkerStarted();
    }

    /// <summary>
    /// Returns cached shells (auto-fetching ONLY if the venue has an allowlisted *.carrd.co / *.crd.co HTTPS URL).
    /// Non-allowlisted URLs return cached results if previously scanned manually, but are never auto-fetched.
    /// </summary>
    public bool TryGetShells(
        IReadOnlyList<string> venueUrls,
        out IReadOnlyList<VenueSyncShell> shells,
        out bool isScanning)
    {
        shells = Array.Empty<VenueSyncShell>();
        isScanning = false;

        var autoUrl = SelectAutoFetchUrl(venueUrls);
        if (autoUrl is not null)
        {
            lock (sync)
            {
                if (cache.TryGetValue(autoUrl, out var existing))
                {
                    isScanning = existing.IsLoading;
                    shells = existing.Shells;
                    return shells.Count > 0;
                }

                if (disposeCts.IsCancellationRequested)
                    return false;

                if (cache.Count >= MaxCachedUrls)
                    cache.Clear();

                var entry = new ScrapeEntry { IsLoading = true };
                cache[autoUrl] = entry;
                isScanning = true;
                _ = Task.Run(() => ScrapeWithGateAsync(autoUrl, entry, requireAllowlist: true, disposeCts.Token));
                return false;
            }
        }

        var manualUrl = SelectManualScanUrl(venueUrls);
        if (manualUrl is not null)
        {
            lock (sync)
            {
                if (cache.TryGetValue(manualUrl, out var existing))
                {
                    isScanning = existing.IsLoading;
                    shells = existing.Shells;
                    return shells.Count > 0;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns a non-allowlisted HTTPS venue URL eligible for explicit user-clicked scanning,
    /// along with whether it has already been scanned or is currently loading.
    /// </summary>
    public bool TryGetManualScanCandidate(
        IReadOnlyList<string> venueUrls,
        out string? manualUrl,
        out string? manualHost,
        out bool isScanning,
        out bool alreadyScanned)
    {
        manualUrl = null;
        manualHost = null;
        isScanning = false;
        alreadyScanned = false;

        if (SelectAutoFetchUrl(venueUrls) is not null)
            return false;

        var candidate = SelectManualScanUrl(venueUrls);
        if (candidate is null || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return false;

        manualUrl = candidate;
        manualHost = uri.Host;

        lock (sync)
        {
            if (cache.TryGetValue(candidate, out var existing))
            {
                isScanning = existing.IsLoading;
                alreadyScanned = !existing.IsLoading;
            }
        }

        return true;
    }

    /// <summary>
    /// Explicitly triggered by user click in the Detail Pane to scan a non-Carrd HTTPS venue website.
    /// </summary>
    public void RequestManualScan(string rawUrl)
    {
        if (disposeCts.IsCancellationRequested)
            return;

        if (!WebFetchGuard.TryNormalizeManualHttpsUrl(rawUrl, out var uri) || uri is null)
            return;

        var url = uri.AbsoluteUri;
        ScrapeEntry entry;
        lock (sync)
        {
            if (cache.TryGetValue(url, out var existing))
            {
                if (existing.IsLoading)
                    return;
            }

            if (cache.Count >= MaxCachedUrls)
                cache.Clear();

            entry = new ScrapeEntry { IsLoading = true };
            cache[url] = entry;
        }

        _ = Task.Run(() => ScrapeWithGateAsync(url, entry, requireAllowlist: false, disposeCts.Token));
    }

    private void EnsureBackgroundWorkerStarted()
    {
        if (Interlocked.CompareExchange(ref workerRunning, 1, 0) != 0)
            return;

        _ = Task.Run(() => ProcessBackgroundQueueAsync(disposeCts.Token));
    }

    private async Task ProcessBackgroundQueueAsync(CancellationToken ct)
    {
        try
        {
            var inFlight = new List<Task>(MaxConcurrentFetches);
            while (!ct.IsCancellationRequested)
            {
                while (inFlight.Count < MaxConcurrentFetches && backgroundQueue.TryDequeue(out var item))
                {
                    inFlight.Add(ScrapeWithGateAsync(item.Url, item.Entry, requireAllowlist: true, ct));
                    if (PoliteDelayMs > 0)
                        await Task.Delay(PoliteDelayMs, ct).ConfigureAwait(false);
                }

                if (inFlight.Count == 0)
                    break;

                var done = await Task.WhenAny(inFlight).ConfigureAwait(false);
                inFlight.Remove(done);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down
        }
        finally
        {
            Interlocked.Exchange(ref workerRunning, 0);
            if (!disposeCts.IsCancellationRequested && !backgroundQueue.IsEmpty)
                EnsureBackgroundWorkerStarted();
        }
    }

    private async Task ScrapeWithGateAsync(string startUrl, ScrapeEntry entry, bool requireAllowlist, CancellationToken ct)
    {
        var acquired = false;
        try
        {
            await fetchGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            await ScrapeAsync(startUrl, entry, requireAllowlist, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down
        }
        finally
        {
            if (acquired)
                fetchGate.Release();
        }
    }

    private static string? SelectAutoFetchUrl(IReadOnlyList<string> urls)
    {
        for (var i = 0; i < urls.Count; i++)
        {
            if (WebFetchGuard.TryNormalizeAutoFetchUrl(urls[i], out var uri) && uri is not null)
                return uri.AbsoluteUri;
        }

        return null;
    }

    private static string? SelectManualScanUrl(IReadOnlyList<string> urls)
    {
        for (var i = 0; i < urls.Count; i++)
        {
            if (WebFetchGuard.TryNormalizeManualHttpsUrl(urls[i], out var uri) &&
                uri is not null &&
                !WebFetchGuard.IsAutoFetchAllowedUri(uri))
            {
                return uri.AbsoluteUri;
            }
        }

        return null;
    }

    private async Task ScrapeAsync(string startUrl, ScrapeEntry entry, bool requireAllowlist, CancellationToken ct)
    {
        var foundAnything = false;
        try
        {
            if (!Uri.TryCreate(startUrl, UriKind.Absolute, out var currentUri))
                return;

            if (requireAllowlist && !WebFetchGuard.IsAutoFetchAllowedUri(currentUri))
                return;
            if (!requireAllowlist && !WebFetchGuard.IsBasicSafeHttpsUri(currentUri))
                return;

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
                        return;

                    if (!WebFetchGuard.TryValidateRedirectUri(currentUri, loc, requireAllowlist, out var nextUri) || nextUri is null)
                        return;

                    currentUri = nextUri;
                    continue;
                }

                response = resp;
                break;
            }

            if (response is null)
                return;

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                    return;

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType) &&
                    !mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) &&
                    !mediaType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase) &&
                    !mediaType.StartsWith("application/xhtml", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var html = await PublicHttpClientFactory.ReadBoundedStringAsync(
                    response.Content,
                    MaxHtmlBytes,
                    RequestTimeout,
                    ct,
                    failIfExceedsMax: false).ConfigureAwait(false);

                var meta = WebDirectoryParsers.ExtractWebsiteMetadataFromHtml(html);

                lock (sync)
                {
                    entry.Shells = meta.Shells;
                    entry.ClientTags = meta.ClientTags;
                    entry.Address = meta.Address;
                    entry.PageTitle = meta.PageTitle;
                }

                foundAnything = meta.Shells.Count > 0 ||
                                meta.ClientTags.Count > 0 ||
                                meta.Address is { IsNavigable: true } ||
                                !string.IsNullOrWhiteSpace(meta.PageTitle);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            log.Debug(ex, "VenueWebsiteSyncScraper: skipped {Url}", startUrl);
        }
        finally
        {
            lock (sync)
                entry.IsLoading = false;

            if (foundAnything)
                Interlocked.Increment(ref completedRevision);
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

        disposeCts.Dispose();
        fetchGate.Dispose();
        httpClient.Dispose();
    }
}
