using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using AdvancedPartyFinder.Core.Consolidation;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;
using AdvancedPartyFinder.Services;

namespace AdvancedPartyFinder.Windows;

public sealed class MainWindow : Window, IDisposable
{
    private readonly IUiBuilder uiBuilder;
    private readonly IKeyState keyState;
    private readonly PartyFinderScanner scanner;
    private readonly ApfEncoderService encoderService;
    private readonly WebVenueDirectoryService webDirectoryService;
    private readonly VenueBannerCache bannerCache;
    private readonly VenueWebsiteSyncScraper websiteSyncScraper;
    private readonly LifestreamBridge lifestream;
    private readonly SettingsWindow settingsWindow;
    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly Func<string> getHomeWorld;

    private readonly VenueFilterOptions filterOptions = new();
    private readonly ParsedListingCache parseCache = new();

    private IFontHandle? titleFont;
    private float titleFontAtlasPx = -1f;

    private long configVersion;
    private long filterVersion = 1;
    private long lastConsolidatedDataVersion = -1;
    private long lastConsolidatedConfigVersion = -1;
    private long lastConsolidatedEncoderRevision = -1;
    private long lastConsolidatedWebRevision = -1;
    private long lastConsolidatedWebsiteSyncRevision = -1;
    private WebVenueDisplayMode lastConsolidatedWebMode = WebVenueDisplayMode.EnrichOnly;
    private string lastConsolidatedHomeRegion = string.Empty;
    private DateTimeOffset lastConsolidationUtc = DateTimeOffset.MinValue;

    private long venuesRevision;
    private long lastFilteredVenuesRevision = -1;
    private long lastFilteredConfigVersion = -1;
    private long lastFilteredFilterVersion = -1;
    private DateTimeOffset lastTimeSortRefreshUtc = DateTimeOffset.MinValue;

    private string cachedHomeRegion = string.Empty;
    private DateTimeOffset lastHomeRegionCheckUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastAutoRescanCheckUtc = DateTimeOffset.MinValue;
    private DateTimeOffset autoRescanAnchorUtc = DateTimeOffset.MinValue;
    private int autoRescanIntervalMinutes;

    private sealed record EndedVenueEntry(ConsolidatedVenue Venue, DateTimeOffset EndedUtc);

    private IReadOnlyList<ConsolidatedVenue> allVenues = Array.Empty<ConsolidatedVenue>();
    private IReadOnlyList<ConsolidatedVenue> visibleVenues = Array.Empty<ConsolidatedVenue>();
    private IReadOnlyList<EndedVenueEntry> recentlyEndedVenues = Array.Empty<EndedVenueEntry>();
    private IReadOnlyList<EndedPfListing> cachedEndedRawSnapshot = Array.Empty<EndedPfListing>();
    private int cachedTotalRawCount;
    private int cachedOtherRawCount;
    private int cachedOtherVenueCount;
    private bool showRecentlyEnded;
    private IReadOnlyList<string> cachedDcs = Array.Empty<string>();
    private IReadOnlyList<string> cachedWorlds = Array.Empty<string>();
    private string cachedWorldsDcKey = "\u0000";
    private IReadOnlyList<string> cachedAllTagNames = Array.Empty<string>();
    private string? selectedVenueKey;
    private int detailOpenedFrame = -1;

    // In-window sub-window overlays (Settings, Venue Details & Full-Window Banner Lightbox)
    private bool showSettingsOverlay;
    private int settingsOpenedFrame = -1;
    private string? activeLightboxUrl;
    private int lightboxOpenedFrame = -1;

    private string? pendingConfirmUrl;
    private string? pendingConfirmHost;
    private bool openConfirmUrlPopup;
    private bool closeConfirmPopupOnEsc;
    private bool wasEscapeDown;

    public int ConsolidatedVenueCount => allVenues.Count;

    public MainWindow(
        IUiBuilder uiBuilder,
        IKeyState keyState,
        PartyFinderScanner scanner,
        ApfEncoderService encoderService,
        WebVenueDirectoryService webDirectoryService,
        VenueBannerCache bannerCache,
        VenueWebsiteSyncScraper websiteSyncScraper,
        LifestreamBridge lifestream,
        SettingsWindow settingsWindow,
        Configuration config,
        Action saveConfig,
        Func<string> getHomeWorld)
        : base(
            "Advanced Party Finder — Venue Browser###AdvancedPartyFinderMain",
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.uiBuilder = uiBuilder;
        this.keyState = keyState;
        this.scanner = scanner;
        this.encoderService = encoderService;
        this.webDirectoryService = webDirectoryService;
        this.bannerCache = bannerCache;
        this.websiteSyncScraper = websiteSyncScraper;
        this.lifestream = lifestream;
        this.settingsWindow = settingsWindow;
        this.config = config;
        this.saveConfig = saveConfig;
        this.getHomeWorld = getHomeWorld;

        filterOptions.OnlyOtherCategory = config.OnlyOtherCategoryByDefault;
        filterOptions.HideNonVenues = config.HideNonVenuesByDefault;
        filterOptions.RequireAllSelectedTags = config.RequireAllSelectedTags;
        foreach (var hidden in config.PermanentlyHiddenVenueKeys)
            filterOptions.HiddenVenueKeys.Add(hidden);

        Size = new Vector2(1220, 720);
        SizeCondition = ImGuiCond.FirstUseEver;
        RespectCloseHotkey = false;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(780, 480),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void Dispose()
    {
        titleFont?.Dispose();
        titleFont = null;
    }

    public void OpenSettingsOverlay()
    {
        if (!showSettingsOverlay)
            settingsOpenedFrame = ImGui.GetFrameCount();
        showSettingsOverlay = true;
        BringToFront();
    }

    public void ToggleSettingsOverlay()
    {
        showSettingsOverlay = !showSettingsOverlay;
        if (showSettingsOverlay)
        {
            settingsOpenedFrame = ImGui.GetFrameCount();
            BringToFront();
        }
    }

    public void NotifyConfigChanged()
    {
        filterOptions.RequireAllSelectedTags = config.RequireAllSelectedTags;
        filterOptions.HiddenVenueKeys.Clear();
        foreach (var key in config.PermanentlyHiddenVenueKeys)
            filterOptions.HiddenVenueKeys.Add(key);

        parseCache.Clear();
        Interlocked.Increment(ref configVersion);
        filterVersion++;
    }

    public override void PreOpenCheck()
    {
        // Keep RespectCloseHotkey false during DrawInternal so Dalamud's WindowHost never closes MainWindow on Esc.
        RespectCloseHotkey = false;
        base.PreOpenCheck();
    }

    public override void PostDraw()
    {
        // Set RespectCloseHotkey true after WindowHost's close check and before WindowSystem.Draw() evaluates
        // ShouldInhibitAtkCloseEvents so pressing/spamming Esc inside a focused APF window does not open FFXIV's System Menu.
        RespectCloseHotkey = true;
        base.PostDraw();
    }

    public override void OnOpen()
    {
        base.OnOpen();
        wasEscapeDown = keyState[VirtualKey.ESCAPE];
        autoRescanIntervalMinutes = 0;
        autoRescanAnchorUtc = DateTimeOffset.UtcNow;
        webDirectoryService.EnsureFresh();

        if (!config.AutoScanOnOpen || scanner.IsScanning)
            return;

        var lastRecv = scanner.LastReceiveUtc;
        var cacheAgeSeconds = lastRecv == DateTimeOffset.MinValue
            ? double.MaxValue
            : (DateTimeOffset.UtcNow - lastRecv).TotalSeconds;

        if (scanner.CachedListingCount == 0 || cacheAgeSeconds >= config.AutoScanStaleSeconds)
            scanner.TryStartSilentScan();
    }

    public override void OnClose()
    {
        autoRescanIntervalMinutes = 0;
        autoRescanAnchorUtc = DateTimeOffset.MinValue;
        activeLightboxUrl = null;
        selectedVenueKey = null;
        showSettingsOverlay = false;
        base.OnClose();
    }

    public override void Draw()
    {
        EnsureUpToDate();
        EnsureTitleFont();

        // Single-step Esc peel-back via Dalamud's native IKeyState (ImGuiKey.Escape is suppressed when !WantTextInput):
        // Confirm Link -> Zoomed Banner Image -> Venue Details / Settings -> stops at MainWindow (never closes MainWindow)
        var escapeDown = keyState[VirtualKey.ESCAPE];
        var escapePressed = escapeDown && !wasEscapeDown;
        wasEscapeDown = escapeDown;

        var hasAnyOverlay = pendingConfirmUrl is not null ||
                            !string.IsNullOrEmpty(activeLightboxUrl) ||
                            selectedVenueKey is not null ||
                            showSettingsOverlay;
        if (escapePressed && !ImGui.GetIO().WantTextInput)
        {
            var isFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
            var isHoveredFallback = !isFocused &&
                                    hasAnyOverlay &&
                                    ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows) &&
                                    !WindowSystem.HasAnyWindowSystemFocus;
            if (isFocused || isHoveredFallback)
            {
                var peeledOverlay = false;
                if (pendingConfirmUrl is not null)
                {
                    pendingConfirmUrl = null;
                    pendingConfirmHost = null;
                    openConfirmUrlPopup = false;
                    closeConfirmPopupOnEsc = true;
                    peeledOverlay = true;
                }
                else if (!ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
                {
                    if (!string.IsNullOrEmpty(activeLightboxUrl))
                    {
                        activeLightboxUrl = null;
                        peeledOverlay = true;
                    }
                    else if (selectedVenueKey is not null)
                    {
                        selectedVenueKey = null;
                        peeledOverlay = true;
                    }
                    else if (showSettingsOverlay)
                    {
                        showSettingsOverlay = false;
                        peeledOverlay = true;
                    }
                }

                if (peeledOverlay && isHoveredFallback)
                {
                    keyState[VirtualKey.ESCAPE] = false;
                    BringToFront();
                }
            }
        }

        var selectedVenue = selectedVenueKey is null
            ? null
            : allVenues.FirstOrDefault(v =>
                string.Equals(v.ConsolidationKey, selectedVenueKey, StringComparison.OrdinalIgnoreCase));
        if (selectedVenue is null && selectedVenueKey is not null)
        {
            selectedVenueKey = null;
            activeLightboxUrl = null;
        }

        var lightboxOpen = !string.IsNullOrEmpty(activeLightboxUrl);
        var overlayOpen = showSettingsOverlay || selectedVenue is not null || lightboxOpen;
        var winPos = ImGui.GetWindowPos();
        var contentMin = winPos + ImGui.GetWindowContentRegionMin();
        var contentMax = winPos + ImGui.GetWindowContentRegionMax();

        ImGui.BeginDisabled(overlayOpen);
        DrawTopToolbar();
        DrawStatusStrip();
        ImGui.Spacing();

        var uiScale = ImGuiHelpers.GlobalScale;
        var avail = ImGui.GetContentRegionAvail();
        var sidebarW = Math.Clamp(config.SidebarWidth * uiScale, 165f * uiScale, Math.Max(175f * uiScale, avail.X * 0.42f));
        var splitterW = Math.Max(6f, 7f * uiScale);
        var rightPaneW = Math.Max(220f * uiScale, avail.X - sidebarW - splitterW);

        // Left Sidebar (full height)
        DrawLeftSidebar(sidebarW, avail.Y);

        ImGui.SameLine(0, 0);
        DrawVerticalSplitter(
            "##SidebarSplitter",
            config.SidebarWidth,
            defaultUnscaledWidth: 220f,
            minUnscaled: 165f,
            maxUnscaled: 380f,
            avail.Y,
            uiScale,
            next => config.SidebarWidth = next);

        ImGui.SameLine(0, 0);
        DrawRightWorkspace(rightPaneW, avail.Y, overlayOpen);
        ImGui.EndDisabled();

        if (showSettingsOverlay)
        {
            DrawInWindowSettingsOverlay(contentMin, contentMax);
        }
        else if (selectedVenue is not null)
        {
            DrawInWindowVenueDetailOverlay(selectedVenue, contentMin, contentMax, hasTopLightbox: lightboxOpen);
            if (lightboxOpen)
                DrawInWindowBannerLightbox(contentMin, contentMax);
        }
        else if (lightboxOpen)
        {
            activeLightboxUrl = null;
        }

        DrawConfirmUrlModal();
    }

    private void EnsureTitleFont()
    {
        const float desiredBasePx = 18.5f;
        var atlasPx = MathF.Round(Math.Clamp(desiredBasePx, 12f, 48f) * 2f) * 0.5f;
        if (titleFont != null && MathF.Abs(atlasPx - titleFontAtlasPx) < 0.25f)
            return;

        try
        {
            titleFont?.Dispose();
            titleFont = uiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, atlasPx));
            titleFontAtlasPx = atlasPx;
        }
        catch
        {
            titleFont = null;
            titleFontAtlasPx = atlasPx;
        }
    }

    private void EnsureUpToDate()
    {
        var now = DateTimeOffset.UtcNow;

        if (lastHomeRegionCheckUtc == DateTimeOffset.MinValue ||
            (now - lastHomeRegionCheckUtc).TotalMilliseconds >= 1000)
        {
            lastHomeRegionCheckUtc = now;
            var nextRegion = WorldCatalog.GetRegionForWorld(getHomeWorld());
            if (!string.Equals(nextRegion, cachedHomeRegion, StringComparison.Ordinal))
            {
                cachedHomeRegion = nextRegion;
                filterOptions.PlayerHomeRegion = cachedHomeRegion;
                filterVersion++;
            }
        }

        var intervalMins = autoRescanIntervalMinutes;
        if (intervalMins >= 5 && (now - lastAutoRescanCheckUtc).TotalSeconds >= 2.0)
        {
            lastAutoRescanCheckUtc = now;
            var refUtc = GetAutoRescanReferenceUtc(now);
            if ((now - refUtc).TotalMinutes >= intervalMins && scanner.CanRunBackgroundAutoScan())
            {
                autoRescanAnchorUtc = now;
                scanner.TryStartSilentScan();
            }
        }

        var currentDataVer = scanner.DataVersion;
        var currentConfigVer = Interlocked.Read(ref configVersion);
        var currentEncoderRev = encoderService.CompletedRevision;
        var currentWebRev = webDirectoryService.CompletedRevision;
        var currentWebsiteSyncRev = websiteSyncScraper.CompletedRevision;
        var currentWebMode = config.WebVenueMode;
        var needsConsolidate = currentDataVer != lastConsolidatedDataVersion ||
                               currentConfigVer != lastConsolidatedConfigVersion ||
                               currentEncoderRev != lastConsolidatedEncoderRevision ||
                               currentWebRev != lastConsolidatedWebRevision ||
                               currentWebsiteSyncRev != lastConsolidatedWebsiteSyncRevision ||
                               currentWebMode != lastConsolidatedWebMode ||
                               !string.Equals(cachedHomeRegion, lastConsolidatedHomeRegion, StringComparison.Ordinal);

        if (needsConsolidate &&
            (!scanner.IsScanning || (now - lastConsolidationUtc).TotalMilliseconds >= 150))
        {
            lastConsolidatedDataVersion = currentDataVer;
            lastConsolidatedConfigVersion = currentConfigVer;
            lastConsolidatedEncoderRevision = currentEncoderRev;
            lastConsolidatedWebRevision = currentWebRev;
            lastConsolidatedWebsiteSyncRevision = currentWebsiteSyncRev;
            lastConsolidatedWebMode = currentWebMode;
            lastConsolidatedHomeRegion = cachedHomeRegion;
            lastConsolidationUtc = now;

            var snapshot = scanner.GetSnapshot();
            cachedEndedRawSnapshot = scanner.GetRecentlyEndedSnapshot();
            cachedTotalRawCount = snapshot.Count;
            var otherRaw = 0;
            for (var i = 0; i < snapshot.Count; i++)
            {
                if (snapshot[i].IsOtherCategory)
                    otherRaw++;
            }
            cachedOtherRawCount = otherRaw;

            var pfVenues = VenueConsolidator.ConsolidateCached(
                snapshot,
                parseCache,
                config.CustomTags,
                config.BlacklistTerms,
                preferredRegion: cachedHomeRegion,
                encoderProvider: encoderService);

            var mergedVenues = config.EnableWebVenueDirectories
                ? VenueConsolidator.MergeWithWebDirectory(pfVenues, webDirectoryService.GetSnapshot(), currentWebMode, now)
                : pfVenues;

            if (config.EnableWebVenueDirectories)
            {
                allVenues = VenueConsolidator.ApplyWebsiteSyncEnrichment(
                    mergedVenues,
                    urls => websiteSyncScraper.TryGetCachedMetadata(urls));
                websiteSyncScraper.QueueVenues(allVenues, selectedVenueKey);
            }
            else
            {
                allVenues = mergedVenues;
            }

            var otherVenues = 0;
            for (var i = 0; i < allVenues.Count; i++)
            {
                if (allVenues[i].IsOtherCategory)
                    otherVenues++;
            }
            cachedOtherVenueCount = otherVenues;

            venuesRevision++;
            RebuildFilterMetadataCaches();
            RebuildRecentlyEndedVenues();
        }

        var dcKey = filterOptions.DataCenterFilter ?? string.Empty;
        if (!string.Equals(cachedWorldsDcKey, dcKey, StringComparison.Ordinal))
            RebuildWorldFilterCache(dcKey);

        var timeSortRefreshDue =
            (filterOptions.SortMode == VenueSortMode.TimeRemainingDescending &&
             (now - lastTimeSortRefreshUtc).TotalMilliseconds >= 1000) ||
            (filterOptions.SortMode == VenueSortMode.OpenNowFirst &&
             (now - lastTimeSortRefreshUtc).TotalSeconds >= 30);

        if (venuesRevision != lastFilteredVenuesRevision ||
            currentConfigVer != lastFilteredConfigVersion ||
            filterVersion != lastFilteredFilterVersion ||
            timeSortRefreshDue)
        {
            var filterChanged = filterVersion != lastFilteredFilterVersion;
            lastFilteredVenuesRevision = venuesRevision;
            lastFilteredConfigVersion = currentConfigVer;
            lastFilteredFilterVersion = filterVersion;
            lastTimeSortRefreshUtc = now;

            visibleVenues = VenueConsolidator.FilterAndSort(allVenues, filterOptions, now);
            if (filterChanged)
                RebuildRecentlyEndedVenues();
        }
    }

    private void RebuildFilterMetadataCaches()
    {
        cachedDcs = allVenues
            .Select(v => v.PrimaryDataCenter)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        cachedAllTagNames = allVenues
            .SelectMany(v => v.Tags)
            .Concat(filterOptions.RequiredTags)
            .Concat(filterOptions.ExcludedTags)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        RebuildWorldFilterCache(filterOptions.DataCenterFilter ?? string.Empty);
    }

    private void RebuildWorldFilterCache(string dcKey)
    {
        cachedWorldsDcKey = dcKey;
        cachedWorlds = allVenues
            .Where(v => string.IsNullOrEmpty(dcKey) ||
                        string.Equals(v.PrimaryDataCenter, dcKey, StringComparison.OrdinalIgnoreCase))
            .Select(v => v.PrimaryWorld)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void DrawTopToolbar()
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        var availW = ImGui.GetContentRegionAvail().X;
        var gearBtnW = 32f * uiScale;
        var spacing = 8f * uiScale;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);

        var searchWidth = MathF.Min(340f * uiScale, MathF.Max(180f * uiScale, availW - (420f * uiScale)));
        var search = filterOptions.SearchQuery;
        ImGui.SetNextItemWidth(searchWidth);
        if (ImGui.InputTextWithHint("##SearchInput", "Search venue, DJ, world, tag, or -exclude...", ref search, 160))
        {
            filterOptions.SearchQuery = search;
            filterVersion++;
        }

        if (!string.IsNullOrEmpty(filterOptions.SearchQuery))
        {
            ImGui.SameLine(0, 4f * uiScale);
            if (DrawIconButton(FontAwesomeIcon.Times, "##ClearSearch", new Vector2(26f * uiScale, 0)))
            {
                filterOptions.SearchQuery = string.Empty;
                filterVersion++;
            }
        }

        ImGui.SameLine(0, spacing);
        if (scanner.IsScanning)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.72f, 0.30f, 0.18f, 0.96f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.82f, 0.36f, 0.22f, 1f));
            if (ImGui.Button("Cancel Scan"))
                scanner.CancelScan("Scan cancelled by user.");
            ImGui.PopStyleColor(2);
        }
        else
        {
            var cd = scanner.CooldownSecondsRemaining;
            var scanText = cd > 0.1 ? $"Scan PF ({cd:0}s)" : "Scan PF";
            ImGui.BeginDisabled(cd > 0.1);
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.17f, 0.46f, 0.75f, 0.96f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.22f, 0.54f, 0.86f, 1f));
            if (ImGui.Button($"{scanText}###ScanBtn"))
                scanner.TryStartSilentScan();
            ImGui.PopStyleColor(2);
            ImGui.EndDisabled();
        }

        ImGui.SameLine(0, spacing);
        var autoInterval = autoRescanIntervalMinutes;
        var autoLabel = autoInterval >= 5 ? $"Auto: {autoInterval}m" : "Auto: Off";
        ImGui.SetNextItemWidth(94f * uiScale);
        if (ImGui.BeginCombo("##AutoRescanInterval", autoLabel))
        {
            if (ImGui.Selectable("Off", autoInterval == 0))
                autoRescanIntervalMinutes = 0;

            for (var mins = 5; mins <= 60; mins += 5)
            {
                if (ImGui.Selectable($"{mins}m", autoInterval == mins))
                {
                    autoRescanIntervalMinutes = mins;
                    autoRescanAnchorUtc = DateTimeOffset.UtcNow;
                }
            }

            ImGui.EndCombo();
        }
        if (autoInterval >= 5 && ImGui.IsItemHovered())
        {
            var nowUtc = DateTimeOffset.UtcNow;
            var refUtc = GetAutoRescanReferenceUtc(nowUtc);
            var remaining = TimeSpan.FromMinutes(autoInterval) - (nowUtc - refUtc);
            var remText = remaining <= TimeSpan.Zero
                ? "due (waiting until idle)"
                : $"{(int)remaining.TotalMinutes}m {remaining.Seconds:00}s";
            ImGui.SetTooltip($"Next auto-scan: {remText}");
        }

        ImGui.SameLine(0, spacing);
        if (ImGui.Button("Open Native PF"))
            scanner.TryOpenNativePartyFinder();

        if (lifestream.IsLifestreamBusy())
        {
            ImGui.SameLine(0, spacing);
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.76f, 0.22f, 0.22f, 0.96f));
            if (ImGui.Button("Abort Travel"))
                lifestream.AbortTravel();
            ImGui.PopStyleColor();
        }

        // Right-aligned Settings Gear Icon Button
        var curX = ImGui.GetCursorPosX();
        var rightX = ImGui.GetWindowContentRegionMax().X - gearBtnW;
        if (rightX > curX + spacing)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(rightX);
        }
        else
        {
            ImGui.SameLine(0, spacing);
        }

        var gearBg = showSettingsOverlay
            ? new Vector4(0.24f, 0.52f, 0.82f, 0.98f)
            : new Vector4(0.20f, 0.22f, 0.28f, 0.92f);
        ImGui.PushStyleColor(ImGuiCol.Button, gearBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.28f, 0.56f, 0.86f, 1f));
        if (DrawIconButton(FontAwesomeIcon.Cog, "##SettingsGearBtn", new Vector2(gearBtnW, 0)))
            OpenSettingsOverlay();
        ImGui.PopStyleColor(2);

        ImGui.PopStyleVar();
    }

    private void DrawStatusStrip()
    {
        var shownCount = visibleVenues.Count;
        var summary = filterOptions.OnlyOtherCategory
            ? $"Showing {shownCount} of {cachedOtherVenueCount} venues ({cachedOtherRawCount} Other PF listings)"
            : $"Showing {shownCount} of {allVenues.Count} listings ({cachedTotalRawCount} total PF listings)";

        ImGui.TextColored(new Vector4(0.72f, 0.84f, 0.96f, 1f), summary);
        ImGui.SameLine();
        ImGui.TextDisabled($"· {scanner.StatusText}");

        if (!string.IsNullOrEmpty(lifestream.LastStatusMessage) &&
            (DateTimeOffset.UtcNow - lifestream.LastStatusUtc).TotalSeconds < 12)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.50f, 0.92f, 0.64f, 1f), $"· {lifestream.LastStatusMessage}");
        }
    }

    private void DrawLeftSidebar(float width, float height)
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.10f, 0.11f, 0.14f, 0.96f));
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.24f, 0.27f, 0.34f, 0.70f));
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 8f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f * uiScale, 8f * uiScale));

        var visible = ImGui.BeginChild("##LeftSidebar", new Vector2(width, height), true);
        try
        {
            if (!visible)
                return;

            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);
            try
            {
                // 1. Reset Filters at the very top
                var hasActiveFilter = !string.IsNullOrEmpty(filterOptions.SearchQuery) ||
                                      filterOptions.RequiredTags.Count > 0 ||
                                      filterOptions.ExcludedTags.Count > 0 ||
                                      !string.IsNullOrEmpty(filterOptions.DataCenterFilter) ||
                                      !string.IsNullOrEmpty(filterOptions.WorldFilter) ||
                                      filterOptions.DistrictFilter is not null ||
                                      filterOptions.OnlyOutdoorLocations ||
                                      filterOptions.OnlyWithAddress ||
                                      filterOptions.OnlyOtherCategory != config.OnlyOtherCategoryByDefault ||
                                      filterOptions.HideNonVenues != config.HideNonVenuesByDefault;

                var resetBg = hasActiveFilter
                    ? new Vector4(0.46f, 0.24f, 0.26f, 0.92f)
                    : new Vector4(0.18f, 0.20f, 0.25f, 0.80f);
                var resetHover = hasActiveFilter
                    ? new Vector4(0.58f, 0.28f, 0.30f, 1.0f)
                    : new Vector4(0.24f, 0.26f, 0.32f, 0.92f);
                ImGui.PushStyleColor(ImGuiCol.Button, resetBg);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, resetHover);
                if (ImGui.Button("Reset Filters", new Vector2(-1, 24f * uiScale)))
                {
                    filterOptions.SearchQuery = string.Empty;
                    filterOptions.RequiredTags.Clear();
                    filterOptions.ExcludedTags.Clear();
                    filterOptions.DataCenterFilter = string.Empty;
                    filterOptions.WorldFilter = string.Empty;
                    filterOptions.DistrictFilter = null;
                    filterOptions.OnlyOutdoorLocations = false;
                    filterOptions.OnlyWithAddress = false;
                    filterOptions.OnlyOtherCategory = config.OnlyOtherCategoryByDefault;
                    filterOptions.HideNonVenues = config.HideNonVenuesByDefault;
                    RebuildFilterMetadataCaches();
                    filterVersion++;
                }
                ImGui.PopStyleColor(2);

                ImGui.Spacing();

                // 2. Toggle Buttons with Indicator Lights
                if (DrawLedToggleButton("Hide Non-Venues", filterOptions.HideNonVenues))
                {
                    filterOptions.HideNonVenues = !filterOptions.HideNonVenues;
                    filterVersion++;
                }

                if (DrawLedToggleButton("Has Address", filterOptions.OnlyWithAddress))
                {
                    filterOptions.OnlyWithAddress = !filterOptions.OnlyWithAddress;
                    filterVersion++;
                }

                if (DrawLedToggleButton("Other Tab Only", filterOptions.OnlyOtherCategory))
                {
                    filterOptions.OnlyOtherCategory = !filterOptions.OnlyOtherCategory;
                    filterVersion++;
                }

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                // 3. Filter Dropdowns (DC / World / District + Outdoor)
                ImGui.SetNextItemWidth(-1);
                var dcLabel = string.IsNullOrEmpty(filterOptions.DataCenterFilter) ? "All Data Centers" : filterOptions.DataCenterFilter;
                if (ImGui.BeginCombo("##DcFilter", dcLabel))
                {
                    if (ImGui.Selectable("All Data Centers", string.IsNullOrEmpty(filterOptions.DataCenterFilter)))
                    {
                        filterOptions.DataCenterFilter = string.Empty;
                        filterVersion++;
                    }

                    foreach (var dc in cachedDcs)
                    {
                        if (ImGui.Selectable(dc, string.Equals(filterOptions.DataCenterFilter, dc, StringComparison.OrdinalIgnoreCase)))
                        {
                            filterOptions.DataCenterFilter = dc;
                            filterVersion++;
                        }
                    }

                    ImGui.EndCombo();
                }

                ImGui.SetNextItemWidth(-1);
                var worldLabel = string.IsNullOrEmpty(filterOptions.WorldFilter) ? "All Worlds" : filterOptions.WorldFilter;
                if (ImGui.BeginCombo("##WorldFilter", worldLabel))
                {
                    if (ImGui.Selectable("All Worlds", string.IsNullOrEmpty(filterOptions.WorldFilter)))
                    {
                        filterOptions.WorldFilter = string.Empty;
                        filterVersion++;
                    }

                    foreach (var w in cachedWorlds)
                    {
                        if (ImGui.Selectable(w, string.Equals(filterOptions.WorldFilter, w, StringComparison.OrdinalIgnoreCase)))
                        {
                            filterOptions.WorldFilter = w;
                            filterVersion++;
                        }
                    }

                    ImGui.EndCombo();
                }

                ImGui.SetNextItemWidth(-1);
                var distLabel = filterOptions.OnlyOutdoorLocations
                    ? "Outdoor / World"
                    : (filterOptions.DistrictFilter is { } d && d != HousingDistrict.Unknown ? FormatDistrictDisplay(d) : "All Locations");
                if (ImGui.BeginCombo("##DistFilter", distLabel))
                {
                    if (ImGui.Selectable("All Locations", filterOptions.DistrictFilter is null && !filterOptions.OnlyOutdoorLocations))
                    {
                        filterOptions.DistrictFilter = null;
                        filterOptions.OnlyOutdoorLocations = false;
                        filterVersion++;
                    }

                    if (ImGui.Selectable("Outdoor / World", filterOptions.OnlyOutdoorLocations))
                    {
                        filterOptions.DistrictFilter = null;
                        filterOptions.OnlyOutdoorLocations = true;
                        filterVersion++;
                    }

                    foreach (HousingDistrict hd in new[]
                             {
                                 HousingDistrict.Mist,
                                 HousingDistrict.LavenderBeds,
                                 HousingDistrict.Goblet,
                                 HousingDistrict.Shirogane,
                                 HousingDistrict.Empyreum,
                             })
                    {
                        if (ImGui.Selectable(FormatDistrictDisplay(hd), !filterOptions.OnlyOutdoorLocations && filterOptions.DistrictFilter == hd))
                        {
                            filterOptions.OnlyOutdoorLocations = false;
                            filterOptions.DistrictFilter = hd;
                            filterVersion++;
                        }
                    }

                    ImGui.EndCombo();
                }

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                // 4. Tags Header + Circle-i Legend + ANY/ALL Toggle
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(new Vector4(0.68f, 0.74f, 0.84f, 1f), "TAGS");
                ImGui.SameLine(0, 5f * uiScale);
                using (uiBuilder.IconFontFixedWidthHandle.Push())
                {
                    ImGui.TextColored(new Vector4(0.54f, 0.68f, 0.86f, 0.92f), FontAwesomeIcon.InfoCircle.ToIconString());
                }
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(
                        "Tag Controls (same color = same group):\n" +
                        "• Left-Click: Select tag\n" +
                        "• Right-Click: Exclude / hide tag\n" +
                        "• Shift + Left-Click: Select entire group (sets Match: ANY)\n" +
                        "• Shift + Right-Click: Exclude / hide entire group");
                }

                var modeLabel = filterOptions.RequireAllSelectedTags ? "Match: ALL" : "Match: ANY";
                var modeW = ImGui.CalcTextSize(modeLabel).X + (16f * uiScale);
                ImGui.SameLine(Math.Max(74f * uiScale, ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX() - modeW));
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.20f, 0.25f, 0.34f, 0.92f));
                if (ImGui.SmallButton(modeLabel))
                {
                    filterOptions.RequireAllSelectedTags = !filterOptions.RequireAllSelectedTags;
                    config.RequireAllSelectedTags = filterOptions.RequireAllSelectedTags;
                    saveConfig();
                    filterVersion++;
                }
                ImGui.PopStyleColor();

                // Reserve space at bottom for Web Enhancement + Sort dropdowns
                var bottomFooterHeight = (config.EnableWebVenueDirectories ? 64f : 34f) * uiScale;
                var tagsListHeight = Math.Max(64f * uiScale, ImGui.GetContentRegionAvail().Y - bottomFooterHeight);

                ImGui.BeginChild("##SidebarTagsScroll", new Vector2(-1, tagsListHeight), false);
                try
                {
                    for (var i = 0; i < cachedAllTagNames.Count; i++)
                    {
                        var tag = cachedAllTagNames[i];
                        DrawSidebarLedTagButton(tag, i);
                    }
                }
                finally
                {
                    ImGui.EndChild();
                }

                ImGui.Separator();
                ImGui.Spacing();

                // 5. Pinned Bottom: Web Enhancement above Sort
                if (config.EnableWebVenueDirectories)
                {
                    ImGui.SetNextItemWidth(-1);
                    var webLabel = config.WebVenueMode switch
                    {
                        WebVenueDisplayMode.IncludeLiveConfirmed => "Web: +Live Open",
                        WebVenueDisplayMode.IncludeScheduledOpen => "Web: +Scheduled",
                        _ => "Web: Enrich PF",
                    };
                    if (ImGui.BeginCombo("##WebVenueMode", webLabel))
                    {
                        DrawWebModeOption("Enrich PF Only", WebVenueDisplayMode.EnrichOnly);
                        DrawWebModeOption("+Live (Confirmed Open)", WebVenueDisplayMode.IncludeLiveConfirmed);
                        DrawWebModeOption("+Sched (Scheduled / 24/7)", WebVenueDisplayMode.IncludeScheduledOpen);
                        ImGui.EndCombo();
                    }
                }

                ImGui.SetNextItemWidth(-1);
                var sortLabel = filterOptions.SortMode switch
                {
                    VenueSortMode.NameAscending => "Sort: Name (A-Z)",
                    VenueSortMode.OpenNowFirst => "Sort: Open Now",
                    VenueSortMode.RecentlySeen => "Sort: Recently Seen",
                    VenueSortMode.WorldAscending => "Sort: World (A-Z)",
                    VenueSortMode.TimeRemainingDescending => "Sort: Time Left",
                    _ => "Sort: Name (A-Z)",
                };
                if (ImGui.BeginCombo("##SortMode", sortLabel))
                {
                    DrawSortOption("Name (A-Z)", VenueSortMode.NameAscending);
                    DrawSortOption("Open Now", VenueSortMode.OpenNowFirst);
                    DrawSortOption("Recently Seen", VenueSortMode.RecentlySeen);
                    DrawSortOption("World (A-Z)", VenueSortMode.WorldAscending);
                    DrawSortOption("Time Left", VenueSortMode.TimeRemainingDescending);
                    ImGui.EndCombo();
                }
            }
            finally
            {
                ImGui.PopStyleVar();
            }
        }
        finally
        {
            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(2);
        }
    }

    private void DrawRightWorkspace(float width, float height, bool overlayOpen)
    {
        ImGui.BeginChild(
            "##RightWorkspace",
            new Vector2(width, height),
            false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            var uiScale = ImGuiHelpers.GlobalScale;
            var hasEnded = recentlyEndedVenues.Count > 0;
            var availY = ImGui.GetContentRegionAvail().Y;
            var minListHeight = 130f * uiScale;
            var itemSpacingY = ImGui.GetStyle().ItemSpacing.Y;
            var splitterH = Math.Max(6f, 6f * uiScale);
            var smallBtnH = ImGui.GetTextLineHeight() + (2f * uiScale);

            var endedHeaderOverhead = !hasEnded
                ? 0f
                : (showRecentlyEnded
                    ? (itemSpacingY * 3f) + splitterH + smallBtnH + (2f * uiScale)
                    : itemSpacingY + smallBtnH + (2f * uiScale));

            var desiredEndedHeight = hasEnded && showRecentlyEnded ? config.RecentlyEndedPaneHeight * uiScale : 0f;
            var maxBottom = Math.Max(0f, availY - minListHeight - endedHeaderOverhead);
            var endedPaneHeight = MathF.Floor(Math.Min(desiredEndedHeight, maxBottom));
            var listHeight = MathF.Floor(Math.Max(
                minListHeight,
                availY - endedPaneHeight - endedHeaderOverhead));

            DrawTwoLineVenueList(listHeight, overlayOpen);

            if (hasEnded)
            {
                if (showRecentlyEnded)
                {
                    DrawHorizontalSplitter(
                        "##RecentlyEndedSplitter",
                        config.RecentlyEndedPaneHeight,
                        defaultUnscaledHeight: 140f,
                        minUnscaled: 72f,
                        maxUnscaled: 520f,
                        uiScale,
                        next => config.RecentlyEndedPaneHeight = next);
                }

                DrawRecentlyEndedSection(Math.Max(56f * uiScale, endedPaneHeight));
            }
        }
        finally
        {
            ImGui.EndChild();
        }
    }

    private void DrawTwoLineVenueList(float height, bool overlayOpen)
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.08f, 0.09f, 0.12f, 0.94f));
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.24f, 0.27f, 0.34f, 0.65f));
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 8f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f * uiScale, 6f * uiScale));

        var visible = ImGui.BeginChild("##TwoLineVenueList", new Vector2(0, height), true);
        try
        {
            if (!visible)
                return;

            if (visibleVenues.Count == 0)
            {
                ImGui.Spacing();
                ImGui.TextWrapped(allVenues.Count == 0
                    ? "No Party Finder listings captured yet. Click 'Scan PF' above or open the in-game Party Finder (Other tab) to populate venues."
                    : "No venues match your current search or sidebar filters.");
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var cardHeight = MathF.Round(56f * uiScale);
            var cardGap = MathF.Round(4f * uiScale);
            var rowStep = cardHeight + cardGap;

            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0f, cardGap));
            var clipper = new ImGuiListClipper();
            clipper.Begin(visibleVenues.Count, rowStep);
            try
            {
                while (clipper.Step())
                {
                    for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    {
                        DrawTwoLineVenueCard(visibleVenues[i], i, cardHeight, now, uiScale, overlayOpen);
                    }
                }
            }
            finally
            {
                clipper.End();
                ImGui.PopStyleVar();
            }
        }
        finally
        {
            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(2);
        }
    }

    private void DrawTwoLineVenueCard(
        ConsolidatedVenue venue,
        int rowIndex,
        float cardHeight,
        DateTimeOffset nowUtc,
        float uiScale,
        bool overlayOpen)
    {
        ImGui.PushID(rowIndex);
        var isSelected = string.Equals(selectedVenueKey, venue.ConsolidationKey, StringComparison.OrdinalIgnoreCase);
        var cardWidth = Math.Max(120f, ImGui.GetContentRegionAvail().X);
        var cardMin = ImGui.GetCursorScreenPos();
        var cardMax = new Vector2(cardMin.X + cardWidth, cardMin.Y + cardHeight);
        var drawList = ImGui.GetWindowDrawList();

        // Reserve full card rect and advance cursor cleanly so clipper row stride stays exact
        ImGui.Dummy(new Vector2(cardWidth, cardHeight));

        var mousePos = ImGui.GetMousePos();
        var cardHovered = !overlayOpen &&
                          ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByPopup) &&
                          mousePos.X >= cardMin.X && mousePos.X <= cardMax.X &&
                          mousePos.Y >= cardMin.Y && mousePos.Y <= cardMax.Y;

        var bgCol = isSelected
            ? new Vector4(0.17f, 0.24f, 0.34f, 0.96f)
            : cardHovered
                ? new Vector4(0.14f, 0.16f, 0.22f, 0.95f)
                : (rowIndex % 2 == 0
                    ? new Vector4(0.11f, 0.12f, 0.16f, 0.90f)
                    : new Vector4(0.125f, 0.135f, 0.175f, 0.90f));
        var borderCol = isSelected
            ? new Vector4(0.38f, 0.68f, 0.98f, 0.95f)
            : new Vector4(0.22f, 0.25f, 0.32f, 0.55f);

        drawList.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(bgCol), 6f);
        drawList.AddRect(cardMin, cardMax, ImGui.GetColorU32(borderCol), 6f, 0, isSelected ? 1.5f : 1f);
        if (isSelected)
        {
            drawList.AddRectFilled(
                cardMin,
                new Vector2(cardMin.X + (3.5f * uiScale), cardMax.Y),
                ImGui.GetColorU32(new Vector4(0.40f, 0.75f, 1.0f, 1f)),
                6f);
        }

        var padX = 10f * uiScale;
        var line1Y = cardMin.Y + (6f * uiScale);
        var line2Y = cardMin.Y + (30f * uiScale);
        var savedCursor = ImGui.GetCursorScreenPos();
        var buttonOrTagHovered = false;
        var buttonOrTagClicked = false;

        // ── LINE 1: Bold Venue Name + Source Chip + Greyed Description + Right-Aligned Time + PF Hexagon/Flag Icon ──
        var hasPfEntry = !venue.IsWebOnly && venue.PrimaryListingId != 0 && venue.Shouters.Count > 0;
        var pfIconSize = hasPfEntry ? MathF.Round(19f * uiScale) : 0f;
        var timeRightX = hasPfEntry
            ? (cardMax.X - padX - pfIconSize - (7f * uiScale))
            : (cardMax.X - padX);

        if (hasPfEntry)
        {
            var pfMin = new Vector2(cardMax.X - padX - pfIconSize, line1Y - (0.5f * uiScale));
            ImGui.SetCursorScreenPos(pfMin);
            var pfClicked = ImGui.InvisibleButton($"##pf_hex_{rowIndex}", new Vector2(pfIconSize, pfIconSize));
            var pfHovered = ImGui.IsItemHovered();
            var pfActive = ImGui.IsItemActive();

            DrawPfHexagonFlagIcon(drawList, pfMin, pfIconSize, pfHovered, pfActive, uiScale);

            if (pfHovered)
            {
                buttonOrTagHovered = true;
                ImGui.BeginTooltip();
                ImGui.PushTextWrapPos(460f * uiScale);
                var primaryShouter = venue.Shouters[0];
                var remSec = venue.GetEffectiveMaxSecondsRemaining(nowUtc);
                var remPart = remSec > 0 ? $" · ends in {FormatEndsInShort(remSec)}" : string.Empty;
                var extraPart = venue.ShouterCount > 1 ? $" (+{venue.ShouterCount - 1} more)" : string.Empty;
                ImGui.TextDisabled($"{primaryShouter.Raw.CreatorName} @ {primaryShouter.Raw.CurrentWorld}{remPart}{extraPart}");
                ImGui.TextUnformatted(config.ShowRawDescriptionToggle ? venue.PrimaryRawDescription : venue.PrimaryNormalizedDescription);
                ImGui.PopTextWrapPos();
                ImGui.EndTooltip();
            }

            if (pfClicked)
            {
                buttonOrTagClicked = true;
                scanner.TryOpenListingInNativePf(venue.PrimaryListingId);
            }
        }

        var scheduleDisplay = venue.Schedule?.FormatForLocalDisplay(nowUtc, TimeZoneInfo.Local, config.Use24HourTime);
        var hasSchedule = scheduleDisplay is not null && scheduleDisplay.Status != ScheduleStatus.Unknown;
        var timeText = hasSchedule ? scheduleDisplay!.ShortText : (venue.ScheduleHint ?? string.Empty);
        var timeWidth = string.IsNullOrEmpty(timeText) ? 0f : ImGui.CalcTextSize(timeText).X + (12f * uiScale);
        var line1RightLimit = timeRightX - timeWidth;

        // Draw Time just left of the PF icon on Line 1 (passive text: clicking opens bottom Detail Pane)
        if (!string.IsNullOrEmpty(timeText))
        {
            var tSize = ImGui.CalcTextSize(timeText);
            var tPos = new Vector2(timeRightX - tSize.X, line1Y + (1f * uiScale));
            var tColor = hasSchedule
                ? GetScheduleColor(scheduleDisplay!.Status)
                : new Vector4(0.78f, 0.76f, 0.90f, 1f);
            drawList.AddText(tPos, ImGui.GetColorU32(tColor), timeText);

            if (cardHovered && !buttonOrTagHovered &&
                mousePos.X >= tPos.X - 4f && mousePos.X <= timeRightX + 2f &&
                mousePos.Y >= line1Y && mousePos.Y <= line1Y + (20f * uiScale) &&
                hasSchedule && !string.IsNullOrEmpty(scheduleDisplay!.TooltipText))
            {
                ImGui.SetTooltip(scheduleDisplay.TooltipText);
            }
        }

        // Draw Bold Venue Name on left of Line 1
        var curX = cardMin.X + padX;
        var nameColor = venue.IsLikelyVenue
            ? new Vector4(0.96f, 0.97f, 1.0f, 1f)
            : new Vector4(0.66f, 0.66f, 0.70f, 1f);
        var maxNameW = Math.Max(80f * uiScale, (line1RightLimit - curX) * 0.52f);
        var nameWidth = DrawBoldTitleText(drawList, new Vector2(curX, line1Y - (1f * uiScale)), venue.DisplayName, nameColor, maxNameW, uiScale);
        curX += nameWidth + (8f * uiScale);

        // Compact source chip: PF/V, PF(x2)/P, PF(x2)/V/P, V, P (hidden when plain single PF ad)
        if (venue.IsWebOnly || venue.ShouterCount > 1 || venue.WebSources.Count > 0)
        {
            var srcLabel = FormatSourceColumnLabel(venue);
            var srcSize = ImGui.CalcTextSize(srcLabel);
            var chipW = srcSize.X + (10f * uiScale);
            if (curX + chipW < line1RightLimit)
            {
                var chipMin = new Vector2(curX, line1Y + (1f * uiScale));
                var chipMax = new Vector2(curX + chipW, line1Y + (18f * uiScale));
                var chipTextCol = venue.IsWebOnly
                    ? (venue.IsWebLiveConfirmed ? new Vector4(0.42f, 0.92f, 0.86f, 1f) : new Vector4(0.96f, 0.78f, 0.42f, 1f))
                    : (venue.ShouterCount > 1 ? new Vector4(1.0f, 0.84f, 0.38f, 1f) : new Vector4(0.58f, 0.88f, 0.94f, 1f));
                drawList.AddRectFilled(chipMin, chipMax, ImGui.GetColorU32(new Vector4(chipTextCol.X * 0.25f, chipTextCol.Y * 0.25f, chipTextCol.Z * 0.25f, 0.75f)), 8f);
                drawList.AddText(new Vector2(curX + (5f * uiScale), line1Y + (1f * uiScale)), ImGui.GetColorU32(chipTextCol), srcLabel);
                curX += chipW + (8f * uiScale);
            }
        }

        // Optional [Hiring Only] / [Not Venue?] badge when Hide Non-Venues is unchecked
        if (!venue.IsLikelyVenue)
        {
            var flagLabel = venue.IsHiringOnly ? "[Hiring Only]" : "[Not Venue?]";
            var flagSize = ImGui.CalcTextSize(flagLabel);
            if (curX + flagSize.X < line1RightLimit)
            {
                drawList.AddText(
                    new Vector2(curX, line1Y + (1f * uiScale)),
                    ImGui.GetColorU32(new Vector4(0.86f, 0.64f, 0.44f, 0.95f)),
                    flagLabel);
                curX += flagSize.X + (8f * uiScale);
            }
        }

        // Non-bold, slightly greyed single-line Description (clicking opens bottom Detail Pane)
        var descText = !string.IsNullOrWhiteSpace(venue.FlavorDescription)
            ? venue.FlavorDescription.Replace('\n', ' ').Replace('\r', ' ')
            : string.Empty;
        var availDescW = line1RightLimit - curX;
        if (!string.IsNullOrEmpty(descText) && availDescW > 36f * uiScale)
        {
            var clippedDesc = ClipSingleLineText(descText, availDescW);
            var descPos = new Vector2(curX, line1Y + (1.5f * uiScale));
            var descCol = venue.IsLikelyVenue
                ? new Vector4(0.70f, 0.73f, 0.79f, 0.96f)
                : new Vector4(0.54f, 0.56f, 0.60f, 0.90f);
            drawList.AddText(descPos, ImGui.GetColorU32(descCol), clippedDesc);
        }

        // ── LINE 2: Dynamic Tag Bubbles on Left + Globe Icon & Clickable Location on Far Right ──
        var locLabel = venue.Address?.DisplayString ?? "No Location";
        var locTextW = ImGui.CalcTextSize(locLabel).X;
        var locBtnW = locTextW + (16f * uiScale);
        var hasWeb = venue.Urls.Count > 0;
        var globeBtnW = hasWeb ? (26f * uiScale) : 0f;
        var rightClusterW = locBtnW + (hasWeb ? globeBtnW + (5f * uiScale) : 0f);
        var rightClusterX = Math.Max(cardMin.X + padX + (80f * uiScale), cardMax.X - padX - rightClusterW);
        var maxTagsRightX = rightClusterX - (10f * uiScale);

        // Fit as many clickable Tag Bubbles as fit in [cardMin.X + padX .. maxTagsRightX]
        var tagCursorX = cardMin.X + padX;
        var tags = venue.Tags;
        var overflowReservation = (32f * uiScale);
        var drawnTagCount = 0;

        for (var t = 0; t < tags.Count; t++)
        {
            var tag = tags[t];
            var bubbleW = MeasureTagBubbleWidth(tag, uiScale);
            var isLast = t == tags.Count - 1;
            var limitX = isLast ? maxTagsRightX : (maxTagsRightX - overflowReservation);

            if (tagCursorX + bubbleW > limitX && drawnTagCount > 0)
                break;
            if (tagCursorX + bubbleW > maxTagsRightX)
                break;

            ImGui.SetCursorScreenPos(new Vector2(tagCursorX, line2Y));
            if (DrawInteractiveTagBubble(tag, $"row_{rowIndex}_t_{t}", uiScale, ref buttonOrTagHovered))
                buttonOrTagClicked = true;

            tagCursorX += bubbleW + (4f * uiScale);
            drawnTagCount++;
        }

        if (drawnTagCount < tags.Count)
        {
            var rem = tags.Count - drawnTagCount;
            var moreText = $"+{rem}";
            var morePos = new Vector2(tagCursorX + (2f * uiScale), line2Y + (2f * uiScale));
            drawList.AddText(morePos, ImGui.GetColorU32(new Vector4(0.62f, 0.66f, 0.74f, 0.95f)), moreText);
            var moreW = ImGui.CalcTextSize(moreText).X + (6f * uiScale);
            if (cardHovered && !buttonOrTagHovered &&
                mousePos.X >= tagCursorX && mousePos.X <= tagCursorX + moreW &&
                mousePos.Y >= line2Y && mousePos.Y <= line2Y + (20f * uiScale))
            {
                ImGui.SetTooltip(string.Join(" · ", tags));
            }
        }

        // Far Right: Globe button + Clickable Location button (Left-click = Travel, Right-click = Menu)
        var actionX = rightClusterX;
        if (hasWeb)
        {
            ImGui.SetCursorScreenPos(new Vector2(actionX, line2Y - (1f * uiScale)));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.28f, 0.42f, 0.92f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.38f, 0.58f, 1f));
            if (DrawIconButton(FontAwesomeIcon.Globe, $"##globe_{rowIndex}", new Vector2(globeBtnW, 21f * uiScale)))
            {
                buttonOrTagClicked = true;
                OpenUrlSafe(venue.Urls[0]);
            }
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar();

            if (ImGui.IsItemHovered())
            {
                buttonOrTagHovered = true;
                var extraHint = venue.Urls.Count > 1 ? $"\nRight-click for all {venue.Urls.Count} links" : string.Empty;
                ImGui.SetTooltip($"{venue.Urls[0]}{extraHint}");
            }
            if (venue.Urls.Count > 1 && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                buttonOrTagClicked = true;
                ImGui.OpenPopup($"##GlobeLinksPopup_{rowIndex}");
            }

            if (ImGui.BeginPopup($"##GlobeLinksPopup_{rowIndex}"))
            {
                buttonOrTagHovered = true;
                for (var u = 0; u < venue.Urls.Count; u++)
                {
                    if (ImGui.MenuItem(EscapeImGuiLabel(venue.Urls[u])))
                        OpenUrlSafe(venue.Urls[u]);
                }
                ImGui.EndPopup();
            }

            actionX += globeBtnW + (5f * uiScale);
        }

        ImGui.SetCursorScreenPos(new Vector2(actionX, line2Y - (1f * uiScale)));
        DrawClickableLocationPill(venue, $"loc_{rowIndex}", locLabel, locBtnW, 21f * uiScale, ref buttonOrTagHovered, ref buttonOrTagClicked);

        // Restore cursor after manual card placement
        ImGui.SetCursorScreenPos(savedCursor);

        // Clicking anywhere on the card EXCEPT a tag bubble or action button opens the Venue Details overlay
        if (cardHovered && !buttonOrTagHovered && !buttonOrTagClicked && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            selectedVenueKey = venue.ConsolidationKey;
            detailOpenedFrame = ImGui.GetFrameCount();
            BringToFront();
        }
        else if (cardHovered && !buttonOrTagHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            ImGui.OpenPopup($"##LocCtx_loc_{rowIndex}");
        }

        ImGui.PopID();
    }

    private void DrawClickableLocationPill(
        ConsolidatedVenue venue,
        string popupSuffix,
        string label,
        float width,
        float height,
        ref bool interactiveHovered,
        ref bool interactiveClicked)
    {
        var hasNavAddr = venue.Address is { IsNavigable: true };
        var homeRegion = filterOptions.PlayerHomeRegion;
        var targetRegion = venue.PrimaryRegion;
        var isReachable = WorldCatalog.CanTravelBetweenRegions(homeRegion, targetRegion);
        var canTravel = hasNavAddr && isReachable;

        var pillBg = canTravel
            ? (venue.AddressFromWebsite
                ? new Vector4(0.30f, 0.27f, 0.11f, 0.92f)
                : new Vector4(0.13f, 0.34f, 0.30f, 0.92f))
            : hasNavAddr
                ? new Vector4(0.28f, 0.24f, 0.16f, 0.88f)
                : new Vector4(0.17f, 0.18f, 0.22f, 0.78f);
        var pillHover = canTravel
            ? (venue.AddressFromWebsite
                ? new Vector4(0.40f, 0.36f, 0.15f, 1.0f)
                : new Vector4(0.17f, 0.46f, 0.38f, 1.0f))
            : new Vector4(0.24f, 0.26f, 0.32f, 0.95f);
        var textCol = canTravel
            ? (venue.AddressFromWebsite
                ? new Vector4(0.98f, 0.91f, 0.54f, 1f)
                : new Vector4(0.66f, 0.96f, 0.88f, 1f))
            : hasNavAddr
                ? new Vector4(0.92f, 0.78f, 0.48f, 1f)
                : new Vector4(0.55f, 0.58f, 0.64f, 1f);

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8f * ImGuiHelpers.GlobalScale, 2f));
        ImGui.PushStyleColor(ImGuiCol.Button, pillBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, pillHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, pillHover);
        ImGui.PushStyleColor(ImGuiCol.Text, textCol);

        if (ImGui.Button($"{EscapeImGuiLabel(label)}##btn_{popupSuffix}", new Vector2(width, height)))
        {
            interactiveClicked = true;
            if (canTravel)
            {
                if (!config.ConfirmBeforeLifestreamTravel || ImGui.GetIO().KeyCtrl)
                    lifestream.TravelTo(venue.Address!);
                else
                    lifestream.NotifyCtrlClickRequired();
            }
            else if (hasNavAddr && !isReachable)
            {
                lifestream.CopyLocation(venue.Address!);
            }
        }

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        if (ImGui.IsItemHovered())
        {
            interactiveHovered = true;
            if (hasNavAddr && !isReachable)
                ImGui.SetTooltip($"Unreachable from {homeRegion} ({targetRegion}) — click to copy");
            else if (canTravel && venue.AddressFromWebsite)
                ImGui.SetTooltip("Location found on venue website (not listed in PF ad)");
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            interactiveClicked = true;
            ImGui.OpenPopup($"##LocCtx_{popupSuffix}");
        }

        if (ImGui.BeginPopup($"##LocCtx_{popupSuffix}"))
        {
            interactiveHovered = true;
            ImGui.BeginDisabled(!canTravel);
            if (ImGui.MenuItem($"Travel via Lifestream ({venue.Address?.ToLifestreamCommand() ?? "unavailable"})"))
                lifestream.TravelTo(venue.Address!);
            ImGui.EndDisabled();

            ImGui.BeginDisabled(!hasNavAddr);
            if (ImGui.MenuItem("Copy Address"))
                lifestream.CopyLocation(venue.Address!);
            ImGui.EndDisabled();

            if (ImGui.MenuItem("Copy PF Listing Text"))
            {
                var copyRaw = ImGui.GetIO().KeyShift || config.ShowRawDescriptionToggle;
                var textToCopy = copyRaw ? venue.PrimaryRawDescription : venue.PrimaryNormalizedDescription;
                lifestream.CopyText(textToCopy, copyRaw ? "Copied raw PF listing to clipboard." : "Copied PF listing to clipboard.");
            }

            var hasNativePf = !venue.IsWebOnly && venue.PrimaryListingId != 0;
            ImGui.BeginDisabled(!hasNativePf);
            if (ImGui.MenuItem("Open in Native Party Finder"))
                scanner.TryOpenListingInNativePf(venue.PrimaryListingId);
            ImGui.EndDisabled();

            ImGui.Separator();
            if (ImGui.MenuItem("Hide Venue Permanently"))
            {
                config.PermanentlyHiddenVenueKeys.Add(venue.ConsolidationKey);
                filterOptions.HiddenVenueKeys.Add(venue.ConsolidationKey);
                filterVersion++;
                saveConfig();
                if (string.Equals(selectedVenueKey, venue.ConsolidationKey, StringComparison.OrdinalIgnoreCase))
                    selectedVenueKey = null;
            }

            ImGui.EndPopup();
        }
    }

    private void DrawInWindowVenueDetailOverlay(ConsolidatedVenue venue, Vector2 areaMin, Vector2 areaMax, bool hasTopLightbox)
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        var areaSize = areaMax - areaMin;
        if (areaSize.X < 100f || areaSize.Y < 100f)
            return;

        var subW = Math.Min(860f * uiScale, areaSize.X - (40f * uiScale));
        var subH = Math.Min(areaSize.Y * 0.86f, areaSize.Y - (32f * uiScale));
        var subLocalPos = new Vector2(
            MathF.Round((areaSize.X - subW) * 0.5f),
            MathF.Round((areaSize.Y - subH) * 0.5f));

        ImGui.SetCursorScreenPos(areaMin);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.02f, 0.03f, 0.05f, 0.76f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f);

        var backdropVisible = ImGui.BeginChild(
            "##InWindowDetailBackdrop",
            areaSize,
            false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if (backdropVisible)
            {
                ImGui.BeginDisabled(hasTopLightbox);

                // Full-area input catcher absorbs clicks/hover outside the detail card so UI behind never reacts
                ImGui.SetCursorPos(Vector2.Zero);
                var backdropClicked = ImGui.InvisibleButton("##DetailBackdropCatcher", areaSize);

                var subMin = areaMin + subLocalPos;
                var subMax = subMin + new Vector2(subW, subH);
                ImGui.GetWindowDrawList().AddRectFilled(
                    subMin - new Vector2(5f * uiScale, 5f * uiScale),
                    subMax + new Vector2(5f * uiScale, 7f * uiScale),
                    ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.52f)),
                    12f);

                ImGui.SetCursorPos(subLocalPos);
                ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.105f, 0.12f, 0.16f, 0.99f));
                ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.36f, 0.62f, 0.92f, 0.90f));
                ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 10f);
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16f * uiScale, 12f * uiScale));

                var visible = ImGui.BeginChild("##InWindowVenueDetailCard", new Vector2(subW, subH), true);
                try
                {
                    if (visible)
                        DrawVenueDetailContents(venue, uiScale);
                }
                finally
                {
                    ImGui.EndChild();
                    ImGui.PopStyleVar(2);
                    ImGui.PopStyleColor(2);
                }

                ImGui.EndDisabled();

                if (!hasTopLightbox &&
                    backdropClicked &&
                    ImGui.GetFrameCount() > detailOpenedFrame &&
                    !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
                {
                    selectedVenueKey = null;
                }
            }
        }
        finally
        {
            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor();
        }
    }

    private void DrawVenueDetailContents(ConsolidatedVenue venue, float uiScale)
    {
            // Header Line: Venue Title + Location + Schedule + Raw Toggle + Hide + Top-Right 'X' Button
            var closeBtnW = 26f * uiScale;
            var headerStartPos = ImGui.GetCursorPos();

            ImGui.TextColored(new Vector4(1f, 0.93f, 0.64f, 1f), venue.DisplayName);

            if (venue.Address is { } addr)
            {
                ImGui.SameLine();
                var dummyHover = false;
                var dummyClick = false;
                var locW = ImGui.CalcTextSize(addr.DisplayString).X + (18f * uiScale);
                DrawClickableLocationPill(venue, "detail_hdr", addr.DisplayString, locW, 20f * uiScale, ref dummyHover, ref dummyClick);

                if (!string.IsNullOrEmpty(addr.DataCenter))
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled($"({addr.DataCenter})");
                }
            }

            var detailNow = DateTimeOffset.UtcNow;
            if (venue.Schedule is { } detailSched)
            {
                var schedDisplay = detailSched.FormatForLocalDisplay(detailNow, TimeZoneInfo.Local, config.Use24HourTime);
                if (schedDisplay.Status != ScheduleStatus.Unknown)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(GetScheduleColor(schedDisplay.Status), $"[{schedDisplay.ShortText}]");
                    if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(schedDisplay.TooltipText))
                        ImGui.SetTooltip(schedDisplay.TooltipText);
                }
            }
            else if (!string.IsNullOrEmpty(venue.ScheduleHint))
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(0.85f, 0.80f, 1f, 1f), $"[{venue.ScheduleHint}]");
            }

            var remSec = venue.GetEffectiveMaxSecondsRemaining(detailNow);
            if (remSec > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled($"(ends in {FormatEndsInShort(remSec)})");
            }

            ImGui.SameLine();
            var showRaw = config.ShowRawDescriptionToggle;
            if (ImGui.Checkbox("Raw", ref showRaw))
            {
                config.ShowRawDescriptionToggle = showRaw;
                saveConfig();
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Hide Venue"))
            {
                config.PermanentlyHiddenVenueKeys.Add(venue.ConsolidationKey);
                filterOptions.HiddenVenueKeys.Add(venue.ConsolidationKey);
                filterVersion++;
                saveConfig();
                selectedVenueKey = null;
                return;
            }

            // Top-right 'X' close button
            var rightCloseX = ImGui.GetWindowContentRegionMax().X - closeBtnW;
            if (rightCloseX > ImGui.GetCursorPosX() + (8f * uiScale))
            {
                ImGui.SameLine();
                ImGui.SetCursorPos(new Vector2(rightCloseX, headerStartPos.Y));
            }
            else
            {
                ImGui.SameLine();
            }

            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.26f, 0.20f, 0.22f, 0.90f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.68f, 0.24f, 0.26f, 1f));
            if (DrawIconButton(FontAwesomeIcon.Times, "##CloseDetailX", new Vector2(closeBtnW, 22f * uiScale)))
            {
                ImGui.PopStyleColor(2);
                ImGui.PopStyleVar();
                selectedVenueKey = null;
                return;
            }
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar();

            ImGui.Separator();

            // 1. Centered, Larger Venue Banner (click -> opens full-window image overlay on top)
            if (!string.IsNullOrWhiteSpace(venue.WebBannerUrl))
            {
                if (bannerCache.TryGetTexture(venue.WebBannerUrl, out var bannerTex, out var bannerLoading) && bannerTex is not null)
                {
                    var availW = ImGui.GetContentRegionAvail().X;
                    var maxW = Math.Min(620f * uiScale, Math.Max(180f * uiScale, availW - (20f * uiScale)));
                    var maxH = 220f * uiScale;
                    var texW = Math.Max(1f, bannerTex.Width);
                    var texH = Math.Max(1f, bannerTex.Height);
                    var scale = Math.Min(maxW / texW, maxH / texH);
                    var drawSize = new Vector2(MathF.Round(texW * scale), MathF.Round(texH * scale));

                    var centerX = ImGui.GetCursorPosX() + Math.Max(0f, (availW - drawSize.X) * 0.5f);
                    ImGui.SetCursorPosX(centerX);

                    var imgMin = ImGui.GetCursorScreenPos();
                    ImGui.Image(bannerTex.Handle, drawSize);
                    var imgMax = imgMin + drawSize;
                    var hoveredImg = ImGui.IsItemHovered();
                    ImGui.GetWindowDrawList().AddRect(
                        imgMin,
                        imgMax,
                        ImGui.GetColorU32(hoveredImg
                            ? new Vector4(0.48f, 0.78f, 1.0f, 0.95f)
                            : new Vector4(0.30f, 0.34f, 0.44f, 0.75f)),
                        4f,
                        0,
                        hoveredImg ? 1.5f : 1f);

                    if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
                    {
                        activeLightboxUrl = venue.WebBannerUrl;
                        lightboxOpenedFrame = ImGui.GetFrameCount();
                        BringToFront();
                    }
                }
                else if (bannerLoading)
                {
                    ImGui.TextDisabled("Loading venue banner...");
                }
            }

            // 2. Clickable Tag Bubbles directly BELOW the Venue Banner
            if (venue.Tags.Count > 0)
            {
                ImGui.Spacing();
                var tagAvailW = ImGui.GetContentRegionAvail().X;
                var lineUsed = 0f;
                for (var t = 0; t < venue.Tags.Count; t++)
                {
                    var tag = venue.Tags[t];
                    var bw = MeasureTagBubbleWidth(tag, uiScale);
                    if (t > 0 && lineUsed + bw + (5f * uiScale) <= tagAvailW)
                    {
                        ImGui.SameLine(0, 5f * uiScale);
                        lineUsed += bw + (5f * uiScale);
                    }
                    else
                    {
                        lineUsed = bw;
                    }

                    var dummyHover = false;
                    DrawInteractiveTagBubble(tag, $"detail_tag_{t}", uiScale, ref dummyHover);
                }
            }

            ImGui.Spacing();
            ImGui.TextWrapped(config.ShowRawDescriptionToggle
                ? venue.PrimaryRawDescription
                : venue.PrimaryNormalizedDescription);

            if (venue.WebSources.Count > 0)
            {
                var srcLabel = string.Join(", ", venue.WebSources);
                var ageText = FormatFreshnessAge(venue.WebLastModifiedUtc, detailNow);
                var webKind = venue.IsWebOnly
                    ? (venue.IsWebLiveConfirmed ? "Web-only (confirmed live today)" : "Web-only (recurring schedule / 24/7)")
                    : "Web-enriched PF";
                ImGui.TextColored(
                    new Vector4(0.45f, 0.88f, 0.85f, 1f),
                    $"Source: {srcLabel} — {webKind} (updated {ageText})");
            }

            var websiteScanning = false;
            IReadOnlyList<VenueSyncShell> displayShells = venue.SyncShells;
            if (config.EnableWebVenueDirectories && venue.Urls.Count > 0)
            {
                if (websiteSyncScraper.TryGetShells(venue.Urls, out var scrapedShells, out websiteScanning) && scrapedShells.Count > 0)
                    displayShells = WebDirectoryParsers.MergeSyncShells(venue.SyncShells, scrapedShells);
            }

            for (var sIdx = 0; sIdx < displayShells.Count; sIdx++)
            {
                var shell = displayShells[sIdx];
                ImGui.PushID($"sync_{sIdx}");
                ImGui.TextColored(new Vector4(0.45f, 0.90f, 0.88f, 1f), shell.DisplayText);
                ImGui.SameLine();
                if (ImGui.SmallButton("Copy ID##CopyWebSyncId"))
                    lifestream.CopyText(shell.Code, $"Copied {shell.ClientLabel} ID: {shell.Code}");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"Copy {shell.ClientLabel} Syncshell ID '{shell.Code}'");

                if (!string.IsNullOrWhiteSpace(shell.Password))
                {
                    ImGui.SameLine(0, 4);
                    if (ImGui.SmallButton("Copy PW##CopyWebSyncPw"))
                        lifestream.CopyText(shell.Password, $"Copied {shell.ClientLabel} password to clipboard.");
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip($"Copy {shell.ClientLabel} Syncshell password");
                }
                ImGui.PopID();
            }

            if (websiteScanning && displayShells.Count == 0)
            {
                ImGui.TextDisabled("Checking venue website for PlayerSync / Lightless syncshells...");
            }
            else if (config.EnableWebVenueDirectories &&
                     displayShells.Count == 0 &&
                     venue.Urls.Count > 0 &&
                     websiteSyncScraper.TryGetManualScanCandidate(venue.Urls, out var manualScanUrl, out var manualScanHost, out var manualScanning, out var manualDone) &&
                     !string.IsNullOrEmpty(manualScanUrl) &&
                     !manualScanning &&
                     !manualDone)
            {
                if (ImGui.SmallButton($"Scan {EscapeImGuiLabel(manualScanHost ?? "website")} for Syncshells##ManualScanSite"))
                    websiteSyncScraper.RequestManualScan(manualScanUrl);
            }

            if (venue.Urls.Count > 0)
            {
                ImGui.TextDisabled("Links:");
                for (var u = 0; u < venue.Urls.Count; u++)
                {
                    var url = venue.Urls[u];
                    ImGui.SameLine();
                    ImGui.PushID(u);
                    if (ImGui.SmallButton($"{EscapeImGuiLabel(url)}##urlbtn"))
                        OpenUrlSafe(url);
                    ImGui.PopID();
                }
            }

            // 3. Raw PF Shouters Table kept at the bottom
            ImGui.Spacing();
            if (venue.IsWebOnly)
            {
                ImGui.TextDisabled("No active in-game Party Finder shouters — listed via external web directory. Use 'Hide Venue' above to dismiss.");
            }
            else
            {
                ImGui.TextUnformatted($"Consolidated Shouters ({venue.ShouterCount}):");
                if (ImGui.BeginTable("ShoutersTable", 5, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
                {
                    ImGui.TableSetupColumn("Shouter", ImGuiTableColumnFlags.WidthFixed, 170f * uiScale);
                    ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthFixed, 96f * uiScale);
                    ImGui.TableSetupColumn("Ad Text", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("Ends", ImGuiTableColumnFlags.WidthFixed, 46f * uiScale);
                    ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 86f * uiScale);
                    ImGui.TableHeadersRow();

                    for (var i = 0; i < venue.Shouters.Count; i++)
                    {
                        var s = venue.Shouters[i];
                        ImGui.PushID(i);
                        ImGui.TableNextRow();

                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(s.Raw.CreatorName);

                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(s.Raw.CurrentWorld);

                        ImGui.TableNextColumn();
                        ImGui.TextWrapped(s.NormalizedDescription);

                        ImGui.TableNextColumn();
                        DrawEndsInCell(s.Raw.GetEffectiveSecondsRemaining(detailNow));

                        ImGui.TableNextColumn();
                        if (ImGui.SmallButton("Copy"))
                        {
                            var copyRaw = ImGui.GetIO().KeyShift || config.ShowRawDescriptionToggle;
                            var textToCopy = copyRaw ? s.Raw.RawDescription : s.NormalizedDescription;
                            lifestream.CopyText(textToCopy, copyRaw ? "Copied raw shouter PF to clipboard." : "Copied shouter PF to clipboard.");
                        }
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip("Copy this shouter's PF ad (Shift+Click for raw glyphs)");

                        ImGui.SameLine(0, 4);
                        if (ImGui.SmallButton("PF"))
                            scanner.TryOpenListingInNativePf(s.Raw.ListingId);

                        ImGui.PopID();
                    }

                    ImGui.EndTable();
                }
            }
    }

    private void DrawInWindowSettingsOverlay(Vector2 areaMin, Vector2 areaMax)
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        var areaSize = areaMax - areaMin;
        if (areaSize.X < 100f || areaSize.Y < 100f)
            return;

        var subW = Math.Min(700f * uiScale, areaSize.X - (36f * uiScale));
        var subH = Math.Min(540f * uiScale, areaSize.Y - (28f * uiScale));
        var subLocalPos = new Vector2(
            MathF.Round((areaSize.X - subW) * 0.5f),
            MathF.Round((areaSize.Y - subH) * 0.5f));

        ImGui.SetCursorScreenPos(areaMin);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.02f, 0.03f, 0.05f, 0.76f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f);

        var backdropVisible = ImGui.BeginChild(
            "##InWindowSettingsBackdrop",
            areaSize,
            false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if (backdropVisible)
            {
                // Full-area input catcher absorbs clicks/hover outside the Settings card so UI behind never reacts
                ImGui.SetCursorPos(Vector2.Zero);
                var backdropClicked = ImGui.InvisibleButton("##SettingsBackdropCatcher", areaSize);

                // Soft outer shadow behind centered Settings card
                var subMin = areaMin + subLocalPos;
                var subMax = subMin + new Vector2(subW, subH);
                ImGui.GetWindowDrawList().AddRectFilled(
                    subMin - new Vector2(5f * uiScale, 5f * uiScale),
                    subMax + new Vector2(5f * uiScale, 7f * uiScale),
                    ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.52f)),
                    12f);

                ImGui.SetCursorPos(subLocalPos);
                ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.11f, 0.125f, 0.165f, 0.99f));
                ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.36f, 0.62f, 0.92f, 0.92f));
                ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 10f);
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16f * uiScale, 14f * uiScale));

                var visible = ImGui.BeginChild("##InWindowSettingsSubWindow", new Vector2(subW, subH), true);
                try
                {
                    if (visible)
                    {
                        var closeW = 28f * uiScale;
                        var hdrY = ImGui.GetCursorPosY();
                        using (uiBuilder.IconFontFixedWidthHandle.Push())
                        {
                            ImGui.TextColored(new Vector4(0.45f, 0.76f, 1.0f, 1f), FontAwesomeIcon.Cog.ToIconString());
                        }
                        ImGui.SameLine(0, 8f * uiScale);
                        ImGui.TextColored(new Vector4(0.95f, 0.97f, 1.0f, 1f), "Advanced Party Finder — Settings");

                        ImGui.SameLine();
                        ImGui.SetCursorPos(new Vector2(ImGui.GetWindowContentRegionMax().X - closeW, hdrY - (2f * uiScale)));
                        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);
                        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.28f, 0.20f, 0.22f, 0.92f));
                        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.72f, 0.24f, 0.26f, 1f));
                        if (DrawIconButton(FontAwesomeIcon.Times, "##CloseSettingsOverlay", new Vector2(closeW, 24f * uiScale)))
                            showSettingsOverlay = false;
                        ImGui.PopStyleColor(2);
                        ImGui.PopStyleVar();

                        ImGui.Separator();
                        ImGui.Spacing();
                        settingsWindow.DrawEmbeddedContent();
                    }
                }
                finally
                {
                    ImGui.EndChild();
                    ImGui.PopStyleVar(2);
                    ImGui.PopStyleColor(2);
                }

                if (backdropClicked &&
                    ImGui.GetFrameCount() > settingsOpenedFrame &&
                    !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
                {
                    showSettingsOverlay = false;
                }
            }
        }
        finally
        {
            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor();
        }
    }

    private void DrawInWindowBannerLightbox(Vector2 areaMin, Vector2 areaMax)
    {
        var url = activeLightboxUrl;
        if (string.IsNullOrEmpty(url))
            return;

        var uiScale = ImGuiHelpers.GlobalScale;
        var areaSize = areaMax - areaMin;
        if (areaSize.X < 100f || areaSize.Y < 100f)
            return;

        bannerCache.TryGetTexture(url, out var tex, out _);
        var texW = Math.Max(1f, tex?.Width ?? 640);
        var texH = Math.Max(1f, tex?.Height ?? 360);

        var maxImgW = Math.Max(200f, areaSize.X - (36f * uiScale));
        var maxImgH = Math.Max(140f, areaSize.Y - (36f * uiScale));
        var scale = Math.Min(maxImgW / texW, maxImgH / texH);
        var imgSize = new Vector2(MathF.Round(texW * scale), MathF.Round(texH * scale));

        var imgLocalPos = new Vector2(
            MathF.Round((areaSize.X - imgSize.X) * 0.5f),
            MathF.Round((areaSize.Y - imgSize.Y) * 0.5f));

        ImGui.SetCursorScreenPos(areaMin);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.01f, 0.015f, 0.025f, 0.80f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f);

        var backdropVisible = ImGui.BeginChild(
            "##InWindowLightboxBackdrop",
            areaSize,
            false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if (backdropVisible)
            {
                // Clicking outside the image into the faded background exits the whole detail screen
                ImGui.SetCursorPos(Vector2.Zero);
                var backdropClicked = ImGui.InvisibleButton("##LightboxBackdropCatcher", areaSize);

                var imgMin = areaMin + imgLocalPos;
                var imgMax = imgMin + imgSize;
                ImGui.GetWindowDrawList().AddRectFilled(
                    imgMin - new Vector2(5f * uiScale, 5f * uiScale),
                    imgMax + new Vector2(5f * uiScale, 7f * uiScale),
                    ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.60f)),
                    8f);

                ImGui.SetCursorPos(imgLocalPos);
                ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.05f, 0.06f, 0.08f, 0.99f));
                ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.42f, 0.70f, 0.98f, 0.90f));
                ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f);
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);

                var visible = ImGui.BeginChild(
                    "##InWindowBannerLightbox",
                    imgSize,
                    true,
                    ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
                try
                {
                    if (visible)
                    {
                        if (tex is not null)
                            ImGui.Image(tex.Handle, imgSize);
                        else
                        {
                            ImGui.SetCursorPos(new Vector2(14f * uiScale, 14f * uiScale));
                            ImGui.TextDisabled("Loading image...");
                        }

                        // Floating top-right 'X' button closes just the image (returning to Venue Details)
                        var closeSize = 28f * uiScale;
                        var closePad = 8f * uiScale;
                        ImGui.SetCursorPos(new Vector2(Math.Max(closePad, imgSize.X - closeSize - closePad), closePad));
                        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);
                        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.12f, 0.12f, 0.16f, 0.86f));
                        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.76f, 0.22f, 0.24f, 0.98f));
                        if (DrawIconButton(FontAwesomeIcon.Times, "##CloseLightboxX", new Vector2(closeSize, closeSize)))
                            activeLightboxUrl = null;
                        ImGui.PopStyleColor(2);
                        ImGui.PopStyleVar();
                    }
                }
                finally
                {
                    ImGui.EndChild();
                    ImGui.PopStyleVar(2);
                    ImGui.PopStyleColor(2);
                }

                if (backdropClicked && ImGui.GetFrameCount() > lightboxOpenedFrame)
                {
                    activeLightboxUrl = null;
                    selectedVenueKey = null;
                }
            }
        }
        finally
        {
            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor();
        }
    }

    private static void DrawPfHexagonFlagIcon(
        ImDrawListPtr drawList,
        Vector2 min,
        float size,
        bool hovered,
        bool active,
        float uiScale)
    {
        var center = new Vector2(min.X + (size * 0.5f), min.Y + (size * 0.5f));
        var r = size * 0.47f;

        // Pointy-top hexagon vertices matching FFXIV's Recruiting Party Members badge
        Span<Vector2> hex = stackalloc Vector2[6];
        for (var k = 0; k < 6; k++)
        {
            var angle = (-MathF.PI * 0.5f) + (k * MathF.PI / 3f);
            hex[k] = new Vector2(center.X + (MathF.Cos(angle) * r), center.Y + (MathF.Sin(angle) * r));
        }

        var fillCol = ImGui.GetColorU32(active
            ? new Vector4(0.70f, 0.52f, 0.14f, 1.0f)
            : hovered
                ? new Vector4(0.96f, 0.78f, 0.30f, 1.0f)
                : new Vector4(0.86f, 0.68f, 0.22f, 0.96f));
        var rimCol = ImGui.GetColorU32(hovered
            ? new Vector4(0.94f, 0.24f, 0.26f, 1.0f)
            : new Vector4(0.76f, 0.16f, 0.18f, 0.98f));
        var sheenCol = ImGui.GetColorU32(new Vector4(1f, 0.97f, 0.82f, hovered ? 0.24f : 0.16f));

        // Fill hexagon using 6 radial triangles
        for (var k = 0; k < 6; k++)
            drawList.AddTriangleFilled(center, hex[k], hex[(k + 1) % 6], fillCol);

        // Subtle upper-half highlight facet
        drawList.AddTriangleFilled(hex[5], hex[0], hex[1], sheenCol);

        // Crimson-red outer border matching FFXIV's Recruiting Party Members badge
        var borderThickness = MathF.Max(1.25f, 1.4f * uiScale);
        for (var k = 0; k < 6; k++)
            drawList.AddLine(hex[k], hex[(k + 1) % 6], rimCol, borderThickness);

        // Crimson-red flagpole + right-pointing pennant flag inside the gold hexagon
        var flagCol = ImGui.GetColorU32(hovered
            ? new Vector4(0.94f, 0.20f, 0.22f, 1.0f)
            : new Vector4(0.76f, 0.13f, 0.15f, 1.0f));
        var poleX = center.X - (r * 0.25f);
        var poleTopY = center.Y - (r * 0.48f);
        var poleBotY = center.Y + (r * 0.50f);
        var poleThick = MathF.Max(1.35f, 1.5f * uiScale);

        drawList.AddLine(new Vector2(poleX, poleTopY), new Vector2(poleX, poleBotY), flagCol, poleThick);
        drawList.AddTriangleFilled(
            new Vector2(poleX + (0.4f * uiScale), poleTopY),
            new Vector2(center.X + (r * 0.48f), center.Y - (r * 0.19f)),
            new Vector2(poleX + (0.4f * uiScale), center.Y + (r * 0.10f)),
            flagCol);
    }

    private bool DrawLedToggleButton(string label, bool isOn)
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        var btnH = 25f * uiScale;
        var btnW = Math.Max(40f, ImGui.GetContentRegionAvail().X);
        var pMin = ImGui.GetCursorScreenPos();

        var clicked = ImGui.InvisibleButton($"##led_toggle_{label}", new Vector2(btnW, btnH));
        var hovered = ImGui.IsItemHovered();
        var pMax = pMin + new Vector2(btnW, btnH);
        var drawList = ImGui.GetWindowDrawList();

        var bg = isOn
            ? (hovered ? new Vector4(0.16f, 0.30f, 0.28f, 0.96f) : new Vector4(0.13f, 0.24f, 0.23f, 0.92f))
            : (hovered ? new Vector4(0.20f, 0.22f, 0.28f, 0.92f) : new Vector4(0.15f, 0.16f, 0.21f, 0.85f));
        var border = isOn
            ? new Vector4(0.28f, 0.72f, 0.58f, 0.75f)
            : new Vector4(0.26f, 0.28f, 0.35f, 0.55f);

        drawList.AddRectFilled(pMin, pMax, ImGui.GetColorU32(bg), 6f);
        drawList.AddRect(pMin, pMax, ImGui.GetColorU32(border), 6f);

        // Indicator LED dot
        var ledCenter = new Vector2(pMin.X + (12f * uiScale), (pMin.Y + pMax.Y) * 0.5f);
        if (isOn)
        {
            drawList.AddCircleFilled(ledCenter, 6.2f * uiScale, ImGui.GetColorU32(new Vector4(0.22f, 0.95f, 0.62f, 0.28f)));
            drawList.AddCircleFilled(ledCenter, 3.8f * uiScale, ImGui.GetColorU32(new Vector4(0.32f, 0.98f, 0.68f, 1.0f)));
        }
        else
        {
            drawList.AddCircleFilled(ledCenter, 3.8f * uiScale, ImGui.GetColorU32(new Vector4(0.08f, 0.09f, 0.11f, 1.0f)));
            drawList.AddCircle(ledCenter, 3.8f * uiScale, ImGui.GetColorU32(new Vector4(0.38f, 0.41f, 0.48f, 0.85f)), 12, 1.2f);
        }

        var textCol = isOn
            ? new Vector4(0.92f, 0.98f, 0.96f, 1f)
            : new Vector4(0.74f, 0.77f, 0.83f, 1f);
        var tSize = ImGui.CalcTextSize(label);
        drawList.AddText(
            new Vector2(pMin.X + (24f * uiScale), pMin.Y + ((btnH - tSize.Y) * 0.5f)),
            ImGui.GetColorU32(textCol),
            label);

        return clicked;
    }

    private void DrawSidebarLedTagButton(string tag, int index)
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        var isReq = filterOptions.RequiredTags.Contains(tag);
        var isExc = filterOptions.ExcludedTags.Contains(tag);
        var baseCol = GetTagColor(tag);

        var btnH = 23f * uiScale;
        var btnW = Math.Max(40f, ImGui.GetContentRegionAvail().X);
        var pMin = ImGui.GetCursorScreenPos();

        var leftClicked = ImGui.InvisibleButton($"##sb_tag_{index}", new Vector2(btnW, btnH));
        var rightClicked = ImGui.IsItemClicked(ImGuiMouseButton.Right);
        var hovered = ImGui.IsItemHovered();
        var pMax = pMin + new Vector2(btnW, btnH);
        var drawList = ImGui.GetWindowDrawList();

        Vector4 bg;
        Vector4 border;
        if (isReq)
        {
            bg = new Vector4(baseCol.X * 0.34f, baseCol.Y * 0.36f, baseCol.Z * 0.34f, hovered ? 0.98f : 0.90f);
            border = new Vector4(baseCol.X, baseCol.Y, baseCol.Z, 0.92f);
        }
        else if (isExc)
        {
            bg = new Vector4(0.42f, 0.14f, 0.16f, hovered ? 0.96f : 0.86f);
            border = new Vector4(0.92f, 0.34f, 0.36f, 0.88f);
        }
        else
        {
            bg = new Vector4(baseCol.X * 0.17f, baseCol.Y * 0.17f, baseCol.Z * 0.19f, hovered ? 0.88f : 0.68f);
            border = new Vector4(baseCol.X * 0.55f, baseCol.Y * 0.55f, baseCol.Z * 0.60f, hovered ? 0.75f : 0.42f);
        }

        drawList.AddRectFilled(pMin, pMax, ImGui.GetColorU32(bg), 11f);
        drawList.AddRect(pMin, pMax, ImGui.GetColorU32(border), 11f);

        // Indicator LED
        var ledCenter = new Vector2(pMin.X + (11f * uiScale), (pMin.Y + pMax.Y) * 0.5f);
        if (isReq)
        {
            drawList.AddCircleFilled(ledCenter, 5.8f * uiScale, ImGui.GetColorU32(new Vector4(0.24f, 0.98f, 0.62f, 0.32f)));
            drawList.AddCircleFilled(ledCenter, 3.6f * uiScale, ImGui.GetColorU32(new Vector4(0.35f, 1.0f, 0.68f, 1f)));
        }
        else if (isExc)
        {
            drawList.AddCircleFilled(ledCenter, 5.8f * uiScale, ImGui.GetColorU32(new Vector4(0.98f, 0.26f, 0.28f, 0.30f)));
            drawList.AddCircleFilled(ledCenter, 3.6f * uiScale, ImGui.GetColorU32(new Vector4(1.0f, 0.36f, 0.38f, 1f)));
        }
        else
        {
            drawList.AddCircleFilled(ledCenter, 3.4f * uiScale, ImGui.GetColorU32(new Vector4(0.08f, 0.09f, 0.12f, 0.95f)));
            drawList.AddCircle(ledCenter, 3.4f * uiScale, ImGui.GetColorU32(new Vector4(baseCol.X * 0.75f, baseCol.Y * 0.75f, baseCol.Z * 0.75f, 0.72f)), 12, 1.1f);
        }

        var displayLabel = isExc ? $"− {tag}" : tag;
        var textCol = isExc
            ? new Vector4(0.98f, 0.68f, 0.70f, 1f)
            : isReq
                ? new Vector4(1f, 1f, 1f, 1f)
                : baseCol;
        var tSize = ImGui.CalcTextSize(displayLabel);
        drawList.AddText(
            new Vector2(pMin.X + (22f * uiScale), pMin.Y + ((btnH - tSize.Y) * 0.5f)),
            ImGui.GetColorU32(textCol),
            displayLabel);

        if (leftClicked)
            ToggleTagFilter(tag, rightClick: false);
        else if (rightClicked)
            ToggleTagFilter(tag, rightClick: true);
    }

    private static float MeasureTagBubbleWidth(string tag, float uiScale) =>
        ImGui.CalcTextSize(tag).X + (15f * uiScale);

    private bool DrawInteractiveTagBubble(string tag, string idSuffix, float uiScale, ref bool anyHovered)
    {
        var isReq = filterOptions.RequiredTags.Contains(tag);
        var isExc = filterOptions.ExcludedTags.Contains(tag);
        var baseCol = GetTagColor(tag);

        var bubbleW = MeasureTagBubbleWidth(tag, uiScale);
        var bubbleH = 19f * uiScale;
        var pMin = ImGui.GetCursorScreenPos();

        var leftClicked = ImGui.InvisibleButton($"##tb_{idSuffix}", new Vector2(bubbleW, bubbleH));
        var rightClicked = ImGui.IsItemClicked(ImGuiMouseButton.Right);
        var hovered = ImGui.IsItemHovered();
        if (hovered)
            anyHovered = true;

        var pMax = pMin + new Vector2(bubbleW, bubbleH);
        var drawList = ImGui.GetWindowDrawList();

        var bg = isReq
            ? new Vector4(baseCol.X * 0.42f, baseCol.Y * 0.42f, baseCol.Z * 0.42f, 0.96f)
            : isExc
                ? new Vector4(0.50f, 0.16f, 0.18f, 0.94f)
                : new Vector4(baseCol.X * 0.20f, baseCol.Y * 0.20f, baseCol.Z * 0.23f, hovered ? 0.94f : 0.78f);
        var border = isReq
            ? new Vector4(0.38f, 0.98f, 0.68f, 0.98f)
            : isExc
                ? new Vector4(0.96f, 0.36f, 0.38f, 0.95f)
                : new Vector4(baseCol.X * 0.72f, baseCol.Y * 0.72f, baseCol.Z * 0.75f, hovered ? 0.92f : 0.55f);

        drawList.AddRectFilled(pMin, pMax, ImGui.GetColorU32(bg), 9.5f * uiScale);
        drawList.AddRect(pMin, pMax, ImGui.GetColorU32(border), 9.5f * uiScale, 0, isReq || isExc ? 1.4f : 1f);

        var tSize = ImGui.CalcTextSize(tag);
        var textCol = isReq ? new Vector4(1f, 1f, 1f, 1f) : baseCol;
        drawList.AddText(
            new Vector2(pMin.X + ((bubbleW - tSize.X) * 0.5f), pMin.Y + ((bubbleH - tSize.Y) * 0.5f) - (0.5f * uiScale)),
            ImGui.GetColorU32(textCol),
            tag);

        if (leftClicked)
        {
            ToggleTagFilter(tag, rightClick: false);
            return true;
        }

        if (rightClicked)
        {
            ToggleTagFilter(tag, rightClick: true);
            return true;
        }

        return false;
    }

    private void ToggleTagFilter(string tag, bool rightClick)
    {
        var shiftHeld = ImGui.GetIO().KeyShift;
        if (shiftHeld)
        {
            var group = GetTagGroup(tag);
            var groupTags = cachedAllTagNames
                .Where(t => GetTagGroup(t) == group)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (!groupTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                groupTags.Add(tag);

            if (!rightClick)
            {
                var allAlreadyRequired = groupTags.All(t => filterOptions.RequiredTags.Contains(t));
                if (allAlreadyRequired)
                {
                    foreach (var gt in groupTags)
                        filterOptions.RequiredTags.Remove(gt);
                }
                else
                {
                    foreach (var gt in groupTags)
                    {
                        filterOptions.ExcludedTags.Remove(gt);
                        filterOptions.RequiredTags.Add(gt);
                    }

                    if (groupTags.Count > 1 && filterOptions.RequireAllSelectedTags)
                    {
                        filterOptions.RequireAllSelectedTags = false;
                        config.RequireAllSelectedTags = false;
                        saveConfig();
                    }
                }
            }
            else
            {
                var allAlreadyExcluded = groupTags.All(t => filterOptions.ExcludedTags.Contains(t));
                if (allAlreadyExcluded)
                {
                    foreach (var gt in groupTags)
                        filterOptions.ExcludedTags.Remove(gt);
                }
                else
                {
                    foreach (var gt in groupTags)
                    {
                        filterOptions.RequiredTags.Remove(gt);
                        filterOptions.ExcludedTags.Add(gt);
                    }
                }
            }

            filterVersion++;
            return;
        }

        if (!rightClick)
        {
            if (!filterOptions.RequiredTags.Remove(tag))
            {
                filterOptions.ExcludedTags.Remove(tag);
                filterOptions.RequiredTags.Add(tag);
            }
        }
        else
        {
            if (!filterOptions.ExcludedTags.Remove(tag))
            {
                filterOptions.RequiredTags.Remove(tag);
                filterOptions.ExcludedTags.Add(tag);
            }
        }

        filterVersion++;
    }

    private float DrawBoldTitleText(
        ImDrawListPtr drawList,
        Vector2 pos,
        string title,
        Vector4 color,
        float maxWidth,
        float uiScale)
    {
        var colU32 = ImGui.GetColorU32(color);
        var boldShift = new Vector2(MathF.Max(0.65f, 0.7f * uiScale), 0f);

        if (titleFont is { Available: true })
        {
            using (titleFont.Push())
            {
                var clipped = ClipSingleLineText(title, maxWidth);
                var w = ImGui.CalcTextSize(clipped).X;
                drawList.AddText(pos, colU32, clipped);
                drawList.AddText(pos + boldShift, colU32, clipped);
                return w + boldShift.X;
            }
        }
        else
        {
            var clipped = ClipSingleLineText(title, maxWidth);
            var w = ImGui.CalcTextSize(clipped).X;
            drawList.AddText(pos, colU32, clipped);
            drawList.AddText(pos + boldShift, colU32, clipped);
            return w + boldShift.X;
        }
    }

    private static string ClipSingleLineText(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 8f)
            return string.Empty;

        if (ImGui.CalcTextSize(text).X <= maxWidth)
            return text;

        const string ellipsis = "…";
        var targetW = maxWidth - ImGui.CalcTextSize(ellipsis).X;
        if (targetW <= 4f)
            return ellipsis;

        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(text[..mid]).X <= targetW)
                lo = mid;
            else
                hi = mid - 1;
        }

        return lo <= 0 ? ellipsis : text[..lo].TrimEnd() + ellipsis;
    }

    private bool DrawIconButton(FontAwesomeIcon icon, string id, Vector2 size)
    {
        using (uiBuilder.IconFontFixedWidthHandle.Push())
        {
            return ImGui.Button($"{icon.ToIconString()}{id}", size);
        }
    }

    private void DrawSortOption(string label, VenueSortMode mode)
    {
        if (ImGui.Selectable(label, filterOptions.SortMode == mode))
        {
            filterOptions.SortMode = mode;
            filterVersion++;
        }
    }

    private void DrawWebModeOption(string label, WebVenueDisplayMode mode)
    {
        if (ImGui.Selectable(label, config.WebVenueMode == mode))
        {
            config.WebVenueMode = mode;
            saveConfig();
            webDirectoryService.EnsureFresh();
        }
    }

    private static string FormatDistrictDisplay(HousingDistrict hd) => hd switch
    {
        HousingDistrict.LavenderBeds => "Lavender Beds",
        _ => hd.ToString(),
    };

    private static string FormatSourceColumnLabel(ConsolidatedVenue venue)
    {
        var hasV = false;
        var hasP = false;
        foreach (var src in venue.WebSources)
        {
            if (src.Contains("FFXIV Venues", StringComparison.OrdinalIgnoreCase))
                hasV = true;
            else if (src.Contains("Partake", StringComparison.OrdinalIgnoreCase))
                hasP = true;
        }

        var parts = new List<string>(3);
        if (!venue.IsWebOnly && venue.ShouterCount > 0)
            parts.Add(venue.ShouterCount > 1 ? $"PF(x{venue.ShouterCount})" : "PF");
        if (hasV)
            parts.Add(venue.IsWebOnly && !venue.IsWebLiveConfirmed && !hasP ? "V?" : "V");
        if (hasP)
            parts.Add("P");

        if (parts.Count == 0)
            return venue.IsWebOnly ? (venue.IsWebLiveConfirmed ? "W" : "W?") : "PF";

        return string.Join("/", parts);
    }

    private void RebuildRecentlyEndedVenues()
    {
        if (cachedEndedRawSnapshot.Count == 0)
        {
            recentlyEndedVenues = Array.Empty<EndedVenueEntry>();
            return;
        }

        var endedUtcById = new Dictionary<ulong, DateTimeOffset>(cachedEndedRawSnapshot.Count);
        var rawList = new List<RawPfListing>(cachedEndedRawSnapshot.Count);
        for (var i = 0; i < cachedEndedRawSnapshot.Count; i++)
        {
            var entry = cachedEndedRawSnapshot[i];
            if (filterOptions.OnlyOtherCategory && !entry.Listing.IsOtherCategory)
                continue;

            rawList.Add(entry.Listing);
            endedUtcById[entry.Listing.ListingId] = entry.EndedUtc;
        }

        if (rawList.Count == 0)
        {
            recentlyEndedVenues = Array.Empty<EndedVenueEntry>();
            return;
        }

        var consolidated = VenueConsolidator.ConsolidateCached(
            rawList,
            parseCache,
            config.CustomTags,
            config.BlacklistTerms,
            preferredRegion: cachedHomeRegion,
            encoderProvider: encoderService);

        var activeKeys = new HashSet<string>(
            allVenues.Select(v => v.ConsolidationKey),
            StringComparer.OrdinalIgnoreCase);

        var entries = new List<EndedVenueEntry>(consolidated.Count);
        foreach (var v in consolidated)
        {
            if (activeKeys.Contains(v.ConsolidationKey) ||
                filterOptions.HiddenVenueKeys.Contains(v.ConsolidationKey))
                continue;

            var maxEnded = DateTimeOffset.MinValue;
            foreach (var s in v.Shouters)
            {
                if (endedUtcById.TryGetValue(s.Raw.ListingId, out var ts) && ts > maxEnded)
                    maxEnded = ts;
            }

            if (maxEnded == DateTimeOffset.MinValue)
                maxEnded = v.LastSeenUtc;

            entries.Add(new EndedVenueEntry(v, maxEnded));
        }

        entries.Sort((a, b) => b.EndedUtc.CompareTo(a.EndedUtc));
        recentlyEndedVenues = entries;
    }

    private static Vector4 GetScheduleColor(ScheduleStatus status) => status switch
    {
        ScheduleStatus.OpenNow => new Vector4(0.50f, 0.94f, 0.64f, 1f),
        ScheduleStatus.TodayUpcoming => new Vector4(0.86f, 0.91f, 0.98f, 1f),
        ScheduleStatus.Future => new Vector4(0.84f, 0.78f, 0.96f, 1f),
        ScheduleStatus.Unzoned => new Vector4(0.88f, 0.84f, 0.68f, 1f),
        _ => new Vector4(0.65f, 0.65f, 0.68f, 1f),
    };

    private static void DrawEndsInCell(int remainingSeconds)
    {
        if (remainingSeconds <= 0)
        {
            ImGui.TextDisabled("--");
            return;
        }

        var text = FormatEndsInShort(remainingSeconds);
        if (remainingSeconds < 300)
            ImGui.TextColored(new Vector4(1.0f, 0.56f, 0.36f, 1f), text);
        else if (remainingSeconds < 900)
            ImGui.TextColored(new Vector4(0.95f, 0.84f, 0.45f, 1f), text);
        else
            ImGui.TextDisabled(text);

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"PF listing expires in {remainingSeconds / 60}m {remainingSeconds % 60:00}s");
    }

    private static string FormatEndsInShort(int remainingSeconds)
    {
        if (remainingSeconds < 60)
            return $"{Math.Max(1, remainingSeconds)}s";

        return $"{(remainingSeconds + 30) / 60}m";
    }

    private static string FormatFreshnessAge(DateTimeOffset? lastModifiedUtc, DateTimeOffset nowUtc)
    {
        if (!lastModifiedUtc.HasValue)
            return "unknown";

        var age = nowUtc - lastModifiedUtc.Value;
        if (age.TotalMinutes < 60)
            return $"{Math.Max(1, (int)age.TotalMinutes)}m ago";
        if (age.TotalHours < 48)
            return $"{(int)age.TotalHours}h ago";
        if (age.TotalDays < 60)
            return $"{(int)age.TotalDays}d ago";
        return $"{(int)(age.TotalDays / 30)}mo ago";
    }

    private void DrawVerticalSplitter(
        string id,
        float currentUnscaledWidth,
        float defaultUnscaledWidth,
        float minUnscaled,
        float maxUnscaled,
        float height,
        float uiScale,
        Action<float> applyUnscaledWidth)
    {
        const ImGuiMouseCursor horizontalResizeCursor = (ImGuiMouseCursor)4; // ImGuiMouseCursor_ResizeEW
        var barWidth = Math.Max(6f, 7f * uiScale);

        ImGui.InvisibleButton(id, new Vector2(barWidth, Math.Max(1f, height)));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        if (hovered || active)
            ImGui.SetMouseCursor(horizontalResizeCursor);

        if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            applyUnscaledWidth(defaultUnscaledWidth);
            saveConfig();
        }
        else if (active)
        {
            var dx = ImGui.GetIO().MouseDelta.X;
            if (MathF.Abs(dx) > 0.01f)
            {
                var next = Math.Clamp(currentUnscaledWidth + (dx / Math.Max(0.5f, uiScale)), minUnscaled, maxUnscaled);
                applyUnscaledWidth(next);
            }
        }

        if (ImGui.IsItemDeactivated())
            saveConfig();

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var centerX = (min.X + max.X) * 0.5f;
        var midY = (min.Y + max.Y) * 0.5f;
        var halfGrip = 18f * uiScale;
        var gripColor = active || hovered
            ? ImGui.GetColorU32(new Vector4(0.50f, 0.80f, 1.0f, 0.95f))
            : ImGui.GetColorU32(new Vector4(0.45f, 0.48f, 0.56f, 0.45f));

        ImGui.GetWindowDrawList().AddLine(
            new Vector2(centerX, midY - halfGrip),
            new Vector2(centerX, midY + halfGrip),
            gripColor,
            2.2f * uiScale);
    }

    private void DrawHorizontalSplitter(
        string id,
        float currentUnscaledHeight,
        float defaultUnscaledHeight,
        float minUnscaled,
        float maxUnscaled,
        float uiScale,
        Action<float> applyUnscaledHeight)
    {
        const ImGuiMouseCursor verticalResizeCursor = (ImGuiMouseCursor)3; // ImGuiMouseCursor_ResizeNS
        var width = Math.Max(1f, ImGui.GetContentRegionAvail().X);
        var barHeight = Math.Max(6f, 6f * uiScale);

        ImGui.InvisibleButton(id, new Vector2(width, barHeight));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        if (hovered || active)
            ImGui.SetMouseCursor(verticalResizeCursor);

        if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            applyUnscaledHeight(defaultUnscaledHeight);
            saveConfig();
        }
        else if (active)
        {
            var dy = ImGui.GetIO().MouseDelta.Y;
            if (MathF.Abs(dy) > 0.01f)
            {
                var next = Math.Clamp(currentUnscaledHeight - (dy / Math.Max(0.5f, uiScale)), minUnscaled, maxUnscaled);
                applyUnscaledHeight(next);
            }
        }

        if (ImGui.IsItemDeactivated())
            saveConfig();

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var centerY = (min.Y + max.Y) * 0.5f;
        var lineColor = active
            ? ImGui.GetColorU32(new Vector4(0.45f, 0.78f, 1.0f, 0.95f))
            : hovered
                ? ImGui.GetColorU32(new Vector4(0.45f, 0.75f, 0.98f, 0.75f))
                : ImGui.GetColorU32(ImGuiCol.Separator);
        var gripColor = active || hovered
            ? ImGui.GetColorU32(new Vector4(0.72f, 0.90f, 1.0f, 0.95f))
            : ImGui.GetColorU32(new Vector4(0.62f, 0.64f, 0.70f, 0.55f));

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddLine(new Vector2(min.X, centerY), new Vector2(max.X, centerY), lineColor, active || hovered ? 2f : 1f);
        var midX = (min.X + max.X) * 0.5f;
        var halfGrip = 18f * uiScale;
        drawList.AddLine(new Vector2(midX - halfGrip, centerY), new Vector2(midX + halfGrip, centerY), gripColor, 2.5f * uiScale);
    }

    private void DrawRecentlyEndedSection(float paneHeight)
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        var arrow = showRecentlyEnded ? "▼" : "▶";
        if (ImGui.SmallButton($"{arrow} Recently Ended ({recentlyEndedVenues.Count}) — last 15m###RecentlyEndedToggle"))
            showRecentlyEnded = !showRecentlyEnded;

        if (!showRecentlyEnded)
            return;

        const ImGuiTableFlags endedFlags =
            ImGuiTableFlags.BordersOuter
            | ImGuiTableFlags.BordersInnerV
            | ImGuiTableFlags.RowBg
            | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable
            | ImGuiTableFlags.SizingStretchProp;

        if (!ImGui.BeginTable("RecentlyEndedTable", 3, endedFlags, new Vector2(0, paneHeight)))
            return;

        try
        {
            var now = DateTimeOffset.UtcNow;
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Venue", ImGuiTableColumnFlags.WidthStretch, 2.2f);
            ImGui.TableSetupColumn("Ended", ImGuiTableColumnFlags.WidthFixed, 74f * uiScale);
            ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthStretch, 1.5f);
            ImGui.TableHeadersRow();

            for (var i = 0; i < recentlyEndedVenues.Count; i++)
            {
                var item = recentlyEndedVenues[i];
                var venue = item.Venue;
                var agoSec = (int)Math.Max(0, (now - item.EndedUtc).TotalSeconds);
                var agoText = agoSec < 60 ? "just now" : $"{agoSec / 60}m ago";

                ImGui.PushID(i);
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.TextColored(new Vector4(0.84f, 0.85f, 0.90f, 1f), venue.DisplayName);

                ImGui.TableNextColumn();
                ImGui.TextDisabled(agoText);

                ImGui.TableNextColumn();
                var dummyHover = false;
                var dummyClick = false;
                var locLabel = venue.Address?.DisplayString ?? "No Location";
                var locW = ImGui.CalcTextSize(locLabel).X + (18f * uiScale);
                DrawClickableLocationPill(venue, $"ended_{i}", locLabel, locW, 20f * uiScale, ref dummyHover, ref dummyClick);

                ImGui.PopID();
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    private DateTimeOffset GetAutoRescanReferenceUtc(DateTimeOffset nowUtc)
    {
        var lastActivity = scanner.LastScanActivityUtc;
        var refUtc = lastActivity > autoRescanAnchorUtc ? lastActivity : autoRescanAnchorUtc;
        if (refUtc == DateTimeOffset.MinValue)
        {
            autoRescanAnchorUtc = nowUtc;
            return nowUtc;
        }

        return refUtc;
    }

    private static string EscapeImGuiLabel(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.Replace("##", "# #", StringComparison.Ordinal);

    private enum TagColorGroup
    {
        General,
        Age18Plus,
        MatureSexual,
        Gambling,
        EventsGiveaways,
        MusicStage,
        RpCreative,
        Syncshells,
        SfwChill,
        Hiring,
    }

    private static TagColorGroup GetTagGroup(string tag) => tag.ToLowerInvariant() switch
    {
        "18+" => TagColorGroup.Age18Plus,
        "21+" or "nsfw" or "erp" or "brothel" or "courtesans" or "pillow" or "lgbtq+" => TagColorGroup.MatureSexual,
        "gamba" or "casino" or "deathroll" or "blackjack" or "bingo" or "roulette" or "texas hold'em" or "slots" => TagColorGroup.Gambling,
        "giveaways" or "festival" => TagColorGroup.EventsGiveaways,
        "dj" or "music" or "open stage" or "dancers" => TagColorGroup.MusicStage,
        "rp" or "rp heavy" or "ic rp" or "gpose" or "tarot" or "artists" => TagColorGroup.RpCreative,
        "sync" or "syncshell" or "psync" or "ll" or "snow" => TagColorGroup.Syncshells,
        "sfw" or "afk" or "24/7" => TagColorGroup.SfwChill,
        "hiring" => TagColorGroup.Hiring,
        _ => TagColorGroup.General,
    };

    private static Vector4 GetTagColor(string tag) => GetTagGroup(tag) switch
    {
        TagColorGroup.Age18Plus => new Vector4(0.98f, 0.56f, 0.46f, 1f),
        TagColorGroup.MatureSexual => new Vector4(0.96f, 0.48f, 0.68f, 1f),
        TagColorGroup.Gambling => new Vector4(1.0f, 0.84f, 0.36f, 1f),
        TagColorGroup.EventsGiveaways => new Vector4(1.0f, 0.68f, 0.38f, 1f),
        TagColorGroup.MusicStage => new Vector4(0.62f, 0.78f, 1.0f, 1f),
        TagColorGroup.RpCreative => new Vector4(0.84f, 0.66f, 1.0f, 1f),
        TagColorGroup.Syncshells => new Vector4(0.42f, 0.90f, 0.92f, 1f),
        TagColorGroup.SfwChill => new Vector4(0.52f, 0.93f, 0.66f, 1f),
        TagColorGroup.Hiring => new Vector4(0.86f, 0.72f, 0.56f, 1f),
        _ => new Vector4(0.76f, 0.84f, 0.90f, 1f),
    };

    private void OpenUrlSafe(string url)
    {
        var fullUrl = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? url
            : $"https://{url}";

        if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.IsLoopback ||
            uri.IsUnc ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return;
        }

        if (config.ConfirmBeforeOpeningWebLinks)
        {
            pendingConfirmUrl = uri.AbsoluteUri;
            pendingConfirmHost = uri.Host;
            openConfirmUrlPopup = true;
            return;
        }

        LaunchValidatedUrl(uri.AbsoluteUri);
    }

    private void DrawConfirmUrlModal()
    {
        if (openConfirmUrlPopup)
        {
            ImGui.OpenPopup("Open External Link?##ConfirmWebLink");
            openConfirmUrlPopup = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Open External Link?##ConfirmWebLink", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            closeConfirmPopupOnEsc = false;
            return;
        }

        if (closeConfirmPopupOnEsc)
        {
            closeConfirmPopupOnEsc = false;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted($"Domain: {pendingConfirmHost ?? string.Empty}");
        ImGui.PushTextWrapPos(420f * ImGuiHelpers.GlobalScale);
        ImGui.TextDisabled(pendingConfirmUrl ?? string.Empty);
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        if (ImGui.Button("Open in Browser") && !string.IsNullOrEmpty(pendingConfirmUrl))
        {
            LaunchValidatedUrl(pendingConfirmUrl);
            pendingConfirmUrl = null;
            pendingConfirmHost = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Copy URL") && !string.IsNullOrEmpty(pendingConfirmUrl))
        {
            ImGui.SetClipboardText(pendingConfirmUrl);
            pendingConfirmUrl = null;
            pendingConfirmHost = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
        {
            pendingConfirmUrl = null;
            pendingConfirmHost = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private static void LaunchValidatedUrl(string absoluteUri)
    {
        try
        {
            Util.OpenLink(absoluteUri);
        }
        catch
        {
            ImGui.SetClipboardText(absoluteUri);
        }
    }
}
