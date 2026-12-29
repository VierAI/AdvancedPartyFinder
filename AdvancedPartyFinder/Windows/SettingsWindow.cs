using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;
using AdvancedPartyFinder.Services;

namespace AdvancedPartyFinder.Windows;

public sealed class SettingsWindow : Window
{
    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly Action notifyConfigChanged;
    private readonly ApfEncoderService? encoderService;
    private readonly WebVenueDirectoryService? webDirectoryService;

    private string newTagName = string.Empty;
    private string newTagKeywords = string.Empty;
    private bool newTagUseRegex;
    private string newTagError = string.Empty;
    private string newBlacklistTerm = string.Empty;
    private int activeSettingsTab;

    public SettingsWindow(
        Configuration config,
        Action saveConfig,
        Action notifyConfigChanged,
        ApfEncoderService? encoderService = null,
        WebVenueDirectoryService? webDirectoryService = null)
        : base("Advanced Party Finder Settings###AdvancedPartyFinderSettings")
    {
        this.config = config;
        this.saveConfig = saveConfig;
        this.notifyConfigChanged = notifyConfigChanged;
        this.encoderService = encoderService;
        this.webDirectoryService = webDirectoryService;

        Size = new Vector2(560, 500);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw() => DrawEmbeddedContent();

    /// <summary>
    /// Renders the settings tabs & body inside MainWindow's sleek in-window Settings overlay sub-window.
    /// </summary>
    public void DrawEmbeddedContent()
    {
        DrawPillTabSelector();
        ImGui.Spacing();

        ImGui.BeginChild("##EmbeddedSettingsScrollBody", new Vector2(0, 0), false);
        try
        {
            switch (activeSettingsTab)
            {
                case 1:
                    DrawCustomTagsTab();
                    break;
                case 2:
                    DrawBlacklistTab();
                    break;
                default:
                    DrawScannerAndUiTab();
                    break;
            }
        }
        finally
        {
            ImGui.EndChild();
        }
    }

    private void DrawPillTabSelector()
    {
        ReadOnlySpan<string> tabs = ["Scanner & Directories", "Custom Tags", "Blacklist & Hidden"];
        for (var i = 0; i < tabs.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, 6);

            var active = activeSettingsTab == i;
            var bg = active
                ? new Vector4(0.22f, 0.48f, 0.76f, 0.96f)
                : new Vector4(0.18f, 0.20f, 0.25f, 0.90f);
            var hover = active
                ? new Vector4(0.26f, 0.54f, 0.84f, 1.0f)
                : new Vector4(0.25f, 0.28f, 0.34f, 0.95f);

            ImGui.PushStyleColor(ImGuiCol.Button, bg);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hover);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, hover);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 12f);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(14f, 5f));

            if (ImGui.Button($"{tabs[i]}##SettingsPillTab_{i}"))
                activeSettingsTab = i;

            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(3);
        }
    }

    private void DrawScannerAndUiTab()
    {
        var changed = false;

        ImGui.TextUnformatted("Party Finder Scanner");
        ImGui.Separator();

        var cooldown = Math.Clamp(config.ScanCooldownSeconds, 5, 30);
        if (ImGui.SliderInt("Scan Cooldown (seconds)", ref cooldown, 5, 30))
        {
            config.ScanCooldownSeconds = cooldown;
            changed = true;
        }

        var maxPages = config.MaxPagesPerScan;
        if (ImGui.SliderInt("Max Pages per Scan", ref maxPages, 1, 20))
        {
            config.MaxPagesPerScan = maxPages;
            changed = true;
        }

        var staleMins = config.StaleListingMinutes;
        if (ImGui.SliderInt("Expire Stale Listings After (minutes)", ref staleMins, 2, 60))
        {
            config.StaleListingMinutes = staleMins;
            changed = true;
        }

        var autoScan = config.AutoScanOnOpen;
        if (ImGui.Checkbox("Auto-scan when opened if cache is empty or stale", ref autoScan))
        {
            config.AutoScanOnOpen = autoScan;
            changed = true;
        }

        if (config.AutoScanOnOpen)
        {
            var autoStale = config.AutoScanStaleSeconds;
            if (ImGui.SliderInt("Auto-Scan Stale Threshold (seconds)", ref autoStale, 15, 600))
            {
                config.AutoScanStaleSeconds = autoStale;
                changed = true;
            }
        }

        var useEncoder = config.UseMlVenueEncoder;
        if (ImGui.Checkbox("Use ML Venue Encoder (trial-v4 ONNX, automatic regex fallback)", ref useEncoder))
        {
            config.UseMlVenueEncoder = useEncoder;
            changed = true;
        }

        if (encoderService is not null)
            ImGui.TextDisabled($"Encoder status: {encoderService.StatusSummary}");

        var suppress = config.SuppressNativePfDuringScan;
        if (ImGui.Checkbox("Keep native PF hidden during background Scan PF", ref suppress))
        {
            config.SuppressNativePfDuringScan = suppress;
            changed = true;
        }

        var switchTab = config.SwitchToOtherTabDuringScan;
        if (ImGui.Checkbox("Auto-switch to 'Other' tab during background scan", ref switchTab))
        {
            config.SwitchToOtherTabDuringScan = switchTab;
            changed = true;
        }

        var onlyOther = config.OnlyOtherCategoryByDefault;
        if (ImGui.Checkbox("Default filter: Other tab only", ref onlyOther))
        {
            config.OnlyOtherCategoryByDefault = onlyOther;
            changed = true;
        }

        var onlyReachable = config.OnlyReachableRegionsByDefault;
        if (ImGui.Checkbox("Default filter: Reachable regions only", ref onlyReachable))
        {
            config.OnlyReachableRegionsByDefault = onlyReachable;
            changed = true;
        }

        var hideNonVenues = config.HideNonVenuesByDefault;
        if (ImGui.Checkbox("Default filter: Hide non-venues (no location, time, or web link)", ref hideNonVenues))
        {
            config.HideNonVenuesByDefault = hideNonVenues;
            changed = true;
        }

        var requireAllTags = config.RequireAllSelectedTags;
        if (ImGui.Checkbox("Require ALL selected tags (unchecked = match ANY selected tag)", ref requireAllTags))
        {
            config.RequireAllSelectedTags = requireAllTags;
            changed = true;
        }

        var use24Hour = config.Use24HourTime;
        if (ImGui.Checkbox("Use 24-hour time format in Time column (unchecked = 12-hour)", ref use24Hour))
        {
            config.Use24HourTime = use24Hour;
            changed = true;
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Native Party Finder Button ('Adv PF')");
        ImGui.Separator();

        var showBtn = config.ShowAdvPfButtonOnNativePf;
        if (ImGui.Checkbox("Show native-styled 'Adv PF' pill button on Party Finder window", ref showBtn))
        {
            config.ShowAdvPfButtonOnNativePf = showBtn;
            changed = true;
        }

        if (config.ShowAdvPfButtonOnNativePf)
        {
            var ox = config.AdvPfButtonOffsetX;
            if (ImGui.DragFloat("Fine X Nudge (from Refresh button)", ref ox, 1f, -300f, 300f, "%.0f px"))
            {
                config.AdvPfButtonOffsetX = ox;
                changed = true;
            }

            var oy = config.AdvPfButtonOffsetY;
            if (ImGui.DragFloat("Fine Y Nudge (from Refresh button)", ref oy, 1f, -300f, 300f, "%.0f px"))
            {
                config.AdvPfButtonOffsetY = oy;
                changed = true;
            }

            if (ImGui.SmallButton("Reset Button Position"))
            {
                config.AdvPfButtonOffsetX = 0f;
                config.AdvPfButtonOffsetY = 0f;
                changed = true;
            }
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Lifestream & Links");
        ImGui.Separator();

        var confirmTravel = config.ConfirmBeforeLifestreamTravel;
        if (ImGui.Checkbox("Require Ctrl+Click on 'Go' button to trigger Lifestream", ref confirmTravel))
        {
            config.ConfirmBeforeLifestreamTravel = confirmTravel;
            changed = true;
        }

        var confirmWeb = config.ConfirmBeforeOpeningWebLinks;
        if (ImGui.Checkbox("Ask confirmation before opening external web links", ref confirmWeb))
        {
            config.ConfirmBeforeOpeningWebLinks = confirmWeb;
            changed = true;
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("External Web Directories & Venue Enrichment (Enabled by Default)");
        ImGui.Separator();

        var enableWebDirs = config.EnableWebVenueDirectories;
        if (ImGui.Checkbox("Enable external web venue enrichment (ffxivvenues.com, partake.gg & *.carrd.co / *.crd.co)", ref enableWebDirs))
        {
            config.EnableWebVenueDirectories = enableWebDirs;
            changed = true;
            if (enableWebDirs)
                webDirectoryService?.EnsureFresh();
        }

        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.66f, 0.70f, 0.78f, 1f));
        ImGui.TextWrapped("When enabled (on by default), APF fetches public venue listings from api.ffxivvenues.com and api.partake.gg, loads venue banner images over HTTPS when you select a venue, and scans *.carrd.co / *.crd.co pages over HTTPS for fallback venue locations and PlayerSync / Lightless / Snowcloak syncshells. Other venue domains are never fetched automatically unless you explicitly click Scan Website in a venue's details.");
        ImGui.PopStyleColor();

        if (webDirectoryService is not null)
        {
            ImGui.TextDisabled($"Web directories: {webDirectoryService.StatusSummary}");
            ImGui.BeginDisabled(!config.EnableWebVenueDirectories || webDirectoryService.IsFetching);
            if (ImGui.SmallButton("Refresh Web Directories"))
                webDirectoryService.TriggerManualRefresh();
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.TextDisabled("Venue data powered by ffxivvenues.com and partake.gg");
        }

        if (changed)
            SaveAndNotify();

    }

    private void DrawCustomTagsTab()
    {
        ImGui.TextWrapped("Add your own keyword tags. Listings matching any comma-separated keyword (or regex) will receive that tag badge and become filterable in the main window.");
        ImGui.Spacing();

        ImGui.SetNextItemWidth(130);
        ImGui.InputText("Tag Name", ref newTagName, 32);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220);
        ImGui.InputText("Keywords (comma-sep)", ref newTagKeywords, 160);
        ImGui.SameLine();
        ImGui.Checkbox("Regex", ref newTagUseRegex);
        ImGui.SameLine();
        if (ImGui.Button("Add"))
        {
            newTagError = string.Empty;
            if (!string.IsNullOrWhiteSpace(newTagName) && !string.IsNullOrWhiteSpace(newTagKeywords))
            {
                var trimmedKeywords = newTagKeywords.Trim();
                if (newTagUseRegex && !KeywordTagger.TryValidateCustomRegex(trimmedKeywords, out var err))
                {
                    newTagError = $"Invalid regex: {err}";
                }
                else
                {
                    config.CustomTags.Add(new CustomTagRule
                    {
                        TagName = newTagName.Trim(),
                        KeywordsCsv = trimmedKeywords,
                        UseRegex = newTagUseRegex,
                        Enabled = true,
                    });
                    newTagName = string.Empty;
                    newTagKeywords = string.Empty;
                    newTagUseRegex = false;
                    SaveAndNotify();
                }
            }
        }

        if (!string.IsNullOrEmpty(newTagError))
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.45f, 1f), newTagError);

        ImGui.Separator();

        var removeIdx = -1;
        var changed = false;

        if (ImGui.BeginTable("CustomTagsTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, 32);
            ImGui.TableSetupColumn("Tag", ImGuiTableColumnFlags.WidthFixed, 110);
            ImGui.TableSetupColumn("Keywords / Pattern", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Regex", ImGuiTableColumnFlags.WidthFixed, 48);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 56);
            ImGui.TableHeadersRow();

            for (var i = 0; i < config.CustomTags.Count; i++)
            {
                var rule = config.CustomTags[i];
                ImGui.PushID(i);
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                var enabled = rule.Enabled;
                if (ImGui.Checkbox("##on", ref enabled))
                {
                    rule.Enabled = enabled;
                    changed = true;
                }

                ImGui.TableNextColumn();
                var name = rule.TagName;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputText("##name", ref name, 32))
                {
                    rule.TagName = name;
                    changed = true;
                }

                ImGui.TableNextColumn();
                var kw = rule.KeywordsCsv;
                string? rowRegexErr = null;
                var invalidRegex = rule.UseRegex && !KeywordTagger.TryValidateCustomRegex(kw, out rowRegexErr);
                if (invalidRegex)
                    ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.95f, 0.30f, 0.30f, 1f));
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputText("##kw", ref kw, 160))
                {
                    rule.KeywordsCsv = kw;
                    changed = true;
                }
                if (invalidRegex)
                {
                    ImGui.PopStyleColor();
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip($"Invalid regex: {rowRegexErr}");
                }

                ImGui.TableNextColumn();
                var rx = rule.UseRegex;
                if (ImGui.Checkbox("##rx", ref rx))
                {
                    rule.UseRegex = rx;
                    changed = true;
                }

                ImGui.TableNextColumn();
                if (ImGui.SmallButton("Delete"))
                    removeIdx = i;

                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        if (removeIdx >= 0)
        {
            config.CustomTags.RemoveAt(removeIdx);
            changed = true;
        }

        if (changed)
            SaveAndNotify();
    }

    private void DrawBlacklistTab()
    {
        ImGui.TextWrapped("Listings containing any blacklisted phrase (case-insensitive, matched against normalized text) will be ignored.");
        ImGui.Spacing();

        ImGui.SetNextItemWidth(300);
        ImGui.InputText("##NewBlacklist", ref newBlacklistTerm, 80);
        ImGui.SameLine();
        if (ImGui.Button("Add Blacklist Term") && !string.IsNullOrWhiteSpace(newBlacklistTerm))
        {
            var term = newBlacklistTerm.Trim();
            if (!config.BlacklistTerms.Contains(term, StringComparer.OrdinalIgnoreCase))
            {
                config.BlacklistTerms.Add(term);
                SaveAndNotify();
            }

            newBlacklistTerm = string.Empty;
        }

        ImGui.Separator();

        var removeIdx = -1;
        for (var i = 0; i < config.BlacklistTerms.Count; i++)
        {
            ImGui.PushID(i);
            if (ImGui.SmallButton("X"))
                removeIdx = i;
            ImGui.SameLine();
            ImGui.TextUnformatted(config.BlacklistTerms[i]);
            ImGui.PopID();
        }

        if (removeIdx >= 0)
        {
            config.BlacklistTerms.RemoveAt(removeIdx);
            SaveAndNotify();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted($"Permanently Hidden Venues: {config.PermanentlyHiddenVenueKeys.Count}");
        if (config.PermanentlyHiddenVenueKeys.Count > 0 && ImGui.Button("Unhide All Permanently Hidden Venues"))
        {
            config.PermanentlyHiddenVenueKeys.Clear();
            SaveAndNotify();
        }
    }

    private void SaveAndNotify()
    {
        saveConfig();
        notifyConfigChanged();
    }
}
