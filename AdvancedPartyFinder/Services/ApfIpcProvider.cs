using AdvancedPartyFinder.Core.Parsing;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Read-only Dalamud IPC exposing APF's deterministic housing-address parser to chat plugins.
/// Contract:
///   "APF.ApiVersion"                 Func&lt;int&gt; -> 1
///   "APF.ParseHousingAddresses.V1"   Func&lt;string, string?, List&lt;(int Start, int Length, string DisplayLabel, string LifestreamArgs)&gt;&gt;
/// </summary>
public sealed class ApfIpcProvider : IDisposable
{
    public const int ApiVersion = 1;
    public const string ApiVersionChannel = "APF.ApiVersion";
    public const string ParseHousingAddressesChannel = "APF.ParseHousingAddresses.V1";

    private readonly IPluginLog log;
    private readonly ICallGateProvider<int> apiVersionProvider;
    private readonly ICallGateProvider<string, string?, List<(int Start, int Length, string DisplayLabel, string LifestreamArgs)>> parseProvider;

    public ApfIpcProvider(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.log = log;
        apiVersionProvider = pluginInterface.GetIpcProvider<int>(ApiVersionChannel);
        parseProvider = pluginInterface.GetIpcProvider<string, string?, List<(int Start, int Length, string DisplayLabel, string LifestreamArgs)>>(ParseHousingAddressesChannel);

        try
        {
            apiVersionProvider.RegisterFunc(GetApiVersion);
            parseProvider.RegisterFunc(ParseHousingAddresses);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Could not register Advanced Party Finder IPC providers");
        }
    }

    private static int GetApiVersion() => ApiVersion;

    private List<(int Start, int Length, string DisplayLabel, string LifestreamArgs)> ParseHousingAddresses(string text, string? fallbackWorld)
    {
        var results = new List<(int Start, int Length, string DisplayLabel, string LifestreamArgs)>();
        try
        {
            if (string.IsNullOrEmpty(text))
                return results;

            foreach (var span in HousingAddressSpanFinder.Find(text, fallbackWorld))
            {
                if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > text.Length || string.IsNullOrWhiteSpace(span.LifestreamArgs))
                    continue;
                if (results.Count > 0)
                {
                    var prev = results[^1];
                    if (span.Start < prev.Start + prev.Length)
                        continue;
                }

                results.Add((span.Start, span.Length, span.DisplayLabel, span.LifestreamArgs));
            }
        }
        catch (Exception ex)
        {
            log.Debug(ex, "APF.ParseHousingAddresses.V1 failed; returning no addresses");
            results.Clear();
        }

        return results;
    }

    public void Dispose()
    {
        try
        {
            apiVersionProvider.UnregisterFunc();
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Could not unregister {Channel}", ApiVersionChannel);
        }

        try
        {
            parseProvider.UnregisterFunc();
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Could not unregister {Channel}", ParseHousingAddressesChannel);
        }
    }
}

