using Dalamud.Configuration;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 3;

    // Scanner settings
    public int ScanCooldownSeconds { get; set; } = 6;
    public int MaxPagesPerScan { get; set; } = 10;
    public int StaleListingMinutes { get; set; } = 15;
    public bool AutoScanOnOpen { get; set; } = true;
    public int AutoScanStaleSeconds { get; set; } = 60;
    public bool UseMlVenueEncoder { get; set; } = true;
    public bool OnlyOtherCategoryByDefault { get; set; } = true;
    public bool OnlyReachableRegionsByDefault { get; set; } = false;
    public bool HideNonVenuesByDefault { get; set; } = true;
    public bool SuppressNativePfDuringScan { get; set; } = true;
    public bool SwitchToOtherTabDuringScan { get; set; } = true;

    // UI & Native Button settings
    public bool ShowAdvPfButtonOnNativePf { get; set; } = true;
    public float AdvPfButtonOffsetX { get; set; } = 0f;
    public float AdvPfButtonOffsetY { get; set; } = 0f;
    public bool ShowRawDescriptionToggle { get; set; } = false;
    public bool RequireAllSelectedTags { get; set; } = true;
    public bool Use24HourTime { get; set; } = false;
    public float RecentlyEndedPaneHeight { get; set; } = 140f;
    public float DetailPaneHeight { get; set; } = 210f;

    // Lifestream & Web settings
    public bool ConfirmBeforeLifestreamTravel { get; set; } = false;
    public bool ConfirmBeforeOpeningWebLinks { get; set; } = false;
    public string LifestreamCommandPrefix { get; set; } = "/li";

    // User-customizable keyword tags & blacklist (empty initializers prevent Newtonsoft.Json ObjectCreationHandling.Auto duplicates)
    public bool SeededDefaultExamples { get; set; } = false;
    public List<CustomTagRule> CustomTags { get; set; } = [];
    public List<string> BlacklistTerms { get; set; } = [];

    public HashSet<string> PermanentlyHiddenVenueKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes deserialized configuration collections, comparers, and numeric bounds,
    /// and runs one-time config migrations. Returns true if a migration modified the config.
    /// </summary>
    public bool Normalize()
    {
        var migrated = false;

        ScanCooldownSeconds = Math.Clamp(ScanCooldownSeconds, 5, 60);
        MaxPagesPerScan = Math.Clamp(MaxPagesPerScan, 1, 20);
        StaleListingMinutes = Math.Clamp(StaleListingMinutes, 2, 120);
        AutoScanStaleSeconds = Math.Clamp(AutoScanStaleSeconds, 15, 600);
        if (string.IsNullOrWhiteSpace(LifestreamCommandPrefix))
            LifestreamCommandPrefix = "/li";

        RecentlyEndedPaneHeight = float.IsFinite(RecentlyEndedPaneHeight) && RecentlyEndedPaneHeight > 0f
            ? Math.Clamp(RecentlyEndedPaneHeight, 72f, 520f)
            : 140f;
        DetailPaneHeight = float.IsFinite(DetailPaneHeight) && DetailPaneHeight > 0f
            ? Math.Clamp(DetailPaneHeight, 110f, 600f)
            : 210f;

        CustomTags ??= [];
        BlacklistTerms ??= [];
        PermanentlyHiddenVenueKeys = PermanentlyHiddenVenueKeys is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(PermanentlyHiddenVenueKeys, StringComparer.OrdinalIgnoreCase);

        if (!SeededDefaultExamples)
        {
            if (CustomTags.Count == 0)
            {
                CustomTags.Add(new CustomTagRule
                {
                    TagName = "Live Band",
                    KeywordsCsv = "band, bard, concert",
                    Enabled = true,
                });
            }

            if (BlacklistTerms.Count == 0)
            {
                BlacklistTerms.Add("gil selling");
                BlacklistTerms.Add("rmt");
            }

            SeededDefaultExamples = true;
            migrated = true;
        }

        if (Version < 2)
        {
            CustomTags.RemoveAll(r =>
                string.Equals(r.TagName?.Trim(), "Mare", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.KeywordsCsv?.Trim(), "mare, syncshell", StringComparison.OrdinalIgnoreCase));
            Version = 2;
            migrated = true;
        }

        // Deduplicate BlacklistTerms (case-insensitive)
        var dedupBlacklist = new List<string>(BlacklistTerms.Count);
        var seenBlacklist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in BlacklistTerms)
        {
            var trimmed = term?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seenBlacklist.Add(trimmed))
                dedupBlacklist.Add(trimmed);
        }

        if (dedupBlacklist.Count != BlacklistTerms.Count)
        {
            BlacklistTerms = dedupBlacklist;
            migrated = true;
        }

        // Deduplicate CustomTags (case-insensitive on TagName + KeywordsCsv + UseRegex)
        var dedupTags = new List<CustomTagRule>(CustomTags.Count);
        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in CustomTags)
        {
            if (rule is null)
                continue;

            var key = $"{rule.TagName?.Trim() ?? string.Empty}|{rule.KeywordsCsv?.Trim() ?? string.Empty}|{rule.UseRegex}";
            if (seenTags.Add(key))
                dedupTags.Add(rule);
        }

        if (dedupTags.Count != CustomTags.Count)
        {
            CustomTags = dedupTags;
            migrated = true;
        }

        if (Version < 3)
        {
            Version = 3;
            migrated = true;
        }

        return migrated;
    }
}
