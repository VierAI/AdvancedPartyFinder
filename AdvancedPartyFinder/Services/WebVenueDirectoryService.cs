using System.Net.Http;
using System.Text;
using System.Text.Json;
using Dalamud.Plugin.Services;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Polls public external FFXIV venue directories (ffxivvenues.com REST + Partake.gg GraphQL)
/// asynchronously in the background with polite caching, bounded response sizes, and strict read timeouts.
/// </summary>
public sealed class WebVenueDirectoryService : IDisposable
{
    private const string FfxivVenuesUrl = "https://api.ffxivvenues.com/venue";
    private const string PartakeGraphQlUrl = "https://api.partake.gg/";
    private const int MaxDirectoryResponseBytes = 12 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const string UserAgent = PublicHttpClientFactory.DefaultUserAgent;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinManualRefreshInterval = TimeSpan.FromSeconds(30);

    private static readonly string PartakeQueryJson = JsonSerializer.Serialize(new
    {
        query = "{ activeEvents(game: \"ffxiv\", offset: 0) { id title description location startsAt endsAt updatedAt ageRating isRecurring launchUrl tags attachments locationData { dataCenter server } } events(game: \"ffxiv\", offset: 0, limit: 100) { id title description location startsAt endsAt updatedAt ageRating isRecurring launchUrl tags attachments locationData { dataCenter server } } }",
    });

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource disposeCts = new();
    private readonly object sync = new();

    private IReadOnlyList<WebVenueRecord> cachedRecords = Array.Empty<WebVenueRecord>();
    private DateTimeOffset lastFetchAttemptUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastFetchSuccessUtc = DateTimeOffset.MinValue;
    private int fetchInFlight;
    private long completedRevision;
    private string statusSummary = "Idle (not yet fetched)";

    public WebVenueDirectoryService(SocketsHttpHandler sharedHandler, Configuration config, IPluginLog log)
    {
        this.config = config;
        this.log = log;
        this.httpClient = new HttpClient(sharedHandler, disposeHandler: false)
        {
            Timeout = RequestTimeout,
        };
        this.httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        this.httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
    }

    public long CompletedRevision => Interlocked.Read(ref completedRevision);

    public bool IsFetching => Volatile.Read(ref fetchInFlight) != 0;

    public string StatusSummary
    {
        get
        {
            lock (sync)
                return statusSummary;
        }
    }

    public IReadOnlyList<WebVenueRecord> GetSnapshot()
    {
        if (!config.EnableWebVenueDirectories)
            return Array.Empty<WebVenueRecord>();

        lock (sync)
            return cachedRecords;
    }

    public void EnsureFresh()
    {
        if (!config.EnableWebVenueDirectories)
            return;

        var now = DateTimeOffset.UtcNow;
        lock (sync)
        {
            if (lastFetchSuccessUtc != DateTimeOffset.MinValue && (now - lastFetchSuccessUtc) < CacheTtl)
                return;

            if (lastFetchAttemptUtc != DateTimeOffset.MinValue && (now - lastFetchAttemptUtc) < TimeSpan.FromMinutes(2))
                return;
        }

        StartBackgroundFetch(force: false);
    }

    public void TriggerManualRefresh()
    {
        if (!config.EnableWebVenueDirectories)
            return;

        var now = DateTimeOffset.UtcNow;
        lock (sync)
        {
            if (lastFetchAttemptUtc != DateTimeOffset.MinValue && (now - lastFetchAttemptUtc) < MinManualRefreshInterval)
                return;
        }

        StartBackgroundFetch(force: true);
    }

    private void StartBackgroundFetch(bool force)
    {
        if (disposeCts.IsCancellationRequested)
            return;

        if (Interlocked.CompareExchange(ref fetchInFlight, 1, 0) != 0)
            return;

        lock (sync)
        {
            lastFetchAttemptUtc = DateTimeOffset.UtcNow;
            statusSummary = force ? "Refreshing web directories..." : "Loading web directories...";
        }

        _ = Task.Run(() => FetchAllAsync(disposeCts.Token));
    }

    private async Task FetchAllAsync(CancellationToken ct)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var combined = new List<WebVenueRecord>(512);
            var ffxivCount = 0;
            var partakeCount = 0;
            var errors = new List<string>(2);

            try
            {
                using var reqTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqTimeoutCts.CancelAfter(RequestTimeout);
                using var resp = await httpClient.GetAsync(FfxivVenuesUrl, HttpCompletionOption.ResponseHeadersRead, reqTimeoutCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await PublicHttpClientFactory.ReadBoundedStringAsync(
                    resp.Content,
                    MaxDirectoryResponseBytes,
                    RequestTimeout,
                    ct,
                    failIfExceedsMax: true).ConfigureAwait(false);
                var parsed = WebDirectoryParsers.ParseFfxivVenuesJson(json, now);
                ffxivCount = parsed.Count;
                combined.AddRange(parsed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                errors.Add("ffxivvenues.com unavailable");
                log.Warning(ex, "WebVenueDirectoryService: failed to fetch ffxivvenues.com");
            }

            try
            {
                using var reqTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqTimeoutCts.CancelAfter(RequestTimeout);
                using var req = new HttpRequestMessage(HttpMethod.Post, PartakeGraphQlUrl)
                {
                    Content = new StringContent(PartakeQueryJson, Encoding.UTF8, "application/json"),
                };
                using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqTimeoutCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await PublicHttpClientFactory.ReadBoundedStringAsync(
                    resp.Content,
                    MaxDirectoryResponseBytes,
                    RequestTimeout,
                    ct,
                    failIfExceedsMax: true).ConfigureAwait(false);
                var parsed = WebDirectoryParsers.ParsePartakeEventsJson(json, now);
                partakeCount = parsed.Count;
                combined.AddRange(parsed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                errors.Add("partake.gg unavailable");
                log.Warning(ex, "WebVenueDirectoryService: failed to fetch partake.gg");
            }

            lock (sync)
            {
                if (combined.Count > 0 || errors.Count == 0)
                {
                    cachedRecords = combined;
                    lastFetchSuccessUtc = DateTimeOffset.UtcNow;
                }

                var errorSuffix = errors.Count > 0 ? $" ({string.Join(", ", errors)})" : string.Empty;
                var localTime = DateTimeOffset.Now.ToString("HH:mm");
                statusSummary = $"Loaded {ffxivCount} FFXIV Venues + {partakeCount} Partake events @ {localTime}{errorSuffix}";
            }

            Interlocked.Increment(ref completedRevision);
        }
        finally
        {
            Interlocked.Exchange(ref fetchInFlight, 0);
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
            // Ignore cancellation race during shutdown
        }

        disposeCts.Dispose();
        httpClient.Dispose();
    }
}
