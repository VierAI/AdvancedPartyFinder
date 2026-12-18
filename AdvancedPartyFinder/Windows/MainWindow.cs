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
    private string lastConsolidatedHomeRegion = string.Empty;
    private DateTimeOffset lastConsolidationUtc = DateTimeOffset.MinValue;

    private long venuesRevision;
    private long lastFilteredVenuesRevision = -1;
    private long lastFilteredConfigVersion = -1;
    private long lastFilteredFilterVersion = -1;
    private DateTimeOffset lastTimeSortRefreshUtc = DateTimeOffset.MinValue;

    private string cachedHomeRegion = string.Empty;
    private DateTimeOffset lastHomeRegionCheckUtc = DateTimeOffset.MinValue;

    private IReadOnlyList<ConsolidatedVenue> allVenues = Array.Empty<ConsolidatedVenue>();
    private IReadOnlyList<ConsolidatedVenue> visibleVenues = Array.Empty<ConsolidatedVenue>();
    private IReadOnlyList<string> cachedDcs = Array.Empty<string>();
    private IReadOnlyList<string> cachedWorlds = Array.Empty<string>();
    private string cachedWorldsDcKey = "\u0000";
    private IReadOnlyList<string> cachedAllTagNames = Array.Empty<string>();
    private string? selectedVenueKey;
    private bool showTagBar = true;
    private string? pendingConfirmUrl;
    private string? pendingConfirmHost;
    private bool openConfirmUrlPopup;

    private static readonly string[] QuickFilterTags =
    [
        "18+", "21+", "NSFW", "SFW", "Gamba", "DJ", "Music", "RP",
        "Club", "Bar", "Bathhouse", "Lounge", "Cafe", "Festival",
        "Open Stage", "Giveaways", "Gpose", "Courtesans", "LGBTQ+", "AFK", "24/7",
    ];

    public int ConsolidatedVenueCount => allVenues.Count;

    public MainWindow(
        PartyFinderScanner scanner,
        LifestreamBridge lifestream,
        Configuration config,
        Action saveConfig,
        Action openSettings,
        Func<string> getHomeWorld)
        : base("Advanced Party Finder — Venue Browser###AdvancedPartyFinderMain")
    {
        this.scanner = scanner;
        this.lifestream = lifestream;
        this.config = config;
        this.saveConfig = saveConfig;
        this.openSettings = openSettings;
        this.getHomeWorld = getHomeWorld;

        filterOptions.OnlyOtherCategory = config.OnlyOtherCategoryByDefault;
        filterOptions.OnlyReachableRegions = config.OnlyReachableRegionsByDefault;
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

        Interlocked.Increment(ref configVersion);
        filterVersion++;
    }

    public override void OnOpen()
    {
        base.OnOpen();

        if (!config.AutoScanOnOpen || scanner.IsScanning)
            return;

        var lastRecv = scanner.LastReceiveUtc;
        var cacheAgeSeconds = lastRecv == DateTimeOffset.MinValue
            ? double.MaxValue
            : (DateTimeOffset.UtcNow - lastRecv).TotalSeconds;

        if (scanner.CachedListingCount == 0 || cacheAgeSeconds >= config.AutoScanStaleSeconds)
            scanner.TryStartSilentScan();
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
        var detailHeight = selected is not null ? 210f * uiScale : 0f;
        var tableHeight = Math.Max(160f * uiScale, ImGui.GetContentRegionAvail().Y - detailHeight - (selected is not null ? 8f * uiScale : 0f));

        DrawVenueTable(tableHeight);

        if (selected is not null)
        {
            ImGui.Separator();
            DrawVenueDetailPane(selected);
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

        var currentDataVer = scanner.DataVersion;
        var currentConfigVer = Interlocked.Read(ref configVersion);
        var needsConsolidate = currentDataVer != lastConsolidatedDataVersion ||
                               currentConfigVer != lastConsolidatedConfigVersion ||
                               !string.Equals(cachedHomeRegion, lastConsolidatedHomeRegion, StringComparison.Ordinal);

        if (needsConsolidate &&
            (!scanner.IsScanning || (now - lastConsolidationUtc).TotalMilliseconds >= 150))
        {
            lastConsolidatedDataVersion = currentDataVer;
            lastConsolidatedConfigVersion = currentConfigVer;
            lastConsolidatedHomeRegion = cachedHomeRegion;
            lastConsolidationUtc = now;

            var snapshot = scanner.GetSnapshot();
            allVenues = VenueConsolidator.ConsolidateCached(
                snapshot,
                parseCache,
                config.CustomTags,
                config.BlacklistTerms,
                preferredRegion: cachedHomeRegion);

            venuesRevision++;
            RebuildFilterMetadataCaches();
        }

        var dcKey = filterOptions.DataCenterFilter ?? string.Empty;
        if (!string.Equals(cachedWorldsDcKey, dcKey, StringComparison.Ordinal))
            RebuildWorldFilterCache(dcKey);

        var timeSortRefreshDue = filterOptions.SortMode == VenueSortMode.TimeRemainingDescending &&
                                 (now - lastTimeSortRefreshUtc).TotalMilliseconds >= 1000;

        if (venuesRevision != lastFilteredVenuesRevision ||
            currentConfigVer != lastFilteredConfigVersion ||
            filterVersion != lastFilteredFilterVersion ||
            timeSortRefreshDue)
        {
            lastFilteredVenuesRevision = venuesRevision;
            lastFilteredConfigVersion = currentConfigVer;
            lastFilteredFilterVersion = filterVersion;
            lastTimeSortRefreshUtc = now;

            visibleVenues = VenueConsolidator.FilterAndSort(allVenues, filterOptions, now);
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

        cachedAllTagNames = QuickFilterTags
            .Concat(config.CustomTags.Where(t => t.Enabled && !string.IsNullOrWhiteSpace(t.TagName)).Select(t => t.TagName.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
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

        PlaceToolbarItem(ImGui.CalcTextSize("Open Native PF").X + (18f * uiScale));
        if (ImGui.Button("Open Native PF"))
            scanner.TryOpenNativePartyFinder();

        PlaceToolbarItem(ImGui.CalcTextSize("Clear").X + (18f * uiScale));
        if (ImGui.Button("Clear"))
        {
            scanner.ClearCache();
            parseCache.Clear();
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
        var rawCount = scanner.CachedListingCount;
        var consolidatedCount = allVenues.Count;
        var shownCount = visibleVenues.Count;

        ImGui.TextColored(
            new Vector4(0.75f, 0.85f, 0.95f, 1f),
            $"Showing {shownCount} of {consolidatedCount} venues ({rawCount} raw PF listings)");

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
            VenueSortMode.MostShouters => "Sort: Most Shouters",
            VenueSortMode.RecentlySeen => "Sort: Recently Seen",
            VenueSortMode.NameAscending => "Sort: Name (A-Z)",
            VenueSortMode.WorldAscending => "Sort: World (A-Z)",
            VenueSortMode.TimeRemainingDescending => "Sort: Time Left",
            _ => "Sort",
        };
        if (ImGui.BeginCombo("##SortMode", sortLabel))
        {
            DrawSortOption("Most Shouters", VenueSortMode.MostShouters);
            DrawSortOption("Recently Seen", VenueSortMode.RecentlySeen);
            DrawSortOption("Name (A-Z)", VenueSortMode.NameAscending);
            DrawSortOption("World (A-Z)", VenueSortMode.WorldAscending);
            DrawSortOption("Time Left", VenueSortMode.TimeRemainingDescending);
            ImGui.EndCombo();
        }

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

        if (!ImGui.BeginTable("VenueTable", 5, flags, new Vector2(0, height)))
            return;

        var uiScale = ImGuiHelpers.GlobalScale;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Venue", ImGuiTableColumnFlags.WidthStretch, 2.1f);
        ImGui.TableSetupColumn("Ads", ImGuiTableColumnFlags.WidthFixed, 42f * uiScale);
        ImGui.TableSetupColumn("Tags", ImGuiTableColumnFlags.WidthStretch, 1.8f);
        ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 184f * uiScale);
        ImGui.TableHeadersRow();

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

                    // Column 1: Venue Name + snippet preview
                    ImGui.TableNextColumn();
                    if (ImGui.Selectable(
                            $"{EscapeImGuiLabel(venue.DisplayName)}##sel",
                            isSelected,
                            ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap,
                            new Vector2(0, 0)))
                    {
                        selectedVenueKey = isSelected ? null : venue.ConsolidationKey;
                    }

                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.PushTextWrapPos(460f);
                        ImGui.TextUnformatted(venue.PrimaryNormalizedDescription);
                        ImGui.PopTextWrapPos();
                        ImGui.EndTooltip();
                    }

                    // Column 2: Shouter count
                    ImGui.TableNextColumn();
                    if (venue.ShouterCount > 1)
                        ImGui.TextColored(new Vector4(1.0f, 0.82f, 0.35f, 1f), $"{venue.ShouterCount}x");
                    else
                        ImGui.TextDisabled("1x");

                    // Column 3: Tags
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
        if (ImGui.SmallButton("Copy"))
            lifestream.CopyCommand(venue.Address!, config.LifestreamCommandPrefix);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && hasNavAddr)
        {
            var formattedCmd = LifestreamBridge.FormatCommand(venue.Address!, config.LifestreamCommandPrefix);
            var roomNote = venue.Address!.Room is > 0 ? $" (enter FC Room {venue.Address.Room} inside)" : string.Empty;
            ImGui.SetTooltip($"Copy: {formattedCmd}{roomNote}");
        }
        ImGui.EndDisabled();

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

    private void DrawVenueDetailPane(ConsolidatedVenue venue)
    {
        var visible = ImGui.BeginChild("VenueDetailPane", new Vector2(0, 0), true);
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

            if (!string.IsNullOrEmpty(venue.ScheduleHint))
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(0.85f, 0.80f, 1f, 1f), $"[{venue.ScheduleHint}]");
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
            var cmd = LifestreamBridge.FormatCommand(navAddr, config.LifestreamCommandPrefix);
            var roomNote = navAddr.Room is > 0 ? $" (enter FC Room {navAddr.Room} inside)" : string.Empty;
            ImGui.TextDisabled($"Lifestream: {cmd}{roomNote}");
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
        if (ImGui.BeginTable("ShoutersTable", 4, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Shouter", ImGuiTableColumnFlags.WidthFixed, 175f * uiScale);
            ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthFixed, 100f * uiScale);
            ImGui.TableSetupColumn("Ad Text", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 42f * uiScale);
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
