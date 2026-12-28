using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;
using AdvancedPartyFinder.Core.Consolidation;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;
using AdvancedPartyFinder.Services;

namespace AdvancedPartyFinder.Windows;

public sealed class MainWindow : Window
{
    private readonly PartyFinderScanner scanner;
    private readonly ApfEncoderService encoderService;
    private readonly LifestreamBridge lifestream;
    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly Action openSettings;
    private readonly Func<string> getHomeWorld;

    private readonly VenueFilterOptions filterOptions = new();
    private readonly ParsedListingCache parseCache = new();

    private long configVersion;
    private long filterVersion = 1;
    private long lastConsolidatedDataVersion = -1;
    private long lastConsolidatedConfigVersion = -1;
    private long lastConsolidatedEncoderRevision = -1;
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
    private bool scrollToSelectedPending;
    private bool showTagBar = true;
    private string? pendingConfirmUrl;
    private string? pendingConfirmHost;
    private bool openConfirmUrlPopup;

    public int ConsolidatedVenueCount => allVenues.Count;

    public MainWindow(
        PartyFinderScanner scanner,
        ApfEncoderService encoderService,
        LifestreamBridge lifestream,
        Configuration config,
        Action saveConfig,
        Action openSettings,
        Func<string> getHomeWorld)
        : base("Advanced Party Finder — Venue Browser###AdvancedPartyFinderMain")
    {
        this.scanner = scanner;
        this.encoderService = encoderService;
        this.lifestream = lifestream;
        this.config = config;
        this.saveConfig = saveConfig;
        this.openSettings = openSettings;
        this.getHomeWorld = getHomeWorld;

        filterOptions.OnlyOtherCategory = config.OnlyOtherCategoryByDefault;
        filterOptions.OnlyReachableRegions = config.OnlyReachableRegionsByDefault;
        filterOptions.HideNonVenues = config.HideNonVenuesByDefault;
        filterOptions.RequireAllSelectedTags = config.RequireAllSelectedTags;
        foreach (var hidden in config.PermanentlyHiddenVenueKeys)
            filterOptions.HiddenVenueKeys.Add(hidden);

        Size = new Vector2(1200, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(720, 440),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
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

    public override void OnOpen()
    {
        base.OnOpen();
        autoRescanIntervalMinutes = 0;
        autoRescanAnchorUtc = DateTimeOffset.UtcNow;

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
        base.OnClose();
    }

    public override void Draw()
    {
        EnsureUpToDate();

        DrawTopToolbar();
        DrawStatusStrip();
        DrawFilterBar();

        ImGui.Separator();

        var selected = selectedVenueKey is null
            ? null
            : visibleVenues.FirstOrDefault(v =>
                string.Equals(v.ConsolidationKey, selectedVenueKey, StringComparison.OrdinalIgnoreCase));

        var uiScale = ImGuiHelpers.GlobalScale;
        var hasEnded = recentlyEndedVenues.Count > 0;
        var availY = ImGui.GetContentRegionAvail().Y;
        var minTableHeight = 120f * uiScale;

        var detailSplitterOverhead = selected is not null ? 10f * uiScale : 0f;
        var endedHeaderOverhead = !hasEnded
            ? 0f
            : (showRecentlyEnded ? 38f * uiScale : 30f * uiScale);

        var desiredDetailHeight = selected is not null ? config.DetailPaneHeight * uiScale : 0f;
        var desiredEndedHeight = hasEnded && showRecentlyEnded ? config.RecentlyEndedPaneHeight * uiScale : 0f;

        var maxBottomPanes = Math.Max(0f, availY - minTableHeight - detailSplitterOverhead - endedHeaderOverhead);
        var desiredTotalBottom = desiredDetailHeight + desiredEndedHeight;
        var clampRatio = desiredTotalBottom > maxBottomPanes && desiredTotalBottom > 1f
            ? maxBottomPanes / desiredTotalBottom
            : 1f;

        var detailHeight = desiredDetailHeight * clampRatio;
        var endedPaneHeight = desiredEndedHeight * clampRatio;
        var tableHeight = Math.Max(
            minTableHeight,
            availY - detailHeight - endedPaneHeight - detailSplitterOverhead - endedHeaderOverhead);

        DrawVenueTable(tableHeight);

        if (selected is not null)
        {
            DrawHorizontalSplitter(
                "##DetailPaneSplitter",
                config.DetailPaneHeight,
                defaultUnscaledHeight: 210f,
                minUnscaled: 110f,
                maxUnscaled: 600f,
                uiScale,
                next => config.DetailPaneHeight = next);
            DrawVenueDetailPane(selected, Math.Max(72f * uiScale, detailHeight));
        }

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
            else
            {
                ImGui.Separator();
            }

            DrawRecentlyEndedSection(Math.Max(56f * uiScale, endedPaneHeight));
        }

        DrawConfirmUrlModal();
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
        var needsConsolidate = currentDataVer != lastConsolidatedDataVersion ||
                               currentConfigVer != lastConsolidatedConfigVersion ||
                               currentEncoderRev != lastConsolidatedEncoderRevision ||
                               !string.Equals(cachedHomeRegion, lastConsolidatedHomeRegion, StringComparison.Ordinal);

        if (needsConsolidate &&
            (!scanner.IsScanning || (now - lastConsolidationUtc).TotalMilliseconds >= 150))
        {
            lastConsolidatedDataVersion = currentDataVer;
            lastConsolidatedConfigVersion = currentConfigVer;
            lastConsolidatedEncoderRevision = currentEncoderRev;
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

            allVenues = VenueConsolidator.ConsolidateCached(
                snapshot,
                parseCache,
                config.CustomTags,
                config.BlacklistTerms,
                preferredRegion: cachedHomeRegion,
                encoderProvider: encoderService);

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
        var lineX = 0f;
        var spacing = 8f * uiScale;

        void PlaceToolbarItem(float estimatedWidth, bool isFirst = false)
        {
            if (!isFirst && lineX + spacing + estimatedWidth <= availW)
            {
                ImGui.SameLine(0, spacing);
                lineX += spacing + estimatedWidth;
            }
            else
            {
                lineX = estimatedWidth;
            }
        }

        var searchWidth = MathF.Min(280f * uiScale, MathF.Max(160f * uiScale, availW - (40f * uiScale)));
        PlaceToolbarItem(searchWidth, isFirst: true);
        var search = filterOptions.SearchQuery;
        ImGui.SetNextItemWidth(searchWidth);
        if (ImGui.InputTextWithHint("##SearchInput", "Search venue, DJ, world, tag, or -exclude...", ref search, 160))
        {
            filterOptions.SearchQuery = search;
            filterVersion++;
        }

        if (!string.IsNullOrEmpty(filterOptions.SearchQuery))
        {
            var clearW = ImGui.CalcTextSize("X").X + (14f * uiScale);
            ImGui.SameLine(0, 4f * uiScale);
            lineX += (4f * uiScale) + clearW;
            if (ImGui.Button("X##ClearSearch"))
            {
                filterOptions.SearchQuery = string.Empty;
                filterVersion++;
            }
        }

        if (scanner.IsScanning)
        {
            PlaceToolbarItem(ImGui.CalcTextSize("Cancel Scan").X + (18f * uiScale));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.70f, 0.30f, 0.18f, 1f));
            if (ImGui.Button("Cancel Scan"))
                scanner.CancelScan("Scan cancelled by user.");
            ImGui.PopStyleColor();
        }
        else
        {
            var cd = scanner.CooldownSecondsRemaining;
            var scanText = cd > 0.1 ? $"Scan PF ({cd:0}s)" : "Scan PF";
            var scanLabel = $"{scanText}###ScanBtn";
            PlaceToolbarItem(ImGui.CalcTextSize(scanText).X + (18f * uiScale));
            ImGui.BeginDisabled(cd > 0.1);
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.45f, 0.72f, 1f));
            if (ImGui.Button(scanLabel))
                scanner.TryStartSilentScan();
            ImGui.PopStyleColor();
            ImGui.EndDisabled();

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Silently fetches Party Finder listings across pages (respects safe cooldown).");
        }

        var autoInterval = autoRescanIntervalMinutes;
        var autoLabel = autoInterval >= 5 ? $"Auto: {autoInterval}m" : "Auto: Off";
        var autoWidth = 92f * uiScale;
        PlaceToolbarItem(autoWidth);
        ImGui.SetNextItemWidth(autoWidth);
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
        if (ImGui.IsItemHovered())
        {
            if (autoInterval >= 5)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var refUtc = GetAutoRescanReferenceUtc(nowUtc);
                var remaining = TimeSpan.FromMinutes(autoInterval) - (nowUtc - refUtc);
                var remText = remaining <= TimeSpan.Zero
                    ? "due (waiting until idle)"
                    : $"{(int)remaining.TotalMinutes}m {remaining.Seconds:00}s";
                ImGui.SetTooltip($"Auto-rescan while APF is open: every {autoInterval}m (resets to Off when closed)\nNext scan: {remText}");
            }
            else
            {
                ImGui.SetTooltip("Auto-rescan periodically while APF is open (Off; resets to Off when closed).");
            }
        }

        PlaceToolbarItem(ImGui.CalcTextSize("Open Native PF").X + (18f * uiScale));
        if (ImGui.Button("Open Native PF"))
            scanner.TryOpenNativePartyFinder();

        PlaceToolbarItem(ImGui.CalcTextSize("Clear").X + (18f * uiScale));
        if (ImGui.Button("Clear"))
        {
            scanner.ClearCache();
            parseCache.Clear();
            recentlyEndedVenues = Array.Empty<EndedVenueEntry>();
            cachedEndedRawSnapshot = Array.Empty<EndedPfListing>();
            cachedTotalRawCount = 0;
            cachedOtherRawCount = 0;
            cachedOtherVenueCount = 0;
            selectedVenueKey = null;
        }

        PlaceToolbarItem(ImGui.CalcTextSize("Settings").X + (18f * uiScale));
        if (ImGui.Button("Settings"))
            openSettings();

        if (lifestream.IsLifestreamBusy())
        {
            PlaceToolbarItem(ImGui.CalcTextSize("Abort Lifestream").X + (18f * uiScale));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.22f, 0.22f, 1f));
            if (ImGui.Button("Abort Lifestream"))
                lifestream.AbortTravel();
            ImGui.PopStyleColor();
        }
    }

    private void DrawStatusStrip()
    {
        var shownCount = visibleVenues.Count;
        var summary = filterOptions.OnlyOtherCategory
            ? $"Showing {shownCount} of {cachedOtherVenueCount} venues ({cachedOtherRawCount} Other PF listings)"
            : $"Showing {shownCount} of {allVenues.Count} listings ({cachedTotalRawCount} total PF listings)";

        ImGui.TextColored(
            new Vector4(0.75f, 0.85f, 0.95f, 1f),
            summary);

        ImGui.SameLine();
        ImGui.TextDisabled($"| {scanner.StatusText}");

        if (!string.IsNullOrEmpty(lifestream.LastStatusMessage) &&
            (DateTimeOffset.UtcNow - lifestream.LastStatusUtc).TotalSeconds < 12)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.55f, 0.92f, 0.60f, 1f), $"| {lifestream.LastStatusMessage}");
        }
    }

    private void DrawFilterBar()
    {
        var uiScale = ImGuiHelpers.GlobalScale;
        var filterAvailW = ImGui.GetContentRegionAvail().X;
        var filterLineX = 0f;
        var filterSpacing = 8f * uiScale;

        void PlaceFilterItem(float estimatedWidth, bool isFirst = false)
        {
            if (!isFirst && filterLineX + filterSpacing + estimatedWidth <= filterAvailW)
            {
                ImGui.SameLine(0, filterSpacing);
                filterLineX += filterSpacing + estimatedWidth;
            }
            else
            {
                filterLineX = estimatedWidth;
            }
        }

        var dcWidth = 115f * uiScale;
        PlaceFilterItem(dcWidth, isFirst: true);
        ImGui.SetNextItemWidth(dcWidth);
        var dcLabel = string.IsNullOrEmpty(filterOptions.DataCenterFilter) ? "All DCs" : filterOptions.DataCenterFilter;
        if (ImGui.BeginCombo("##DcFilter", dcLabel))
        {
            if (ImGui.Selectable("All DCs", string.IsNullOrEmpty(filterOptions.DataCenterFilter)))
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

        var worldWidth = 130f * uiScale;
        PlaceFilterItem(worldWidth);
        ImGui.SetNextItemWidth(worldWidth);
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

        var distWidth = 125f * uiScale;
        PlaceFilterItem(distWidth);
        ImGui.SetNextItemWidth(distWidth);
        var distLabel = filterOptions.DistrictFilter is { } d && d != HousingDistrict.Unknown
            ? d.ToString()
            : "All Districts";
        if (ImGui.BeginCombo("##DistFilter", distLabel))
        {
            if (ImGui.Selectable("All Districts", filterOptions.DistrictFilter is null))
            {
                filterOptions.DistrictFilter = null;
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
                if (ImGui.Selectable(hd.ToString(), filterOptions.DistrictFilter == hd))
                {
                    filterOptions.DistrictFilter = hd;
                    filterVersion++;
                }
            }

            ImGui.EndCombo();
        }

        var sortWidth = 140f * uiScale;
        PlaceFilterItem(sortWidth);
        ImGui.SetNextItemWidth(sortWidth);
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

        PlaceFilterItem(ImGui.CalcTextSize("Hide Non-Venues").X + (28f * uiScale));
        var hideNonVenues = filterOptions.HideNonVenues;
        if (ImGui.Checkbox("Hide Non-Venues", ref hideNonVenues))
        {
            filterOptions.HideNonVenues = hideNonVenues;
            filterVersion++;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Hide listings that appear not to be venues (no location, event time, or web link).");

        PlaceFilterItem(ImGui.CalcTextSize("Has Address").X + (28f * uiScale));
        var onlyAddr = filterOptions.OnlyWithAddress;
        if (ImGui.Checkbox("Has Address", ref onlyAddr))
        {
            filterOptions.OnlyWithAddress = onlyAddr;
            filterVersion++;
        }

        PlaceFilterItem(ImGui.CalcTextSize("Other Tab Only").X + (28f * uiScale));
        var onlyOther = filterOptions.OnlyOtherCategory;
        if (ImGui.Checkbox("Other Tab Only", ref onlyOther))
        {
            filterOptions.OnlyOtherCategory = onlyOther;
            filterVersion++;
        }

        PlaceFilterItem(ImGui.CalcTextSize("Reachable Only").X + (28f * uiScale));
        var onlyReachable = filterOptions.OnlyReachableRegions;
        if (ImGui.Checkbox("Reachable Only", ref onlyReachable))
        {
            filterOptions.OnlyReachableRegions = onlyReachable;
            filterVersion++;
        }
        if (ImGui.IsItemHovered())
        {
            var regionText = string.IsNullOrEmpty(filterOptions.PlayerHomeRegion)
                ? "Unknown"
                : filterOptions.PlayerHomeRegion;
            ImGui.SetTooltip($"Hide venues in regions unreachable from your Home World region ({regionText})");
        }

        var tagsBtnLabel = showTagBar ? "Hide Tags" : "Show Tags";
        PlaceFilterItem(ImGui.CalcTextSize(tagsBtnLabel).X + (16f * uiScale));
        if (ImGui.SmallButton(tagsBtnLabel))
            showTagBar = !showTagBar;

        var matchModeLabel = filterOptions.RequireAllSelectedTags ? "Tags: ALL" : "Tags: ANY";
        PlaceFilterItem(ImGui.CalcTextSize(matchModeLabel).X + (16f * uiScale));
        if (ImGui.SmallButton(matchModeLabel))
        {
            filterOptions.RequireAllSelectedTags = !filterOptions.RequireAllSelectedTags;
            config.RequireAllSelectedTags = filterOptions.RequireAllSelectedTags;
            saveConfig();
            filterVersion++;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Toggle whether selected tag filters require ALL tags or ANY tag.");

        PlaceFilterItem(ImGui.CalcTextSize("Reset Filters").X + (16f * uiScale));
        if (ImGui.SmallButton("Reset Filters"))
        {
            filterOptions.SearchQuery = string.Empty;
            filterOptions.RequiredTags.Clear();
            filterOptions.ExcludedTags.Clear();
            filterOptions.DataCenterFilter = string.Empty;
            filterOptions.WorldFilter = string.Empty;
            filterOptions.DistrictFilter = null;
            filterOptions.OnlyWithAddress = false;
            filterOptions.OnlyOtherCategory = config.OnlyOtherCategoryByDefault;
            filterOptions.OnlyReachableRegions = config.OnlyReachableRegionsByDefault;
            filterOptions.HideNonVenues = config.HideNonVenuesByDefault;
            RebuildFilterMetadataCaches();
            filterVersion++;
        }

        if (!showTagBar)
            return;

        var availWidth = ImGui.GetContentRegionAvail().X;
        var lineX = 0f;

        for (var i = 0; i < cachedAllTagNames.Count; i++)
        {
            var tag = cachedAllTagNames[i];
            var isReq = filterOptions.RequiredTags.Contains(tag);
            var isExc = filterOptions.ExcludedTags.Contains(tag);

            var label = isReq ? $"+ {tag}" : isExc ? $"- {tag}" : tag;
            var btnWidth = ImGui.CalcTextSize(label).X + 14f;

            if (i > 0 && lineX + btnWidth + 6f < availWidth)
            {
                ImGui.SameLine(0, 4f);
                lineX += btnWidth + 4f;
            }
            else
            {
                lineX = btnWidth;
            }

            var bgColor = isReq
                ? new Vector4(0.18f, 0.56f, 0.28f, 0.95f)
                : isExc
                    ? new Vector4(0.66f, 0.20f, 0.20f, 0.95f)
                    : new Vector4(0.24f, 0.26f, 0.30f, 0.85f);

            ImGui.PushStyleColor(ImGuiCol.Button, bgColor);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(7f, 2f));

            if (ImGui.Button($"{EscapeImGuiLabel(label)}##tag_{i}"))
            {
                if (isReq)
                {
                    filterOptions.RequiredTags.Remove(tag);
                }
                else
                {
                    filterOptions.ExcludedTags.Remove(tag);
                    filterOptions.RequiredTags.Add(tag);
                }

                filterVersion++;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                if (isExc)
                {
                    filterOptions.ExcludedTags.Remove(tag);
                }
                else
                {
                    filterOptions.RequiredTags.Remove(tag);
                    filterOptions.ExcludedTags.Add(tag);
                }

                filterVersion++;
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Left-click: Require '{tag}'\nRight-click: Exclude '{tag}'");

            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor();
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

    private void DrawVenueTable(float height)
    {
        if (visibleVenues.Count == 0)
        {
            ImGui.BeginChild("EmptyVenueList", new Vector2(0, height), true);
            ImGui.Spacing();
            ImGui.TextWrapped(allVenues.Count == 0
                ? "No Party Finder listings captured yet. Click 'Scan PF' above or open the in-game Party Finder (Other tab) to populate venues."
                : "No venues match your current search/tag filters.");
            ImGui.EndChild();
            return;
        }

        const ImGuiTableFlags flags =
            ImGuiTableFlags.BordersInnerV
            | ImGuiTableFlags.RowBg
            | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable
            | ImGuiTableFlags.SizingStretchProp;

        if (!ImGui.BeginTable("VenueTableV2", 7, flags, new Vector2(0, height)))
            return;

        var uiScale = ImGuiHelpers.GlobalScale;
        var now = DateTimeOffset.UtcNow;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Venue", ImGuiTableColumnFlags.WidthStretch, 1.45f);
        ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch, 2.35f);
        ImGui.TableSetupColumn("Ads", ImGuiTableColumnFlags.WidthFixed, 40f * uiScale);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 112f * uiScale);
        ImGui.TableSetupColumn("Tags", ImGuiTableColumnFlags.WidthStretch, 1.45f);
        ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthStretch, 1.30f);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 224f * uiScale);
        ImGui.TableHeadersRow();

        var selectedIdx = -1;
        if (scrollToSelectedPending && selectedVenueKey is not null)
        {
            for (var k = 0; k < visibleVenues.Count; k++)
            {
                if (string.Equals(visibleVenues[k].ConsolidationKey, selectedVenueKey, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = k;
                    break;
                }
            }

            if (selectedIdx < 0)
                scrollToSelectedPending = false;
        }

        var tableViewTopY = ImGui.GetWindowPos().Y + ImGui.GetFrameHeightWithSpacing();
        var tableViewBottomY = ImGui.GetWindowPos().Y + ImGui.GetWindowHeight();

        var clipper = new ImGuiListClipper();
        clipper.Begin(visibleVenues.Count);
        try
        {
            while (clipper.Step())
            {
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                {
                    var venue = visibleVenues[i];
                    var isSelected = string.Equals(selectedVenueKey, venue.ConsolidationKey, StringComparison.OrdinalIgnoreCase);

                    ImGui.PushID(i);
                    ImGui.TableNextRow();

                    // Column 1: Venue Name + optional [Not Venue?] badge
                    ImGui.TableNextColumn();
                    if (!venue.IsLikelyVenue)
                        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.62f, 0.62f, 0.66f, 1f));

                    var rowClicked = ImGui.Selectable(
                        $"{EscapeImGuiLabel(venue.DisplayName)}##sel",
                        isSelected,
                        ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap,
                        new Vector2(0, 0));

                    if (!venue.IsLikelyVenue)
                        ImGui.PopStyleColor();

                    if (rowClicked)
                    {
                        selectedVenueKey = isSelected ? null : venue.ConsolidationKey;
                        scrollToSelectedPending = !isSelected;
                    }

                    if (scrollToSelectedPending && i == selectedIdx)
                    {
                        var itemMinY = ImGui.GetItemRectMin().Y;
                        var itemMaxY = ImGui.GetItemRectMax().Y;
                        if (itemMaxY > tableViewBottomY || itemMinY < tableViewTopY)
                            ImGui.SetScrollHereY(0.75f);

                        scrollToSelectedPending = false;
                    }

                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.PushTextWrapPos(460f);
                        if (!venue.IsLikelyVenue)
                        {
                            ImGui.TextColored(new Vector4(0.92f, 0.72f, 0.48f, 1f), "Likely not a venue (no location, event time, or web link)");
                            ImGui.Separator();
                        }
                        ImGui.TextUnformatted(venue.PrimaryNormalizedDescription);
                        ImGui.PopTextWrapPos();
                        ImGui.EndTooltip();
                    }

                    if (!venue.IsLikelyVenue)
                    {
                        ImGui.SameLine(0, 6f);
                        ImGui.TextColored(new Vector4(0.76f, 0.58f, 0.44f, 0.92f), "[Not Venue?]");
                    }

                    // Column 2: Generous Flavor Description
                    ImGui.TableNextColumn();
                    if (!string.IsNullOrWhiteSpace(venue.FlavorDescription))
                    {
                        var descColor = venue.IsLikelyVenue
                            ? new Vector4(0.84f, 0.86f, 0.90f, 1f)
                            : new Vector4(0.60f, 0.60f, 0.64f, 1f);
                        ImGui.PushStyleColor(ImGuiCol.Text, descColor);
                        ImGui.TextUnformatted(venue.FlavorDescription);
                        ImGui.PopStyleColor();
                    }
                    else
                    {
                        ImGui.TextDisabled("-");
                    }

                    // Column 3: Shouter count
                    ImGui.TableNextColumn();
                    if (venue.ShouterCount > 1)
                        ImGui.TextColored(new Vector4(1.0f, 0.82f, 0.35f, 1f), $"{venue.ShouterCount}x");
                    else
                        ImGui.TextDisabled("1x");

                    // Column 3: Event Time (converted to Local Time)
                    ImGui.TableNextColumn();
                    DrawScheduleCell(venue.Schedule, now);

                    // Column 4: Tags
                    ImGui.TableNextColumn();
                    DrawCompactTags(venue.Tags);

                    // Column 4: Location
                    ImGui.TableNextColumn();
                    if (venue.Address is { } addr)
                    {
                        var locColor = addr.IsNavigable
                            ? new Vector4(0.62f, 0.90f, 1.0f, 1f)
                            : new Vector4(0.80f, 0.72f, 0.50f, 1f);
                        ImGui.TextColored(locColor, addr.DisplayString);
                    }
                    else
                    {
                        ImGui.TextDisabled("No address parsed");
                    }

                    // Column 5: Actions
                    ImGui.TableNextColumn();
                    DrawRowActions(venue);

                    ImGui.PopID();
                }
            }
            if (scrollToSelectedPending && selectedIdx >= 0)
            {
                var rowHeight = clipper.ItemsHeight > 1f ? clipper.ItemsHeight : ImGui.GetFrameHeightWithSpacing();
                var visibleHeight = Math.Max(rowHeight, ImGui.GetWindowHeight() - ImGui.GetFrameHeightWithSpacing());
                var targetScrollY = Math.Max(0f, ((selectedIdx + 1) * rowHeight) - (visibleHeight * 0.75f));
                ImGui.SetScrollY(targetScrollY);
                scrollToSelectedPending = false;
            }
        }
        finally
        {
            clipper.End();
        }

        ImGui.EndTable();
    }

    private void DrawCompactTags(IReadOnlyList<string> tags)
    {
        if (tags.Count == 0)
        {
            ImGui.TextDisabled("-");
            return;
        }

        var shown = Math.Min(tags.Count, 5);
        for (var i = 0; i < shown; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, 4);

            ImGui.TextColored(GetTagColor(tags[i]), $"[{tags[i]}]");
        }

        if (tags.Count > shown)
        {
            ImGui.SameLine(0, 4);
            ImGui.TextDisabled($"+{tags.Count - shown}");
        }
    }

    private void DrawRowActions(ConsolidatedVenue venue)
    {
        var hasNavAddr = venue.Address is { IsNavigable: true };
        var homeRegion = filterOptions.PlayerHomeRegion;
        var targetRegion = venue.PrimaryRegion;
        var isReachable = WorldCatalog.CanTravelBetweenRegions(homeRegion, targetRegion);
        var canTravel = hasNavAddr && isReachable;

        ImGui.BeginDisabled(!canTravel);
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.16f, 0.52f, 0.32f, 0.92f));
        if (ImGui.SmallButton("Go"))
        {
            if (!config.ConfirmBeforeLifestreamTravel || ImGui.GetIO().KeyCtrl)
                lifestream.TravelTo(venue.Address!);
            else
                lifestream.NotifyCtrlClickRequired();
        }
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && hasNavAddr)
        {
            if (!isReachable)
            {
                ImGui.SetTooltip($"Unreachable from your Home World region ({homeRegion} -> {targetRegion})");
            }
            else
            {
                var roomNote = venue.Address!.Room is > 0 ? $" (enter FC Room {venue.Address.Room} inside)" : string.Empty;
                var hint = config.ConfirmBeforeLifestreamTravel ? "Ctrl+Click to travel: " : "Lifestream travel: ";
                ImGui.SetTooltip($"{hint}{venue.Address.ToLifestreamCommand()}{roomNote}");
            }
        }
        ImGui.EndDisabled();

        ImGui.BeginDisabled(!hasNavAddr);
        ImGui.SameLine(0, 4);
        if (ImGui.SmallButton("Loc"))
            lifestream.CopyLocation(venue.Address!);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && hasNavAddr)
        {
            var locArgs = venue.Address!.ToLifestreamArguments();
            var roomNote = venue.Address.Room is > 0 ? $" (enter FC Room {venue.Address.Room} inside)" : string.Empty;
            ImGui.SetTooltip($"Copy /li-friendly location: {locArgs}{roomNote}");
        }
        ImGui.EndDisabled();

        ImGui.SameLine(0, 4);
        if (ImGui.SmallButton("Copy"))
        {
            var copyRaw = ImGui.GetIO().KeyShift || config.ShowRawDescriptionToggle;
            var textToCopy = copyRaw ? venue.PrimaryRawDescription : venue.PrimaryNormalizedDescription;
            lifestream.CopyText(textToCopy, copyRaw ? "Copied raw PF listing to clipboard." : "Copied PF listing to clipboard.");
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Copy full PF ad to share (Click: clean text | Shift+Click: raw FFXIV glyphs)");

        ImGui.SameLine(0, 4);
        if (ImGui.SmallButton("PF"))
            scanner.TryOpenListingInNativePf(venue.PrimaryListingId);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Open primary listing in native Party Finder");

        if (venue.Urls.Count > 0)
        {
            ImGui.SameLine(0, 4);
            if (ImGui.SmallButton("Web"))
                OpenUrlSafe(venue.Urls[0]);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Open {venue.Urls[0]}");
        }
    }

    private void DrawVenueDetailPane(ConsolidatedVenue venue, float height)
    {
        var visible = ImGui.BeginChild("VenueDetailPane", new Vector2(0, height), true);
        try
        {
            if (!visible)
                return;

            if (ImGui.SmallButton("Close##CloseDetail"))
            {
                selectedVenueKey = null;
                return;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Close venue details (or click the selected row again)");

            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 0.92f, 0.60f, 1f), venue.DisplayName);

            if (venue.Address is { } addr)
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(0.62f, 0.90f, 1.0f, 1f), $"— {addr.DisplayString}");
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
            if (ImGui.Checkbox("Raw Text", ref showRaw))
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
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Permanently hide this venue (manage hidden venues in Settings)");

            ImGui.TextWrapped(config.ShowRawDescriptionToggle
                ? venue.PrimaryRawDescription
            : venue.PrimaryNormalizedDescription);

        if (venue.Address is { IsNavigable: true } navAddr)
        {
            var locArgs = navAddr.ToLifestreamArguments();
            var roomNote = navAddr.Room is > 0 ? $" (enter FC Room {navAddr.Room} inside)" : string.Empty;
            ImGui.TextDisabled($"Location: {locArgs}{roomNote}");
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

        ImGui.Spacing();
        ImGui.TextUnformatted($"Consolidated Shouters ({venue.ShouterCount}):");
        var uiScale = ImGuiHelpers.GlobalScale;
        if (ImGui.BeginTable("ShoutersTable", 5, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Shouter", ImGuiTableColumnFlags.WidthFixed, 175f * uiScale);
            ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthFixed, 100f * uiScale);
            ImGui.TableSetupColumn("Ad Text", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Ends", ImGuiTableColumnFlags.WidthFixed, 48f * uiScale);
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
        finally
        {
            ImGui.EndChild();
        }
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

    private void DrawScheduleCell(VenueSchedule? schedule, DateTimeOffset nowUtc)
    {
        if (schedule is null)
        {
            ImGui.TextDisabled("--");
            return;
        }

        var display = schedule.FormatForLocalDisplay(nowUtc, TimeZoneInfo.Local, config.Use24HourTime);
        if (display.Status == ScheduleStatus.Unknown)
        {
            ImGui.TextDisabled("--");
            return;
        }

        ImGui.TextColored(GetScheduleColor(display.Status), display.ShortText);
        if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(display.TooltipText))
            ImGui.SetTooltip(display.TooltipText);
    }

    private static Vector4 GetScheduleColor(ScheduleStatus status) => status switch
    {
        ScheduleStatus.OpenNow => new Vector4(0.55f, 0.92f, 0.62f, 1f),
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

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Venues whose PF listings expired or disappeared within the last 15 minutes (drag top border to resize, double-click border to reset).");

        if (!showRecentlyEnded)
            return;

        const ImGuiTableFlags endedFlags =
            ImGuiTableFlags.BordersOuter
            | ImGuiTableFlags.BordersInnerV
            | ImGuiTableFlags.RowBg
            | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable
            | ImGuiTableFlags.SizingStretchProp;

        if (!ImGui.BeginTable("RecentlyEndedTable", 4, endedFlags, new Vector2(0, paneHeight)))
            return;

        try
        {
            var now = DateTimeOffset.UtcNow;
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Venue", ImGuiTableColumnFlags.WidthStretch, 2.2f);
            ImGui.TableSetupColumn("Ended", ImGuiTableColumnFlags.WidthFixed, 74f * uiScale);
            ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthStretch, 1.5f);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 188f * uiScale);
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
                ImGui.TextColored(new Vector4(0.82f, 0.82f, 0.86f, 1f), venue.DisplayName);
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    ImGui.PushTextWrapPos(440f * uiScale);
                    ImGui.TextUnformatted(venue.PrimaryNormalizedDescription);
                    ImGui.PopTextWrapPos();
                    ImGui.EndTooltip();
                }

                ImGui.TableNextColumn();
                ImGui.TextDisabled(agoText);

                ImGui.TableNextColumn();
                if (venue.Address is { } addr)
                    ImGui.TextColored(new Vector4(0.56f, 0.80f, 0.90f, 1f), addr.DisplayString);
                else
                    ImGui.TextDisabled("No address parsed");

                ImGui.TableNextColumn();
                DrawEndedRowActions(venue);

                ImGui.PopID();
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    private void DrawEndedRowActions(ConsolidatedVenue venue)
    {
        var hasNavAddr = venue.Address is { IsNavigable: true };
        var homeRegion = filterOptions.PlayerHomeRegion;
        var targetRegion = venue.PrimaryRegion;
        var isReachable = WorldCatalog.CanTravelBetweenRegions(homeRegion, targetRegion);
        var canTravel = hasNavAddr && isReachable;

        ImGui.BeginDisabled(!canTravel);
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.16f, 0.52f, 0.32f, 0.85f));
        if (ImGui.SmallButton("Go"))
        {
            if (!config.ConfirmBeforeLifestreamTravel || ImGui.GetIO().KeyCtrl)
                lifestream.TravelTo(venue.Address!);
            else
                lifestream.NotifyCtrlClickRequired();
        }
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && hasNavAddr)
        {
            var roomNote = venue.Address!.Room is > 0 ? $" (enter FC Room {venue.Address.Room} inside)" : string.Empty;
            ImGui.SetTooltip(!isReachable
                ? $"Unreachable from your Home World region ({homeRegion} -> {targetRegion})"
                : $"Lifestream travel: {venue.Address.ToLifestreamCommand()}{roomNote}");
        }
        ImGui.EndDisabled();

        ImGui.BeginDisabled(!hasNavAddr);
        ImGui.SameLine(0, 4);
        if (ImGui.SmallButton("Loc"))
            lifestream.CopyLocation(venue.Address!);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && hasNavAddr)
        {
            var locArgs = venue.Address!.ToLifestreamArguments();
            var roomNote = venue.Address.Room is > 0 ? $" (enter FC Room {venue.Address.Room} inside)" : string.Empty;
            ImGui.SetTooltip($"Copy /li-friendly location: {locArgs}{roomNote}");
        }
        ImGui.EndDisabled();

        ImGui.SameLine(0, 4);
        if (ImGui.SmallButton("Copy"))
        {
            var copyRaw = ImGui.GetIO().KeyShift || config.ShowRawDescriptionToggle;
            var textToCopy = copyRaw ? venue.PrimaryRawDescription : venue.PrimaryNormalizedDescription;
            lifestream.CopyText(textToCopy, copyRaw ? "Copied raw PF listing to clipboard." : "Copied PF listing to clipboard.");
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Copy full PF ad to share (Click: clean text | Shift+Click: raw FFXIV glyphs)");

        if (venue.Urls.Count > 0)
        {
            ImGui.SameLine(0, 4);
            if (ImGui.SmallButton("Web"))
                OpenUrlSafe(venue.Urls[0]);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Open {venue.Urls[0]}");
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

    private static Vector4 GetTagColor(string tag) => tag.ToLowerInvariant() switch
    {
        "18+" or "21+" or "nsfw" or "erp" or "brothel" => new Vector4(0.95f, 0.48f, 0.56f, 1f),
        "sfw" => new Vector4(0.55f, 0.92f, 0.65f, 1f),
        "gamba" or "casino" or "giveaways" => new Vector4(1.0f, 0.84f, 0.36f, 1f),
        "dj" or "music" => new Vector4(0.66f, 0.78f, 1.0f, 1f),
        "rp" or "gpose" => new Vector4(0.84f, 0.66f, 1.0f, 1f),
        "lgbtq+" => new Vector4(1.0f, 0.70f, 0.88f, 1f),
        "sync" or "syncshell" => new Vector4(0.45f, 0.90f, 0.88f, 1f),
        _ => new Vector4(0.78f, 0.86f, 0.90f, 1f),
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
            // Never copy rejected/spoofed URLs to the clipboard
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
            return;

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
