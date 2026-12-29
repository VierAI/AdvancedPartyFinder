using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Services;

/// <summary>
/// Integrates with NightmareXIV's Lifestream plugin via Dalamud IPC, with clipboard fallback,
/// short-TTL caching, and automatic 2-step world-hop -> outdoor aetheryte teleport chaining.
/// </summary>
public sealed class LifestreamBridge : IDisposable
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IFramework framework;
    private readonly IObjectTable objectTable;
    private readonly ICondition condition;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;

    private readonly ICallGateSubscriber<string, object?> executeCommand;
    private readonly ICallGateSubscriber<bool> isBusy;
    private readonly ICallGateSubscriber<object?> abort;

    private DateTimeOffset lastInstalledCheckUtc = DateTimeOffset.MinValue;
    private bool cachedInstalled;
    private DateTimeOffset lastBusyCheckUtc = DateTimeOffset.MinValue;
    private bool cachedBusy;

    private string? pendingOutdoorWorld;
    private string? pendingOutdoorAetheryte;
    private DateTimeOffset pendingOutdoorStartedUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastPendingTickUtc = DateTimeOffset.MinValue;

    public string LastStatusMessage { get; private set; } = string.Empty;
    public DateTimeOffset LastStatusUtc { get; private set; } = DateTimeOffset.MinValue;

    public LifestreamBridge(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IObjectTable objectTable,
        ICondition condition,
        IChatGui chatGui,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.framework = framework;
        this.objectTable = objectTable;
        this.condition = condition;
        this.chatGui = chatGui;
        this.log = log;

        this.executeCommand = pluginInterface.GetIpcSubscriber<string, object?>("Lifestream.ExecuteCommand");
        this.isBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        this.abort = pluginInterface.GetIpcSubscriber<object?>("Lifestream.Abort");

        this.framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        ClearPendingOutdoor();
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
        if (pendingOutdoorAetheryte is not null)
            return true;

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
        SetStatus("Hold Ctrl and click location to travel via Lifestream.");

    public bool TravelTo(VenueAddress address)
    {
        if (!address.IsNavigable)
        {
            SetStatus("Venue does not have a complete navigable address.");
            return false;
        }

        ClearPendingOutdoor();
        lastInstalledCheckUtc = DateTimeOffset.MinValue;
        lastBusyCheckUtc = DateTimeOffset.MinValue;

        if (!IsLifestreamInstalled)
        {
            CopyCommand(address);
            SetStatus($"Lifestream not installed; copied '{address.ToLifestreamCommand()}' to clipboard.");
            return false;
        }

        if (address.IsOutdoor)
            return TravelToOutdoor(address);

        var args = address.ToLifestreamArguments();
        if (string.IsNullOrWhiteSpace(args))
        {
            SetStatus("Could not build Lifestream arguments for this address.");
            return false;
        }

        try
        {
            log.Information("Invoking Lifestream.ExecuteCommand(\"{Args}\")", args);
            executeCommand.InvokeAction(args);
            var roomHint = address.Room is > 0 ? $" (enter FC Room {address.Room} inside)" : string.Empty;
            var lmHint = !string.IsNullOrWhiteSpace(address.Landmark) ? $" ({address.Landmark})" : string.Empty;
            SetStatus($"Sent to Lifestream: /li {args}{lmHint}{roomHint}");
            chatGui.Print($"[Advanced Party Finder] Traveling via Lifestream: /li {args}{lmHint}{roomHint}");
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

    private bool TravelToOutdoor(VenueAddress address)
    {
        var targetWorld = address.World.Trim();
        var aetheryte = address.LifestreamAetheryte!.Trim();
        var currentWorld = objectTable.LocalPlayer?.CurrentWorld.ValueNullable?.Name.ExtractText()?.Trim() ?? string.Empty;

        try
        {
            if (!string.IsNullOrEmpty(currentWorld) &&
                string.Equals(currentWorld, targetWorld, StringComparison.OrdinalIgnoreCase))
            {
                log.Information("Invoking Lifestream.ExecuteCommand(\"{Aetheryte}\") on current world {World}", aetheryte, currentWorld);
                executeCommand.InvokeAction(aetheryte);
                SetStatus($"Teleporting via Lifestream: /li {aetheryte}");
                chatGui.Print($"[Advanced Party Finder] Teleporting via Lifestream: /li {aetheryte}");
                return true;
            }

            log.Information("Invoking Lifestream world-hop to {World}, chaining outdoor aetheryte '{Aetheryte}'", targetWorld, aetheryte);
            executeCommand.InvokeAction(targetWorld);
            pendingOutdoorWorld = targetWorld;
            pendingOutdoorAetheryte = aetheryte;
            pendingOutdoorStartedUtc = DateTimeOffset.UtcNow;
            SetStatus($"Traveling to {targetWorld}, then auto-teleporting to {aetheryte}...");
            chatGui.Print($"[Advanced Party Finder] Traveling to {targetWorld}, then auto-teleporting to {aetheryte}...");
            return true;
        }
        catch (Exception ex)
        {
            log.Error(ex, "Lifestream outdoor travel failed for {World} -> {Aetheryte}", targetWorld, aetheryte);
            ClearPendingOutdoor();
            CopyCommand(address);
            SetStatus($"Lifestream IPC failed; copied '{address.ToLifestreamCommand()}' to clipboard.");
            return false;
        }
    }

    private void OnFrameworkUpdate(IFramework fw)
    {
        if (pendingOutdoorAetheryte is null || pendingOutdoorWorld is null)
            return;

        var now = DateTimeOffset.UtcNow;
        if ((now - lastPendingTickUtc).TotalSeconds < 1.2)
            return;
        lastPendingTickUtc = now;

        // Expire after 4.5 minutes if world/DC travel was cancelled or stalled
        if ((now - pendingOutdoorStartedUtc).TotalMinutes > 4.5)
        {
            ClearPendingOutdoor();
            return;
        }

        // Wait at least 3s after dispatching world travel so Lifestream enters busy state
        if ((now - pendingOutdoorStartedUtc).TotalSeconds < 3.0)
            return;

        if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51])
            return;

        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer == null)
            return;

        var currentWorld = localPlayer.CurrentWorld.ValueNullable?.Name.ExtractText()?.Trim() ?? string.Empty;
        if (!string.Equals(currentWorld, pendingOutdoorWorld, StringComparison.OrdinalIgnoreCase))
            return;

        // Verify Lifestream itself is idle before issuing the follow-up aetheryte teleport
        bool lsBusy;
        try
        {
            lsBusy = isBusy.InvokeFunc();
        }
        catch
        {
            lsBusy = false;
        }

        if (lsBusy)
            return;

        var aetheryte = pendingOutdoorAetheryte;
        ClearPendingOutdoor();

        try
        {
            log.Information("Arrived on {World}; invoking chained Lifestream.ExecuteCommand(\"{Aetheryte}\")", currentWorld, aetheryte);
            executeCommand.InvokeAction(aetheryte);
            SetStatus($"Arrived on {currentWorld} — teleporting to {aetheryte}...");
            chatGui.Print($"[Advanced Party Finder] Arrived on {currentWorld} — teleporting to {aetheryte}!");
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Chained outdoor teleport to '{Aetheryte}' failed", aetheryte);
        }
    }

    public void AbortTravel()
    {
        ClearPendingOutdoor();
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

    private void ClearPendingOutdoor()
    {
        pendingOutdoorWorld = null;
        pendingOutdoorAetheryte = null;
        pendingOutdoorStartedUtc = DateTimeOffset.MinValue;
    }

    public void CopyLocation(VenueAddress address)
    {
        var args = address.IsOutdoor ? address.DisplayString : address.ToLifestreamArguments();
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
        if (address.IsOutdoor)
            return address.ToLifestreamCommand();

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
