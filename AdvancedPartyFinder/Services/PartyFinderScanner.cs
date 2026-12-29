using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Gui.PartyFinder.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Services;

public enum ScanState
{
    Idle,
    OpeningHidden,
    WaitingForBatch,
    AdvancingPage,
    Finishing,
}

/// <summary>
/// Passively captures every Party Finder listing via IPartyFinderGui.ReceiveListing,
/// and supports an on-demand silent multi-page scan with native button clicking + page detection.
/// </summary>
public sealed unsafe class PartyFinderScanner : IDisposable
{
    private static readonly Regex PageRangeRegex = new(@"^\s*(?<start>\d{1,4})\s*[-–]\s*(?<end>\d{1,4})\s*$", RegexOptions.Compiled);
    private static readonly Regex PageFractionRegex = new(@"^\s*(?<cur>\d{1,2})\s*/\s*(?<tot>\d{1,2})\s*$", RegexOptions.Compiled);
    private static readonly Regex BottomCountRegex = new(@"^\s*\d+\s*\(\d+\)\s*$", RegexOptions.Compiled);
    private static readonly Regex DigitsOnlyRegex = new(@"\d+", RegexOptions.Compiled);

    private readonly IPartyFinderGui partyFinderGui;
    private readonly IFramework framework;
    private readonly IGameGui gameGui;
    private readonly IAddonLifecycle addonLifecycle;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly Func<bool>? shouldAutoScanOnLogin;

    private const double RecentlyEndedRetentionSeconds = 15 * 60;
    private const double PostLoginSettleSeconds = 1.5;

    private const uint MaxSystemUiChromeSoundId = 36; // 1..36 = FFXIV UI/system chrome; 37..52 (0x25..0x34) = chat <se.1>..<se.16>
    private const long HiddenActionTailMuteTicks = 120 * TimeSpan.TicksPerMillisecond;

    private delegate byte PlaySoundEffectDelegate(uint effectId, nint soundData1, nint soundData2, byte unk);

    [ThreadStatic]
    private static int hiddenUiSoundMuteDepth;

    [ThreadStatic]
    private static int lifecycleMuteStackDepth;

    private int gameMainThreadId;
    private long suppressUiChromeUntilUtcTicks;
    private Hook<PlaySoundEffectDelegate>? playSoundEffectHook;

    private readonly object cacheLock = new();
    private readonly Dictionary<ulong, RawPfListing> listings = new();
    private readonly Dictionary<ulong, EndedPfListing> recentlyEnded = new();
    private readonly HashSet<ulong> seenOtherIdsThisScan = new();
    private readonly HashSet<int> visitedPageStarts = new();

    private long dataVersion;
    private long lastListingReceivedUtcTicks;
    private DateTimeOffset lastScanStartedUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastScanFinishedUtc = DateTimeOffset.MinValue;
    private DateTimeOffset stateEnteredUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastAdvancePollUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastPruneUtc = DateTimeOffset.UtcNow;

    private volatile int scanState = (int)ScanState.Idle;
    private bool wasNativeOpenBeforeScan;
    private bool hiddenOpenedByUs;
    private int originalCategoryTabIndex = -1;
    private int pagesScannedThisScan;
    private int pageAdvanceAttemptsThisScan;
    private int pageBeforeAdvanceStart;
    private int listingsReceivedThisPage;
    private int listingsReceivedThisScan;
    private int consecutiveStalledAdvances;
    private bool switchedToOtherTabThisScan;
    private bool scanningBackward;
    private bool currentPageAlreadyVisited;
    private bool refreshRetryAttemptedThisPage;
    private bool reopenAfterClosePending;
    private bool reopenAttemptedThisScan;
    private bool wasLoggedIn;
    private bool pendingPostLoginScan;
    private DateTimeOffset postLoginClearSinceUtc = DateTimeOffset.MinValue;

    public event Action<IReadOnlyList<RawPfListing>>? ScanCompleted;

    private ScanState State
    {
        get => (ScanState)scanState;
        set => scanState = (int)value;
    }

    public bool IsScanning => State != ScanState.Idle;
    public bool IsHidingNativeWindow { get; private set; }
    public string StatusText { get; private set; } = "Ready (passive capture active)";

    public DateTimeOffset LastReceiveUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref lastListingReceivedUtcTicks);
            return ticks == 0 ? DateTimeOffset.MinValue : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public DateTimeOffset LastScanActivityUtc
    {
        get
        {
            var latest = LastReceiveUtc;
            if (lastScanFinishedUtc > latest) latest = lastScanFinishedUtc;
            if (lastScanStartedUtc > latest) latest = lastScanStartedUtc;
            return latest;
        }
    }

    public int LastScanListingCount { get; private set; }
    public int LastScanPagesScanned { get; private set; }
    public int LastScanTotalPages { get; private set; }
    public long DataVersion => Interlocked.Read(ref dataVersion);

    public int CachedListingCount
    {
        get
        {
            lock (cacheLock)
                return listings.Count;
        }
    }

    public double CooldownSecondsRemaining
    {
        get
        {
            if (IsScanning)
                return 0;

            var minCooldown = Math.Clamp(config.ScanCooldownSeconds, 5, 60);
            var elapsed = (DateTimeOffset.UtcNow - lastScanFinishedUtc).TotalSeconds;
            return Math.Max(0, minCooldown - elapsed);
        }
    }

    public PartyFinderScanner(
        IPartyFinderGui partyFinderGui,
        IFramework framework,
        IGameGui gameGui,
        IAddonLifecycle addonLifecycle,
        IClientState clientState,
        ICondition condition,
        IPluginLog log,
        Configuration config,
        Func<bool>? shouldAutoScanOnLogin = null,
        IGameInteropProvider? gameInterop = null)
    {
        this.partyFinderGui = partyFinderGui;
        this.framework = framework;
        this.gameGui = gameGui;
        this.addonLifecycle = addonLifecycle;
        this.clientState = clientState;
        this.condition = condition;
        this.log = log;
        this.config = config;
        this.shouldAutoScanOnLogin = shouldAutoScanOnLogin;
        this.wasLoggedIn = clientState.IsLoggedIn;

        if (gameInterop != null)
        {
            try
            {
                var playSeAddr = (nint)UIGlobals.MemberFunctionPointers.PlaySoundEffect;
                if (playSeAddr != nint.Zero)
                {
                    this.playSoundEffectHook = gameInterop.HookFromAddress<PlaySoundEffectDelegate>(playSeAddr, PlaySoundEffectDetour);
                    this.playSoundEffectHook.Enable();
                }
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Could not hook UIGlobals.PlaySoundEffect; relying on OpenSoundEffectId/Close(true) muting");
            }
        }

        this.partyFinderGui.ReceiveListing += OnReceiveListing;
        this.framework.Update += OnFrameworkUpdate;
        // Hide IsVisible only on PreDraw so AddonLookingForGroup runs OnSetup + initial Update cleanly while drawing zero frames.
        // Bracket Pre/Post lifecycle callbacks so any sound triggered inside LookingForGroup while hidden is muted unconditionally.
        this.addonLifecycle.RegisterListener(AddonEvent.PreSetup, "LookingForGroup", OnLookingForGroupMutePre);
        this.addonLifecycle.RegisterListener(AddonEvent.PostSetup, "LookingForGroup", OnLookingForGroupMutePost);
        this.addonLifecycle.RegisterListener(AddonEvent.PreUpdate, "LookingForGroup", OnLookingForGroupMutePre);
        this.addonLifecycle.RegisterListener(AddonEvent.PostUpdate, "LookingForGroup", OnLookingForGroupMutePost);
        this.addonLifecycle.RegisterListener(AddonEvent.PreReceiveEvent, "LookingForGroup", OnLookingForGroupMutePre);
        this.addonLifecycle.RegisterListener(AddonEvent.PostReceiveEvent, "LookingForGroup", OnLookingForGroupMutePost);
        this.addonLifecycle.RegisterListener(AddonEvent.PreDraw, "LookingForGroup", OnLookingForGroupLifecycle);
    }

    public void Dispose()
    {
        CancelScan();
        partyFinderGui.ReceiveListing -= OnReceiveListing;
        framework.Update -= OnFrameworkUpdate;
        addonLifecycle.UnregisterListener(AddonEvent.PreSetup, "LookingForGroup", OnLookingForGroupMutePre);
        addonLifecycle.UnregisterListener(AddonEvent.PostSetup, "LookingForGroup", OnLookingForGroupMutePost);
        addonLifecycle.UnregisterListener(AddonEvent.PreUpdate, "LookingForGroup", OnLookingForGroupMutePre);
        addonLifecycle.UnregisterListener(AddonEvent.PostUpdate, "LookingForGroup", OnLookingForGroupMutePost);
        addonLifecycle.UnregisterListener(AddonEvent.PreReceiveEvent, "LookingForGroup", OnLookingForGroupMutePre);
        addonLifecycle.UnregisterListener(AddonEvent.PostReceiveEvent, "LookingForGroup", OnLookingForGroupMutePost);
        addonLifecycle.UnregisterListener(AddonEvent.PreDraw, "LookingForGroup", OnLookingForGroupLifecycle);
        playSoundEffectHook?.Dispose();
        playSoundEffectHook = null;
    }

    public IReadOnlyList<RawPfListing> GetSnapshot()
    {
        lock (cacheLock)
            return listings.Values.ToList();
    }

    public IReadOnlyList<EndedPfListing> GetRecentlyEndedSnapshot()
    {
        lock (cacheLock)
            return recentlyEnded.Values.ToList();
    }

    public void ClearCache()
    {
        lock (cacheLock)
        {
            listings.Clear();
            recentlyEnded.Clear();
            seenOtherIdsThisScan.Clear();
        }

        Interlocked.Increment(ref dataVersion);
        StatusText = "Cache cleared.";
    }

    public bool TryStartSilentScan()
    {
        if (!clientState.IsLoggedIn)
        {
            StatusText = "Log in to scan Party Finder.";
            return false;
        }

        if (IsScanning)
        {
            StatusText = "Scan already in progress...";
            return false;
        }

        if (CooldownSecondsRemaining > 0.1)
        {
            StatusText = $"Cooldown: wait {CooldownSecondsRemaining:0.0}s before scanning again.";
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        lastScanStartedUtc = now;
        stateEnteredUtc = now;
        lastAdvancePollUtc = DateTimeOffset.MinValue;
        visitedPageStarts.Clear();
        lock (cacheLock)
            seenOtherIdsThisScan.Clear();
        pagesScannedThisScan = 1;
        pageAdvanceAttemptsThisScan = 0;
        pageBeforeAdvanceStart = 0;
        originalCategoryTabIndex = -1;
        Interlocked.Exchange(ref listingsReceivedThisPage, 0);
        Interlocked.Exchange(ref listingsReceivedThisScan, 0);
        consecutiveStalledAdvances = 0;
        switchedToOtherTabThisScan = false;
        scanningBackward = false;
        currentPageAlreadyVisited = false;
        refreshRetryAttemptedThisPage = false;
        reopenAfterClosePending = false;
        reopenAttemptedThisScan = false;
        LastScanTotalPages = 0;

        var addon = GetLookingForGroupAddon();
        wasNativeOpenBeforeScan = addon != null && addon->IsVisible;
        hiddenOpenedByUs = !wasNativeOpenBeforeScan;
        IsHidingNativeWindow = hiddenOpenedByUs && config.SuppressNativePfDuringScan;

        State = ScanState.OpeningHidden;
        StatusText = "Scanning Party Finder...";
        log.Debug("Starting PF scan (wasNativeOpen={WasOpen}, suppress={Suppress})", wasNativeOpenBeforeScan, IsHidingNativeWindow);

        try
        {
            if (addon != null && wasNativeOpenBeforeScan)
            {
                var switched = false;
                if (config.SwitchToOtherTabDuringScan)
                {
                    originalCategoryTabIndex = FindCheckedNonOtherCategoryTabIndex(addon);
                    switchedToOtherTabThisScan = true;
                    switched = TrySelectOtherTab(addon);
                }

                stateEnteredUtc = now;
                lastAdvancePollUtc = now;
                if (switched)
                {
                    State = ScanState.AdvancingPage;
                    StatusText = "Switching to Other tab...";
                }
                else
                {
                    TriggerRefresh(addon, preferAgent: true);
                    State = ScanState.WaitingForBatch;
                    StatusText = "Scanning page 1...";
                }
            }
            else
            {
                var agent = AgentLookingForGroup.Instance();
                if (agent == null)
                {
                    CancelScan("AgentLookingForGroup unavailable.");
                    return false;
                }

                // If a lingering hidden LookingForGroup addon or stuck active agent state exists (e.g. after hours idle),
                // reset via Hide()/Close(true) first because AgentInterface.Show() is a no-op while IsAgentActive() is true.
                if (addon != null && !addon->IsVisible)
                {
                    CloseHiddenAddonAndResetAgent(addon);
                    reopenAfterClosePending = true;
                }
                else
                {
                    using (BeginHiddenUiSoundMute())
                    {
                        if (agent->IsAgentActive())
                            agent->Hide();

                        agent->Show();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "Failed to initiate Party Finder scan");
            CancelScan("Scan failed to start; open PF once manually.");
            return false;
        }

        return true;
    }

    public void CancelScan(string? reason = null)
    {
        var wasScanning = IsScanning;
        var addon = GetLookingForGroupAddon();
        if (hiddenOpenedByUs)
        {
            CloseHiddenAddonAndResetAgent(addon);
        }
        else if (wasNativeOpenBeforeScan && addon != null)
        {
            RestoreOriginalTabIfNeeded(addon);
        }

        IsHidingNativeWindow = false;
        hiddenOpenedByUs = false;
        wasNativeOpenBeforeScan = false;
        originalCategoryTabIndex = -1;
        State = ScanState.Idle;
        if (wasScanning)
            lastScanFinishedUtc = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(reason))
            StatusText = reason;
    }

    public bool TryOpenNativePartyFinder()
    {
        try
        {
            if (IsScanning)
                CancelScan();

            var agent = AgentLookingForGroup.Instance();
            if (agent == null)
                return false;

            var existing = GetLookingForGroupAddon();
            if (agent->IsAgentActive() && (existing == null || !existing->IsVisible))
                agent->Hide();

            agent->Show();
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Failed to open native Party Finder");
            return false;
        }
    }

    public bool TryOpenListingInNativePf(ulong listingId)
    {
        try
        {
            if (IsScanning)
                CancelScan();

            var agent = AgentLookingForGroup.Instance();
            if (agent == null)
                return false;

            if (listingId != 0 && agent->OpenListing(listingId))
                return true;

            agent->Show();
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Failed to open listing {ListingId} in native PF", listingId);
            return false;
        }
    }

    /// <summary>
    /// Locates the bottom-right Refresh button on LookingForGroup and returns its addon-space bounds.
    /// </summary>
    private bool TryFindRefreshButton(
        AtkUnitBase* addon,
        out AtkComponentButton* button,
        out float x,
        out float y,
        out float w,
        out float h,
        List<CollectedNode>? cachedNodes = null)
    {
        button = null;
        x = 0f;
        y = 0f;
        w = 0f;
        h = 0f;

        if (addon == null)
            return false;

        var stopAncestor = IsHidingNativeWindow ? addon->RootNode : null;
        var lfg = (AddonLookingForGroup*)addon;
        if (lfg->RefreshResultsButton != null && lfg->RefreshResultsButton->OwnerNode != null)
        {
            var resNode = &lfg->RefreshResultsButton->OwnerNode->AtkResNode;
            if (IsEffectivelyVisible(resNode, stopAncestor) &&
                TryGetNodeAddonBounds(addon, resNode, out x, out y, out w, out h))
            {
                button = lfg->RefreshResultsButton;
                return true;
            }
        }

        var nodes = cachedNodes ?? CollectNodes(addon, IsHidingNativeWindow);
        var hasPage = TryReadPageInfo(addon, out var pageInfo, nodes);
        TryFindPageArrowButtons(addon, hasPage ? pageInfo : null, out var prevBtn, out var nextBtn, nodes);

        GetRootSize(addon, out var rootW, out var rootH);

        float? countX = null;
        float? countY = null;
        if (lfg->ResultsCountTextNode != null && IsEffectivelyVisible(&lfg->ResultsCountTextNode->AtkResNode, stopAncestor))
        {
            if (TryGetNodeAddonBounds(addon, &lfg->ResultsCountTextNode->AtkResNode, out var cx, out var cy, out var cw, out var ch))
            {
                countX = cx + (cw * 0.5f);
                countY = cy + (ch * 0.5f);
            }
        }

        if (!countX.HasValue)
        {
            foreach (var entry in nodes)
            {
                if (entry.TextNode == null || !entry.IsVisible || entry.AbsY < rootH - 72f)
                    continue;

                var txt = entry.TextNode->NodeText.ExtractText().Trim();
                if (BottomCountRegex.IsMatch(txt))
                {
                    countX = entry.CenterX;
                    countY = entry.CenterY;
                    break;
                }
            }
        }

        CollectedNode? best = null;
        var bestScore = float.MaxValue;

        foreach (var entry in nodes)
        {
            var btn = entry.Button;
            if (btn == null || !entry.IsVisible)
                continue;

            if (btn == prevBtn || btn == nextBtn || btn == lfg->RecruitMembersButton)
                continue;

            if (entry.AbsY < rootH - 70f || entry.AbsX < rootW * 0.45f)
                continue;

            if (entry.Width > 56f || entry.Height > 56f)
                continue;

            float score;
            if (countX.HasValue && countY.HasValue)
            {
                var dx = countX.Value - entry.CenterX;
                var dy = MathF.Abs(entry.CenterY - countY.Value);
                if (dx < -40f || dx > 200f || dy > 36f)
                    continue;

                score = MathF.Abs(dx) + (dy * 2f);
            }
            else
            {
                score = -entry.AbsX;
            }

            if (score < bestScore)
            {
                bestScore = score;
                best = entry;
            }
        }

        if (best is not { } found)
            return false;

        button = found.Button;
        x = found.AbsX;
        y = found.AbsY;
        w = found.Width;
        h = found.Height;
        return true;
    }

    private void OnReceiveListing(IPartyFinderListing listing, IPartyFinderListingEventArgs args)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var id = listing.Id;
            var homeWorld = listing.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
            var currentWorld = listing.CurrentWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
            var isOther = listing.Category == DutyCategory.None;

            lock (cacheLock)
            {
                recentlyEnded.Remove(id);
                if (IsScanning && isOther)
                    seenOtherIdsThisScan.Add(id);

                var firstSeen = listings.TryGetValue(id, out var prev) ? prev.FirstSeenUtc : now;
                listings[id] = new RawPfListing
                {
                    ListingId = id,
                    CreatorName = listing.Name.TextValue,
                    HomeWorld = homeWorld,
                    CurrentWorld = string.IsNullOrEmpty(currentWorld) ? homeWorld : currentWorld,
                    Category = isOther ? "Other" : listing.Category.ToString(),
                    IsOtherCategory = isOther,
                    RawDescription = listing.Description.TextValue,
                    SecondsRemaining = listing.SecondsRemaining,
                    SlotsAvailable = listing.SlotsAvailable,
                    SlotsFilled = (byte)Math.Min(byte.MaxValue, listing.SlotsFilled),
                    FirstSeenUtc = firstSeen,
                    LastSeenUtc = now,
                };
            }

            Interlocked.Exchange(ref lastListingReceivedUtcTicks, now.UtcTicks);
            if (IsScanning)
            {
                Interlocked.Increment(ref listingsReceivedThisPage);
                Interlocked.Increment(ref listingsReceivedThisScan);
            }

            Interlocked.Increment(ref dataVersion);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Error capturing PF listing");
        }
    }

    private void OnLookingForGroupMutePre(AddonEvent type, AddonArgs args)
    {
        Volatile.Write(ref gameMainThreadId, Environment.CurrentManagedThreadId);
        if (!IsHidingNativeWindow || !hiddenOpenedByUs)
            return;

        lifecycleMuteStackDepth++;
        hiddenUiSoundMuteDepth++;
        ExtendHiddenUiChromeTailMute();
    }

    private void OnLookingForGroupMutePost(AddonEvent type, AddonArgs args)
    {
        if (lifecycleMuteStackDepth <= 0)
            return;

        lifecycleMuteStackDepth--;
        if (hiddenUiSoundMuteDepth > 0)
            hiddenUiSoundMuteDepth--;
    }

    private void OnLookingForGroupLifecycle(AddonEvent type, AddonArgs args)
    {
        Volatile.Write(ref gameMainThreadId, Environment.CurrentManagedThreadId);
        if (!IsHidingNativeWindow || !hiddenOpenedByUs)
            return;

        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon == null)
            return;

        addon->IsVisible = false;
    }

    private void ExtendHiddenUiChromeTailMute()
    {
        var until = DateTimeOffset.UtcNow.Ticks + HiddenActionTailMuteTicks;
        Interlocked.Exchange(ref suppressUiChromeUntilUtcTicks, until);
    }

    private HiddenUiSoundMuteScope BeginHiddenUiSoundMute(bool force = false)
    {
        if (force || (IsHidingNativeWindow && hiddenOpenedByUs))
        {
            hiddenUiSoundMuteDepth++;
            ExtendHiddenUiChromeTailMute();
            return new HiddenUiSoundMuteScope(this, true);
        }

        return default;
    }

    private readonly struct HiddenUiSoundMuteScope : IDisposable
    {
        private readonly PartyFinderScanner? owner;
        private readonly bool active;

        public HiddenUiSoundMuteScope(PartyFinderScanner owner, bool active)
        {
            this.owner = owner;
            this.active = active;
        }

        public void Dispose()
        {
            if (active)
            {
                owner?.ExtendHiddenUiChromeTailMute();
                if (hiddenUiSoundMuteDepth > 0)
                    hiddenUiSoundMuteDepth--;
            }
        }
    }

    private byte PlaySoundEffectDetour(uint effectId, nint soundData1, nint soundData2, byte unk)
    {
        if (ShouldSuppressUiSound(effectId))
        {
            log.Debug("[SilentScan] Suppressed hidden PF UI sound effectId={EffectId} (depth={Depth}, state={State})",
                effectId, hiddenUiSoundMuteDepth, State);
            if (soundData1 != nint.Zero)
                *(nint*)soundData1 = nint.Zero;
            if (soundData2 != nint.Zero)
                *(nint*)soundData2 = nint.Zero;
            return 0;
        }

        return playSoundEffectHook!.Original(effectId, soundData1, soundData2, unk);
    }

    private bool ShouldSuppressUiSound(uint effectId)
    {
        // Inside our own synchronous hidden Show/Click/Close/Hide calls or LookingForGroup's own
        // lifecycle callbacks, suppress ALL UI sound IDs unconditionally (ThreadStatic, no thread-ID gate needed).
        if (hiddenUiSoundMuteDepth > 0)
            return true;

        var mainTid = Volatile.Read(ref gameMainThreadId);
        if (mainTid == 0 || Environment.CurrentManagedThreadId != mainTid)
            return false;

        if (effectId is < 1 or > MaxSystemUiChromeSoundId)
            return false;

        // During deferred open/close frames or the 120ms post-action tail after hidden Show/Click/Refresh/Close,
        // suppress system UI chrome IDs (1..36), leaving chat <se.1>..<se.16> (37..52), tells, and DF audio untouched.
        if (IsHidingNativeWindow &&
            hiddenOpenedByUs &&
            State is ScanState.OpeningHidden or ScanState.Finishing)
        {
            return true;
        }

        return DateTimeOffset.UtcNow.Ticks <= Interlocked.Read(ref suppressUiChromeUntilUtcTicks);
    }

    private void OnFrameworkUpdate(IFramework frameworkArg)
    {
        Volatile.Write(ref gameMainThreadId, Environment.CurrentManagedThreadId);
        var now = DateTimeOffset.UtcNow;

        UpdateLoginLifecycle(now);

        // Periodic stale & timer-expired listing cleanup (every 5s so 0:00 timers move promptly to Recently Ended)
        if ((now - lastPruneUtc).TotalSeconds >= 5)
        {
            lastPruneUtc = now;
            PruneStaleListings(now);
        }

        if (State == ScanState.Idle)
        {
            if (pendingPostLoginScan && clientState.IsLoggedIn)
            {
                if (IsBusyLoadingOrCutscene())
                {
                    postLoginClearSinceUtc = DateTimeOffset.MinValue;
                }
                else
                {
                    if (postLoginClearSinceUtc == DateTimeOffset.MinValue)
                        postLoginClearSinceUtc = now;

                    if ((now - postLoginClearSinceUtc).TotalSeconds >= PostLoginSettleSeconds)
                    {
                        pendingPostLoginScan = false;
                        if (shouldAutoScanOnLogin?.Invoke() == true)
                            TryStartSilentScan();
                    }
                }
            }

            return;
        }

        // Hard safety timeout (25s) so multi-page scans cannot block native PF opening for too long
        if ((now - lastScanStartedUtc).TotalSeconds >= 25)
        {
            FinishScan("Scan timed out (partial results kept).");
            return;
        }

        if (!clientState.IsLoggedIn)
        {
            CancelScan("Scan cancelled (logged out).");
            return;
        }

        var addon = GetLookingForGroupAddon();

        switch (State)
        {
            case ScanState.OpeningHidden:
                if (reopenAfterClosePending)
                {
                    if (addon == null || (now - stateEnteredUtc).TotalMilliseconds >= 350)
                    {
                        reopenAfterClosePending = false;
                        var agent = AgentLookingForGroup.Instance();
                        if (agent != null)
                        {
                            using (BeginHiddenUiSoundMute())
                            {
                                if (agent->IsAgentActive())
                                    agent->Hide();
                                agent->Show();
                            }
                        }

                        stateEnteredUtc = now;
                    }

                    break;
                }

                if (addon != null && addon->IsReady)
                {
                    if (IsHidingNativeWindow && hiddenOpenedByUs)
                        addon->IsVisible = false;

                    var switched = false;
                    if (config.SwitchToOtherTabDuringScan && !switchedToOtherTabThisScan)
                    {
                        switchedToOtherTabThisScan = true;
                        switched = TrySelectOtherTab(addon);
                    }

                    stateEnteredUtc = now;
                    lastAdvancePollUtc = now;
                    if (switched)
                    {
                        Interlocked.Exchange(ref listingsReceivedThisPage, 0);
                        pageBeforeAdvanceStart = 0;
                        State = ScanState.AdvancingPage;
                        StatusText = "Switching to Other tab...";
                    }
                    else
                    {
                        // When Other tab was already remembered as checked (switched == false),
                        // explicitly trigger a refresh if Show() did not emit fresh listings yet.
                        if (Volatile.Read(ref listingsReceivedThisScan) == 0)
                            TriggerRefresh(addon, preferAgent: true);

                        State = ScanState.WaitingForBatch;
                        StatusText = "Scanning page 1...";
                    }
                }
                else if (!reopenAttemptedThisScan && (now - stateEnteredUtc).TotalSeconds >= 1.8)
                {
                    reopenAttemptedThisScan = true;
                    CloseHiddenAddonAndResetAgent(addon);
                    reopenAfterClosePending = true;
                    stateEnteredUtc = now;
                }
                else if ((now - stateEnteredUtc).TotalSeconds >= 6.0)
                {
                    FinishScan("LookingForGroup addon did not become ready.");
                }
                break;

            case ScanState.WaitingForBatch:
                if (addon != null && IsHidingNativeWindow && hiddenOpenedByUs)
                    addon->IsVisible = false;

                var timeInState = (now - stateEnteredUtc).TotalMilliseconds;
                var lastRecv = LastReceiveUtc;
                var quietMs = lastRecv == DateTimeOffset.MinValue ? double.MaxValue : (now - lastRecv).TotalMilliseconds;
                var batchCount = Volatile.Read(ref listingsReceivedThisPage);

                if (batchCount == 0 &&
                    !refreshRetryAttemptedThisPage &&
                    timeInState >= 1200 &&
                    addon != null)
                {
                    refreshRetryAttemptedThisPage = true;
                    if (!TriggerRefresh(addon, preferAgent: false) && config.SwitchToOtherTabDuringScan)
                    {
                        var agent = AgentLookingForGroup.Instance();
                        if (agent != null)
                        {
                            using (BeginHiddenUiSoundMute())
                                agent->RequestCategoryListings((byte)OtherCategoryTabIndex);
                        }
                    }
                }

                var maxBatchWaitMs = refreshRetryAttemptedThisPage ? 3200 : 2800;
                var settled = currentPageAlreadyVisited && scanningBackward
                    ? (timeInState >= 500 && (batchCount == 0 || quietMs >= 450)) || timeInState >= 1500
                    : (batchCount > 0 && quietMs >= 600 && timeInState >= 750) || timeInState >= maxBatchWaitMs;

                if (!settled)
                    break;

                List<CollectedNode>? cachedNodes = null;
                PageIndicatorInfo pageInfo = default;
                var hasPageInfo = false;

                AtkComponentButton* prevBtn = null;
                AtkComponentButton* nextBtn = null;
                if (addon != null)
                {
                    hasPageInfo = TryReadPageInfo(addon, out pageInfo);
                    if (!hasPageInfo)
                    {
                        cachedNodes = CollectNodes(addon, IsHidingNativeWindow);
                        hasPageInfo = TryReadPageInfo(addon, out pageInfo, cachedNodes);
                    }

                    TryFindPageArrowButtons(addon, hasPageInfo ? pageInfo : null, out prevBtn, out nextBtn, cachedNodes);
                }

                if (hasPageInfo)
                {
                    visitedPageStarts.Add(pageInfo.RangeStart);
                    pagesScannedThisScan = Math.Max(pagesScannedThisScan, visitedPageStarts.Count);

                    var otherTotal = TryGetOtherTotalCount(addon!);
                    var estFromCount = otherTotal > 0 ? (otherTotal + 49) / 50 : 0;
                    var estFromEnd = pageInfo.IsRangeFormat ? (pageInfo.RangeEnd + 49) / 50 : pageInfo.EstimatedTotalPages;
                    LastScanTotalPages = Math.Max(LastScanTotalPages, Math.Max(estFromCount, Math.Max(estFromEnd, visitedPageStarts.Count)));
                }

                var maxPages = Math.Clamp(config.MaxPagesPerScan, 1, 20);
                var advanced = false;

                if (addon != null && consecutiveStalledAdvances < 2 && pageAdvanceAttemptsThisScan < maxPages * 2)
                {
                    if (!scanningBackward)
                    {
                        var canAdvanceForward = hasPageInfo &&
                                                nextBtn != null &&
                                                nextBtn->IsEnabled &&
                                                (pageInfo.IsRangeFormat || pageInfo.RangeStart < pageInfo.RangeEnd);

                        if (canAdvanceForward &&
                            visitedPageStarts.Count < maxPages &&
                            TryClickButtonSafe(addon, nextBtn))
                        {
                            advanced = true;
                        }
                        else if (hasPageInfo &&
                                 visitedPageStarts.Count > 0 &&
                                 visitedPageStarts.Min() > 1 &&
                                 prevBtn != null &&
                                 prevBtn->IsEnabled &&
                                 visitedPageStarts.Count < maxPages &&
                                 TryClickButtonSafe(addon, prevBtn))
                        {
                            scanningBackward = true;
                            advanced = true;
                        }
                    }
                    else if (hasPageInfo &&
                             pageInfo.RangeStart > 1 &&
                             prevBtn != null &&
                             prevBtn->IsEnabled &&
                             visitedPageStarts.Count < maxPages &&
                             TryClickButtonSafe(addon, prevBtn))
                    {
                        advanced = true;
                    }
                }

                if (advanced)
                {
                    pageBeforeAdvanceStart = hasPageInfo ? pageInfo.RangeStart : 0;
                    pageAdvanceAttemptsThisScan++;
                    Interlocked.Exchange(ref listingsReceivedThisPage, 0);
                    currentPageAlreadyVisited = false;
                    refreshRetryAttemptedThisPage = false;
                    State = ScanState.AdvancingPage;
                    stateEnteredUtc = now;
                    lastAdvancePollUtc = now;

                    var totLabel = LastScanTotalPages > 0 ? $"/{LastScanTotalPages}" : string.Empty;
                    var totalScanCount = Volatile.Read(ref listingsReceivedThisScan);
                    StatusText = $"Scanning page {pagesScannedThisScan}{totLabel} ({totalScanCount} listings)...";
                    break;
                }

                State = ScanState.Finishing;
                stateEnteredUtc = now;
                break;

            case ScanState.AdvancingPage:
                if (addon != null && IsHidingNativeWindow && hiddenOpenedByUs)
                    addon->IsVisible = false;

                var advMs = (now - stateEnteredUtc).TotalMilliseconds;
                if (advMs < 450)
                    break;

                var advBatch = Volatile.Read(ref listingsReceivedThisPage);
                if (advBatch == 0 && advMs < 1600 && (now - lastAdvancePollUtc).TotalMilliseconds < 100)
                    break;

                lastAdvancePollUtc = now;
                PageIndicatorInfo updatedInfo = default;
                var hasUpdatedInfo = addon != null && TryReadPageInfo(addon, out updatedInfo);
                var pageChanged = hasUpdatedInfo &&
                                  pageBeforeAdvanceStart > 0 &&
                                  updatedInfo.RangeStart != pageBeforeAdvanceStart;

                if (pageChanged || advBatch > 0 || advMs >= 1600)
                {
                    if (!pageChanged && advBatch == 0 && pageBeforeAdvanceStart > 0)
                        consecutiveStalledAdvances++;
                    else
                        consecutiveStalledAdvances = 0;

                    currentPageAlreadyVisited = pageChanged && visitedPageStarts.Contains(updatedInfo.RangeStart);
                    State = ScanState.WaitingForBatch;
                    stateEnteredUtc = now;
                }
                break;

            case ScanState.Finishing:
                var pageCount = Math.Max(pagesScannedThisScan, visitedPageStarts.Count);
                LastScanPagesScanned = pageCount;
                var pageSummary = LastScanTotalPages > 0
                    ? $"{pageCount}/{Math.Max(pageCount, LastScanTotalPages)} page(s)"
                    : $"{pageCount} page(s)";
                var finalCount = Volatile.Read(ref listingsReceivedThisScan);
                var isCleanFullOtherSweep = config.SwitchToOtherTabDuringScan &&
                                            consecutiveStalledAdvances < 2 &&
                                            finalCount > 0 &&
                                            (LastScanTotalPages == 0 || pageCount >= LastScanTotalPages);
                FinishScan($"Scan complete: {finalCount} listings across {pageSummary}.", pruneVanishedOther: isCleanFullOtherSweep);
                break;
        }
    }

    private void FinishScan(string message, bool pruneVanishedOther = false)
    {
        var now = DateTimeOffset.UtcNow;
        LastScanListingCount = Volatile.Read(ref listingsReceivedThisScan);
        LastScanPagesScanned = Math.Max(pagesScannedThisScan, visitedPageStarts.Count);

        if (pruneVanishedOther)
            MoveVanishedOtherListingsToRecentlyEnded(now);

        var addon = GetLookingForGroupAddon();
        if (hiddenOpenedByUs)
        {
            CloseHiddenAddonAndResetAgent(addon);
        }
        else if (wasNativeOpenBeforeScan && addon != null)
        {
            RestoreOriginalTabIfNeeded(addon);
        }

        IsHidingNativeWindow = false;
        hiddenOpenedByUs = false;
        wasNativeOpenBeforeScan = false;
        originalCategoryTabIndex = -1;
        State = ScanState.Idle;
        lastScanFinishedUtc = DateTimeOffset.UtcNow;
        StatusText = message;
        log.Debug("PF scan finished: {Message}", message);

        if (LastScanListingCount > 0)
        {
            try
            {
                ScanCompleted?.Invoke(GetSnapshot());
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Error in ScanCompleted listener");
            }
        }
    }

    private void CloseHiddenAddonAndResetAgent(AtkUnitBase* addon)
    {
        using (BeginHiddenUiSoundMute(force: IsHidingNativeWindow))
        {
            // Close(true) (noSound) MUST run before AgentLookingForGroup.Hide(), because Hide()
            // invokes Close(false) and plays SE 24 (window close) if the addon is still open.
            if (addon != null)
            {
                try
                {
                    addon->Close(true);
                }
                catch (Exception ex)
                {
                    log.Warning(ex, "Error closing hidden LookingForGroup addon");
                }
            }

            try
            {
                var agent = AgentLookingForGroup.Instance();
                if (agent != null && agent->IsAgentActive())
                    agent->Hide();
            }
            catch (Exception ex)
            {
                log.Debug(ex, "Error hiding AgentLookingForGroup");
            }
        }
    }

    private void UpdateLoginLifecycle(DateTimeOffset now)
    {
        var loggedIn = clientState.IsLoggedIn;
        if (wasLoggedIn && !loggedIn)
        {
            wasLoggedIn = false;
            pendingPostLoginScan = false;
            postLoginClearSinceUtc = DateTimeOffset.MinValue;

            if (IsScanning)
                CancelScan();

            lock (cacheLock)
            {
                listings.Clear();
                recentlyEnded.Clear();
                seenOtherIdsThisScan.Clear();
            }

            Interlocked.Exchange(ref lastListingReceivedUtcTicks, 0);
            lastScanFinishedUtc = DateTimeOffset.MinValue;
            Interlocked.Increment(ref dataVersion);
            StatusText = "Logged out — waiting for login...";
        }
        else if (!wasLoggedIn && loggedIn)
        {
            wasLoggedIn = true;
            pendingPostLoginScan = true;
            postLoginClearSinceUtc = DateTimeOffset.MinValue;
        }
    }

    public bool IsNativePfVisible()
    {
        var addon = GetLookingForGroupAddon();
        return addon != null && addon->IsVisible && !IsHidingNativeWindow;
    }

    public bool CanRunBackgroundAutoScan()
    {
        if (!clientState.IsLoggedIn || IsScanning || CooldownSecondsRemaining > 0.1 || IsNativePfVisible())
            return false;

        if (IsBusyLoadingOrCutscene() ||
            condition[ConditionFlag.InCombat] ||
            condition[ConditionFlag.BoundByDuty] ||
            condition[ConditionFlag.Crafting])
        {
            return false;
        }

        return true;
    }

    private bool IsBusyLoadingOrCutscene() =>
        condition[ConditionFlag.BetweenAreas] ||
        condition[ConditionFlag.BetweenAreas51] ||
        condition[ConditionFlag.OccupiedInCutSceneEvent] ||
        condition[ConditionFlag.WatchingCutscene] ||
        condition[ConditionFlag.WatchingCutscene78];

    private void MoveVanishedOtherListingsToRecentlyEnded(DateTimeOffset now)
    {
        var moved = 0;
        lock (cacheLock)
        {
            if (seenOtherIdsThisScan.Count == 0)
                return;

            var vanishedIds = new List<ulong>();
            foreach (var kv in listings)
            {
                if (kv.Value.IsOtherCategory && !seenOtherIdsThisScan.Contains(kv.Key))
                    vanishedIds.Add(kv.Key);
            }

            foreach (var id in vanishedIds)
            {
                if (listings.Remove(id, out var removedListing))
                {
                    recentlyEnded[id] = new EndedPfListing(removedListing, now);
                    moved++;
                }
            }

            PruneRecentlyEndedNoLock(now);
        }

        if (moved > 0)
        {
            Interlocked.Increment(ref dataVersion);
            log.Debug("Moved {Count} vanished Other PF listings into Recently Ended", moved);
        }
    }

    private void PruneStaleListings(DateTimeOffset now)
    {
        var maxAgeSeconds = TimeSpan.FromMinutes(Math.Clamp(config.StaleListingMinutes, 2, 120)).TotalSeconds;
        var changed = false;

        lock (cacheLock)
        {
            var expiredIds = new List<ulong>();
            foreach (var kv in listings)
            {
                var elapsed = (now - kv.Value.LastSeenUtc).TotalSeconds;
                // Keep active listings until their in-game countdown reaches 0 (or vanished in a full scan);
                // only fall back to StaleListingMinutes when SecondsRemaining is 0.
                var expired = kv.Value.SecondsRemaining > 0
                    ? (elapsed >= kv.Value.SecondsRemaining || elapsed > 3900)
                    : elapsed > maxAgeSeconds;
                if (expired)
                    expiredIds.Add(kv.Key);
            }

            foreach (var id in expiredIds)
            {
                if (listings.Remove(id, out var removedListing))
                {
                    recentlyEnded[id] = new EndedPfListing(removedListing, now);
                    changed = true;
                }
            }

            if (PruneRecentlyEndedNoLock(now))
                changed = true;
        }

        if (changed)
            Interlocked.Increment(ref dataVersion);
    }

    private bool PruneRecentlyEndedNoLock(DateTimeOffset now)
    {
        if (recentlyEnded.Count == 0)
            return false;

        var expiredEnded = new List<ulong>();
        foreach (var kv in recentlyEnded)
        {
            if ((now - kv.Value.EndedUtc).TotalSeconds > RecentlyEndedRetentionSeconds)
                expiredEnded.Add(kv.Key);
        }

        foreach (var id in expiredEnded)
            recentlyEnded.Remove(id);

        return expiredEnded.Count > 0;
    }

    private AtkUnitBase* GetLookingForGroupAddon()
    {
        var ptr = gameGui.GetAddonByName("LookingForGroup");
        return ptr.Address == nint.Zero ? null : (AtkUnitBase*)ptr.Address;
    }

    private const int OtherCategoryTabIndex = 16;

    private int FindCheckedNonOtherCategoryTabIndex(AtkUnitBase* addon)
    {
        try
        {
            var lfg = (AddonLookingForGroup*)addon;
            for (var i = 0; i < lfg->CategoryButtons.Length; i++)
            {
                var radio = lfg->CategoryButtons[i].Value;
                if (radio == null || !radio->AtkComponentButton.IsChecked)
                    continue;

                return i == OtherCategoryTabIndex ? -1 : i;
            }
        }
        catch (Exception ex)
        {
            log.Debug(ex, "FindCheckedNonOtherCategoryTabIndex failed");
        }

        return -1;
    }

    private void RestoreOriginalTabIfNeeded(AtkUnitBase* addon)
    {
        try
        {
            if (originalCategoryTabIndex < 0 || !addon->IsVisible)
                return;

            var lfg = (AddonLookingForGroup*)addon;
            if (originalCategoryTabIndex >= lfg->CategoryButtons.Length)
                return;

            var radio = lfg->CategoryButtons[originalCategoryTabIndex].Value;
            if (radio != null && radio->AtkComponentButton.IsChecked)
                return;

            if (radio != null && ClickComponentButton(addon, &radio->AtkComponentButton))
                return;

            var agent = AgentLookingForGroup.Instance();
            if (agent != null)
                agent->RequestCategoryListings((byte)originalCategoryTabIndex);
        }
        catch (Exception ex)
        {
            log.Debug(ex, "RestoreOriginalTabIfNeeded failed");
        }
    }

    private bool TriggerRefresh(AtkUnitBase* addon, bool preferAgent = true)
    {
        try
        {
            using var muteScope = BeginHiddenUiSoundMute();
            if (preferAgent)
            {
                var agent = AgentLookingForGroup.Instance();
                if (agent != null && agent->RequestListingsUpdate())
                {
                    log.Debug("Triggered PF refresh via AgentLookingForGroup.RequestListingsUpdate()");
                    return true;
                }
            }

            if (TryFindRefreshButton(addon, out var refreshBtn, out _, out _, out _, out _) &&
                ClickComponentButton(addon, refreshBtn))
            {
                log.Debug("Triggered PF refresh via native RefreshResultsButton");
                return true;
            }

            if (!preferAgent)
            {
                var agent = AgentLookingForGroup.Instance();
                if (agent != null && agent->RequestListingsUpdate())
                {
                    log.Debug("Triggered PF refresh via AgentLookingForGroup.RequestListingsUpdate() fallback");
                    return true;
                }
            }

            log.Debug("TriggerRefresh could not invoke RequestListingsUpdate or click RefreshResultsButton");
            return false;
        }
        catch (Exception ex)
        {
            log.Debug(ex, "TriggerRefresh failed");
            return false;
        }
    }

    private bool TrySelectOtherTab(AtkUnitBase* addon)
    {
        try
        {
            using var muteScope = BeginHiddenUiSoundMute();
            var lfg = (AddonLookingForGroup*)addon;
            var otherIndex = lfg->CategoryButtons.Length > OtherCategoryTabIndex
                ? OtherCategoryTabIndex
                : lfg->CategoryButtons.Length - 1;

            if (otherIndex < 0)
                return false;

            var target = lfg->CategoryButtons[otherIndex].Value;
            if (target != null)
            {
                if (target->AtkComponentButton.IsChecked)
                    return false; // Already on Other tab

                if (ClickComponentButton(addon, &target->AtkComponentButton))
                    return true;
            }

            var agent = AgentLookingForGroup.Instance();
            return agent != null && agent->RequestCategoryListings((byte)otherIndex);
        }
        catch (Exception ex)
        {
            log.Debug(ex, "TrySelectOtherTab failed");
            return false;
        }
    }

    private bool TryClickButtonSafe(AtkUnitBase* addon, AtkComponentButton* button)
    {
        try
        {
            using var muteScope = BeginHiddenUiSoundMute();
            return button != null && button->IsEnabled && ClickComponentButton(addon, button);
        }
        catch (Exception ex)
        {
            log.Debug(ex, "TryClickButtonSafe failed");
            return false;
        }
    }

    private int TryGetOtherTotalCount(AtkUnitBase* addon)
    {
        if (addon == null)
            return 0;

        try
        {
            var lfg = (AddonLookingForGroup*)addon;
            var targetIdx = lfg->CategoryCountTextNodes.Length > OtherCategoryTabIndex
                ? OtherCategoryTabIndex
                : lfg->CategoryCountTextNodes.Length - 1;

            if (targetIdx >= 0 && targetIdx < lfg->CategoryCountTextNodes.Length)
            {
                var countNode = lfg->CategoryCountTextNodes[targetIdx].Value;
                if (countNode != null)
                {
                    var raw = countNode->NodeText.ExtractText();
                    var m = DigitsOnlyRegex.Match(raw);
                    if (m.Success && int.TryParse(m.Value, out var total) && total > 0)
                        return total;
                }
            }
        }
        catch (Exception ex)
        {
            log.Debug(ex, "TryGetOtherTotalCount failed");
        }

        return 0;
    }

    private bool TryReadPageInfo(
        AtkUnitBase* addon,
        out PageIndicatorInfo info,
        List<CollectedNode>? cachedNodes = null)
    {
        info = default;
        if (addon == null)
            return false;

        var otherTotal = TryGetOtherTotalCount(addon);
        var estimatedFromOther = otherTotal > 0 ? (otherTotal + 49) / 50 : 0;
        var stopAncestor = IsHidingNativeWindow ? addon->RootNode : null;

        // 1. Primary: direct strongly-typed pointer on AddonLookingForGroup
        var lfg = (AddonLookingForGroup*)addon;
        if (lfg->CurrentPageTextNode != null && IsEffectivelyVisible(&lfg->CurrentPageTextNode->AtkResNode, stopAncestor))
        {
            var text = lfg->CurrentPageTextNode->NodeText.ExtractText();
            if (TryParsePageText(
                    text,
                    addon,
                    &lfg->CurrentPageTextNode->AtkResNode,
                    estimatedFromOther,
                    out info))
            {
                return true;
            }
        }

        if (cachedNodes == null)
            return false;

        // 2. Fallback: scan pre-collected visible text nodes
        foreach (var entry in cachedNodes)
        {
            if (entry.TextNode == null || !entry.IsVisible)
                continue;

            var text = entry.TextNode->NodeText.ExtractText();
            if (string.IsNullOrWhiteSpace(text) || text.Length > 16)
                continue;

            if (TryParsePageMatch(text, estimatedFromOther, entry.AbsX, entry.CenterX, entry.CenterY, out info))
                return true;
        }

        return false;
    }

    private static bool TryParsePageText(
        string text,
        AtkUnitBase* addon,
        AtkResNode* node,
        int estimatedFromOther,
        out PageIndicatorInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16)
            return false;

        if (!TryGetNodeAddonBounds(addon, node, out var x, out var y, out var w, out var h))
            return false;

        return TryParsePageMatch(text, estimatedFromOther, x, x + (w * 0.5f), y + (h * 0.5f), out info);
    }

    private static bool TryParsePageMatch(
        string text,
        int estimatedFromOther,
        float leftX,
        float centerX,
        float centerY,
        out PageIndicatorInfo info)
    {
        info = default;

        var rm = PageRangeRegex.Match(text);
        if (rm.Success &&
            int.TryParse(rm.Groups["start"].Value, out var start) &&
            int.TryParse(rm.Groups["end"].Value, out var end) &&
            start >= 1 && end >= start && end <= 5000)
        {
            var est = Math.Max(estimatedFromOther, (end + 49) / 50);
            info = new PageIndicatorInfo(start, end, est, leftX, centerX, centerY, true);
            return true;
        }

        var fm = PageFractionRegex.Match(text);
        if (fm.Success &&
            int.TryParse(fm.Groups["cur"].Value, out var cur) &&
            int.TryParse(fm.Groups["tot"].Value, out var tot) &&
            cur >= 1 && tot >= cur && tot <= 50)
        {
            info = new PageIndicatorInfo(cur, tot, tot, leftX, centerX, centerY, false);
            return true;
        }

        return false;
    }

    private void TryFindPageArrowButtons(
        AtkUnitBase* addon,
        PageIndicatorInfo? pageInfo,
        out AtkComponentButton* prevBtn,
        out AtkComponentButton* nextBtn,
        List<CollectedNode>? cachedNodes = null)
    {
        prevBtn = null;
        nextBtn = null;

        if (addon == null)
            return;

        var stopAncestor = IsHidingNativeWindow ? addon->RootNode : null;
        var lfg = (AddonLookingForGroup*)addon;
        if (lfg->PreviousPageButton != null &&
            lfg->PreviousPageButton->OwnerNode != null &&
            IsEffectivelyVisible(&lfg->PreviousPageButton->OwnerNode->AtkResNode, stopAncestor))
        {
            prevBtn = lfg->PreviousPageButton;
        }

        if (lfg->NextPageButton != null &&
            lfg->NextPageButton->OwnerNode != null &&
            IsEffectivelyVisible(&lfg->NextPageButton->OwnerNode->AtkResNode, stopAncestor))
        {
            nextBtn = lfg->NextPageButton;
        }

        if (prevBtn != null && nextBtn != null)
            return;

        if (pageInfo is not { } pi)
            return;

        var nodes = cachedNodes ?? CollectNodes(addon, IsHidingNativeWindow);
        var candidates = new List<CollectedNode>(4);
        foreach (var entry in nodes)
        {
            if (entry.Button == null || !entry.IsVisible)
                continue;

            var dxLeft = pi.LeftX - entry.CenterX;
            var dy = MathF.Abs(entry.CenterY - pi.CenterY);

            if (dxLeft > 2f && dxLeft <= 280f && dy <= 26f)
                candidates.Add(entry);
        }

        candidates.Sort((a, b) => b.CenterX.CompareTo(a.CenterX));

        if (nextBtn == null && candidates.Count >= 1)
            nextBtn = candidates[0].Button;

        if (prevBtn == null && candidates.Count >= 2)
            prevBtn = candidates[1].Button;
    }

    private static bool ClickComponentButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (addon == null || button == null || !button->IsEnabled)
            return false;

        var candidate = FindButtonClickEvent(button->OwnerNode != null ? button->OwnerNode->AtkResNode.AtkEventManager.Event : null);
        if (candidate == null && button->AtkResNode != null)
            candidate = FindButtonClickEvent(button->AtkResNode->AtkEventManager.Event);

        if (candidate == null)
            return false;

        var eventData = new AtkEventData();
        var listener = candidate->Listener != null ? candidate->Listener : &addon->AtkEventListener;
        listener->ReceiveEvent(candidate->State.EventType, (int)candidate->Param, candidate, &eventData);
        return true;
    }

    private static AtkEvent* FindButtonClickEvent(AtkEvent* head)
    {
        for (var i = 0; head != null && i < 16; i++, head = head->NextEvent)
        {
            if (head->State.EventType == AtkEventType.ButtonClick)
                return head;
        }

        return null;
    }

    private static string DescribeButton(AtkComponentButton* btn)
    {
        if (btn == null)
            return "<null>";

        var id = btn->OwnerNode != null ? btn->OwnerNode->AtkResNode.NodeId : 0u;
        var vis = btn->OwnerNode != null && IsEffectivelyVisible(&btn->OwnerNode->AtkResNode);
        return $"id={id} vis={vis} en={btn->IsEnabled} evt=[{DescribeEvents(btn)}]";
    }

    private static string DescribeEvents(AtkComponentButton* btn)
    {
        if (btn == null)
            return "none";

        var evt = btn->OwnerNode != null ? btn->OwnerNode->AtkResNode.AtkEventManager.Event : null;
        if (evt == null && btn->AtkResNode != null)
            evt = btn->AtkResNode->AtkEventManager.Event;

        if (evt == null)
            return "none";

        var parts = new List<string>(4);
        for (var i = 0; evt != null && i < 8; i++, evt = evt->NextEvent)
            parts.Add($"{evt->State.EventType}:{evt->Param}");

        return string.Join(", ", parts);
    }

    private readonly record struct PageIndicatorInfo(
        int RangeStart,
        int RangeEnd,
        int EstimatedTotalPages,
        float LeftX,
        float CenterX,
        float CenterY,
        bool IsRangeFormat);

    private readonly struct CollectedNode(
        AtkResNode* node,
        AtkTextNode* textNode,
        AtkComponentButton* button,
        float absX,
        float absY,
        float width,
        float height,
        bool isVisible)
    {
        public readonly AtkResNode* Node = node;
        public readonly AtkTextNode* TextNode = textNode;
        public readonly AtkComponentButton* Button = button;
        public readonly float AbsX = absX;
        public readonly float AbsY = absY;
        public readonly float Width = width;
        public readonly float Height = height;
        public readonly float CenterX = absX + (width * 0.5f);
        public readonly float CenterY = absY + (height * 0.5f);
        public readonly bool IsVisible = isVisible;
    }

    private static void GetRootSize(AtkUnitBase* addon, out float width, out float height)
    {
        if (addon->RootNode != null && addon->RootNode->Width > 0 && addon->RootNode->Height > 0)
        {
            width = addon->RootNode->Width;
            height = addon->RootNode->Height;
            return;
        }

        if (addon->UldManager.RootNodeWidth > 0 && addon->UldManager.RootNodeHeight > 0)
        {
            width = addon->UldManager.RootNodeWidth;
            height = addon->UldManager.RootNodeHeight;
            return;
        }

        var scale = addon->Scale <= 0.01f ? 1f : addon->Scale;
        width = addon->GetScaledWidth(true) / scale;
        height = addon->GetScaledHeight(true) / scale;
    }

    private static bool TryGetNodeAddonBounds(
        AtkUnitBase* addon,
        AtkResNode* node,
        out float x,
        out float y,
        out float w,
        out float h)
    {
        x = 0f;
        y = 0f;
        w = 0f;
        h = 0f;

        if (addon == null || node == null)
            return false;

        w = node->Width * node->ScaleX;
        h = node->Height * node->ScaleY;

        var cur = node;
        for (var i = 0; i < 32 && cur != null && cur != addon->RootNode; i++)
        {
            x += cur->X;
            y += cur->Y;
            cur = cur->ParentNode;
        }

        return true;
    }

    private static bool IsEffectivelyVisible(AtkResNode* node, AtkResNode* stopAncestor = null)
    {
        var cur = node;
        for (var i = 0; i < 32 && cur != null && cur != stopAncestor; i++)
        {
            if (!cur->IsVisible())
                return false;

            cur = cur->ParentNode;
        }

        return true;
    }

    private static List<CollectedNode> CollectNodes(AtkUnitBase* addon, bool ignoreRootVisibility)
    {
        var results = new List<CollectedNode>(128);
        var visited = new HashSet<nint>();

        CollectFromUldManager(&addon->UldManager, addon->RootNode, ignoreRootVisibility, 0f, 0f, 0, visited, results);
        return results;
    }

    private static void CollectFromUldManager(
        AtkUldManager* uld,
        AtkResNode* stopAncestor,
        bool ignoreRootVisibility,
        float originX,
        float originY,
        int componentDepth,
        HashSet<nint> visited,
        List<CollectedNode> results)
    {
        if (uld == null || uld->NodeList == null || uld->NodeListCount == 0)
            return;

        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var cur = uld->NodeList[i];
            if (cur == null || !visited.Add((nint)cur))
                continue;

            var absX = originX;
            var absY = originY;
            var visible = true;

            var p = cur;
            for (var hop = 0; hop < 32 && p != null && p != stopAncestor; hop++)
            {
                absX += p->X;
                absY += p->Y;
                if (!p->IsVisible())
                    visible = false;
                p = p->ParentNode;
            }

            if (stopAncestor != null && !ignoreRootVisibility && !stopAncestor->IsVisible())
                visible = false;

            var w = cur->Width * cur->ScaleX;
            var h = cur->Height * cur->ScaleY;
            var textNode = cur->GetAsAtkTextNode();
            var button = cur->GetAsAtkComponentButton();

            if (textNode != null || button != null)
                results.Add(new CollectedNode(cur, textNode, button, absX, absY, w, h, visible));

            if (componentDepth < 3 &&
                cur->GetAsAtkComponentList() == null &&
                cur->GetAsAtkComponentListItemRenderer() == null &&
                cur->GetAsAtkComponentScrollBar() == null)
            {
                var compNode = cur->GetAsAtkComponentNode();
                if (compNode != null)
                {
                    var comp = compNode->GetComponent();
                    if (comp != null && comp->UldManager.NodeList != null && comp->UldManager.NodeListCount > 0)
                    {
                        CollectFromUldManager(
                            &comp->UldManager,
                            null,
                            ignoreRootVisibility,
                            absX,
                            absY,
                            componentDepth + 1,
                            visited,
                            results);
                    }
                }
            }
        }
    }
}
