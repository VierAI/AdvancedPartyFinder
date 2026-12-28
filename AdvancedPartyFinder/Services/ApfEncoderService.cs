using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.ML.OnnxRuntime;
using AdvancedPartyFinder.Core.Ml;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Non-blocking background batched ONNX inference service for trial-v3c.
/// Caches predictions by normalized description so MainWindow.Draw() never blocks on ML inference.
/// </summary>
public sealed class ApfEncoderService : IEncoderPredictionProvider, IDisposable
{
    private const int MaxBatchSize = 16;
    private const int MaxCacheEntries = 2048;

    private static int dllResolverRegistered;

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly string pluginDir;

    private readonly ConcurrentDictionary<string, EncoderModelPrediction> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> queued = new(StringComparer.Ordinal);
    private readonly Channel<string> workQueue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    private readonly CancellationTokenSource cts = new();
    private readonly Task workerTask;

    private ApfOnnxEncoder? encoder;
    private int readyState; // 0 = loading, 1 = ready, -1 = failed
    private string loadError = string.Empty;
    private long completedRevision;
    private long totalPredicted;
    private double lastBatchMsPerAd;
    private bool disposed;

    public bool IsEnabledAndReady => config.UseMlVenueEncoder && Volatile.Read(ref readyState) == 1;
    public long CompletedRevision => Interlocked.Read(ref completedRevision);
    public int CachedCount => cache.Count;

    public string StatusSummary
    {
        get
        {
            if (!config.UseMlVenueEncoder)
                return "Disabled (using regex fallback)";

            return Volatile.Read(ref readyState) switch
            {
                1 => lastBatchMsPerAd > 0.01
                    ? $"trial-v3c ready ({cache.Count} cached, {lastBatchMsPerAd:0.0} ms/ad)"
                    : $"trial-v3c ready ({cache.Count} cached)",
                0 => "Loading trial-v3c ONNX model...",
                _ => string.IsNullOrEmpty(loadError)
                    ? "Unavailable (using regex fallback)"
                    : $"Unavailable (regex fallback): {loadError}",
            };
        }
    }

    public ApfEncoderService(
        IDalamudPluginInterface pluginInterface,
        Configuration config,
        IPluginLog log)
    {
        this.config = config;
        this.log = log;
        this.pluginDir = pluginInterface.AssemblyLocation.DirectoryName ?? AppContext.BaseDirectory;

        EnsureNativeDllResolver(this.pluginDir, log);
        this.workerTask = Task.Run(() => WorkerLoopAsync(cts.Token));
    }

    public EncoderModelPrediction? TryGetOrEnqueue(string normalizedDescription)
    {
        if (!IsEnabledAndReady || string.IsNullOrWhiteSpace(normalizedDescription))
            return null;

        if (cache.TryGetValue(normalizedDescription, out var existing))
            return existing;

        if (queued.TryAdd(normalizedDescription, 0))
            workQueue.Writer.TryWrite(normalizedDescription);

        return null;
    }

    public void ClearCache()
    {
        cache.Clear();
        queued.Clear();
        Interlocked.Increment(ref completedRevision);
    }

    private static void EnsureNativeDllResolver(string pluginDir, IPluginLog log)
    {
        if (Interlocked.Exchange(ref dllResolverRegistered, 1) != 0)
            return;

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, (libraryName, assembly, searchPath) =>
            {
                if (!libraryName.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
                    return IntPtr.Zero;

                var directPath = Path.Combine(pluginDir, "onnxruntime.dll");
                if (File.Exists(directPath) && NativeLibrary.TryLoad(directPath, out var handle))
                    return handle;

                var ridPath = Path.Combine(pluginDir, "runtimes", "win-x64", "native", "onnxruntime.dll");
                if (File.Exists(ridPath) && NativeLibrary.TryLoad(ridPath, out handle))
                    return handle;

                return IntPtr.Zero;
            });
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Could not register custom onnxruntime DllImportResolver (may already be set)");
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            var modelDir = Path.Combine(pluginDir, "Assets", "Encoder");
            var sw = Stopwatch.StartNew();
            encoder = new ApfOnnxEncoder(modelDir, intraOpThreads: 2, interOpThreads: 1);
            sw.Stop();
            Volatile.Write(ref readyState, 1);
            Interlocked.Increment(ref completedRevision);
            log.Information("Loaded APF ONNX encoder ({Schema}) from {Dir} in {Ms} ms", encoder.SchemaVersion, modelDir, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            loadError = ex.Message;
            Volatile.Write(ref readyState, -1);
            log.Warning(ex, "APF ONNX encoder unavailable; falling back to deterministic regex parser");
            return;
        }

        var batch = new List<string>(MaxBatchSize);
        var reader = workQueue.Reader;

        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < MaxBatchSize && reader.TryRead(out var text))
                {
                    if (!cache.ContainsKey(text))
                        batch.Add(text);
                    else
                        queued.TryRemove(text, out _);
                }

                if (batch.Count == 0)
                    continue;

                try
                {
                    var sw = Stopwatch.StartNew();
                    var preds = encoder.PredictBatch(batch);
                    sw.Stop();

                    if (cache.Count > MaxCacheEntries)
                    {
                        var dropCount = cache.Count - (MaxCacheEntries / 2);
                        foreach (var key in cache.Keys)
                        {
                            cache.TryRemove(key, out _);
                            if (--dropCount <= 0)
                                break;
                        }
                    }

                    for (var i = 0; i < batch.Count; i++)
                    {
                        cache[batch[i]] = preds[i];
                        queued.TryRemove(batch[i], out _);
                    }

                    Interlocked.Add(ref totalPredicted, batch.Count);
                    lastBatchMsPerAd = sw.Elapsed.TotalMilliseconds / batch.Count;
                    Interlocked.Increment(ref completedRevision);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    foreach (var t in batch)
                        queued.TryRemove(t, out _);
                    log.Warning(ex, "APF ONNX batch inference failed for {Count} ads", batch.Count);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        workQueue.Writer.TryComplete();
        cts.Cancel();

        try
        {
            workerTask.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Ignore shutdown timeout
        }

        encoder?.Dispose();
        encoder = null;
        cts.Dispose();
    }
}
