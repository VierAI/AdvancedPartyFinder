using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Integrates with NightmareXIV's Lifestream plugin via Dalamud IPC, with clipboard fallback
/// and short-TTL caching to avoid per-frame InstalledPlugins / IPC polling overhead.
/// </summary>
public sealed class LifestreamBridge
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;

    private readonly ICallGateSubscriber<string, object?> executeCommand;
    private readonly ICallGateSubscriber<bool> isBusy;
    private readonly ICallGateSubscriber<object?> abort;

    private DateTimeOffset lastInstalledCheckUtc = DateTimeOffset.MinValue;
    private bool cachedInstalled;
    private DateTimeOffset lastBusyCheckUtc = DateTimeOffset.MinValue;
    private bool cachedBusy;

    public string LastStatusMessage { get; private set; } = string.Empty;
    public DateTimeOffset LastStatusUtc { get; private set; } = DateTimeOffset.MinValue;

    public LifestreamBridge(
        IDalamudPluginInterface pluginInterface,
        IChatGui chatGui,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.chatGui = chatGui;
        this.log = log;

        this.executeCommand = pluginInterface.GetIpcSubscriber<string, object?>("Lifestream.ExecuteCommand");
        this.isBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        this.abort = pluginInterface.GetIpcSubscriber<object?>("Lifestream.Abort");
    }

    public bool IsLifestreamInstalled
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            if ((now - lastInstalledCheckUtc).TotalMilliseconds < 2000)
                return cachedInstalled;

            lastInstalledCheckUtc = now;
            cachedInstalled = pluginInterface.InstalledPlugins.Any(p =>
                p.IsLoaded &&
                string.Equals(p.InternalName, "Lifestream", StringComparison.OrdinalIgnoreCase));
            return cachedInstalled;
        }
    }

    public bool IsLifestreamBusy()
    {
        if (!IsLifestreamInstalled)
            return false;

        var now = DateTimeOffset.UtcNow;
        if ((now - lastBusyCheckUtc).TotalMilliseconds < 500)
            return cachedBusy;

        lastBusyCheckUtc = now;
        try
        {
            cachedBusy = isBusy.InvokeFunc();
            return cachedBusy;
        }
        catch
        {
            cachedBusy = false;
            return false;
        }
    }

    public void NotifyCtrlClickRequired() =>
        SetStatus("Hold Ctrl and click 'Go' to travel via Lifestream.");

    public bool TravelTo(VenueAddress address)
    {
        if (!address.IsNavigable)
        {
            SetStatus("Venue does not have a complete navigable address.");
            return false;
        }

        var args = address.ToLifestreamArguments();
        if (string.IsNullOrWhiteSpace(args))
        {
            SetStatus("Could not build Lifestream arguments for this address.");
            return false;
        }

        lastInstalledCheckUtc = DateTimeOffset.MinValue;
        lastBusyCheckUtc = DateTimeOffset.MinValue;

        if (!IsLifestreamInstalled)
        {
            CopyCommand(address);
            SetStatus($"Lifestream not installed; copied '{address.ToLifestreamCommand()}' to clipboard.");
            return false;
        }

        try
        {
            log.Information("Invoking Lifestream.ExecuteCommand(\"{Args}\")", args);
            executeCommand.InvokeAction(args);
            var roomHint = address.Room is > 0 ? $" (enter FC Room {address.Room} inside)" : string.Empty;
            SetStatus($"Sent to Lifestream: /li {args}{roomHint}");
            chatGui.Print($"[Advanced Party Finder] Traveling via Lifestream: /li {args}{roomHint}");
            return true;
        }
        catch (Exception ex)
        {
            log.Error(ex, "Lifestream.ExecuteCommand failed for args '{Args}'", args);
            CopyCommand(address);
            SetStatus($"Lifestream IPC failed; copied '/li {args}' to clipboard.");
            return false;
        }
    }

    public void AbortTravel()
    {
        if (!IsLifestreamInstalled)
            return;

        lastBusyCheckUtc = DateTimeOffset.MinValue;
        try
        {
            abort.InvokeAction();
            SetStatus("Requested Lifestream abort.");
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Failed to invoke Lifestream.Abort");
        }
    }

    public void CopyLocation(VenueAddress address)
    {
        var args = address.ToLifestreamArguments();
        if (string.IsNullOrWhiteSpace(args))
            return;

        ImGui.SetClipboardText(args);
        SetStatus($"Copied location: {args}");
    }

    public void CopyText(string text, string statusLabel)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        ImGui.SetClipboardText(text);
        SetStatus(statusLabel);
    }

    public void CopyCommand(VenueAddress address, string prefix = "/li")
    {
        var cmd = FormatCommand(address, prefix);
        if (string.IsNullOrEmpty(cmd))
            return;

        ImGui.SetClipboardText(cmd);
        SetStatus($"Copied: {cmd}");
    }

    public static string FormatCommand(VenueAddress address, string prefix = "/li")
    {
        var args = address.ToLifestreamArguments();
        if (string.IsNullOrWhiteSpace(args))
            return string.Empty;

        var cleanPrefix = string.IsNullOrWhiteSpace(prefix) ? "/li" : prefix.Trim();
        return $"{cleanPrefix} {args}";
    }

    private void SetStatus(string message)
    {
        LastStatusMessage = message;
        LastStatusUtc = DateTimeOffset.UtcNow;
    }
}
