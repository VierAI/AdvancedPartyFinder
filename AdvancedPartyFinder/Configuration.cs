using Dalamud.Configuration;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 2;

    // Scanner settings
    public int ScanCooldownSeconds { get; set; } = 6;
    public int MaxPagesPerScan { get; set; } = 10;
    public int StaleListingMinutes { get; set; } = 15;
    public bool AutoScanOnOpen { get; set; } = true;
    public int AutoScanStaleSeconds { get; set; } = 60;
    public bool OnlyOtherCategoryByDefault { get; set; } = true;
    public bool OnlyReachableRegionsByDefault { get; set; } = false;
    public bool SuppressNativePfDuringScan { get; set; } = true;
    public bool SwitchToOtherTabDuringScan { get; set; } = true;

    // UI & Native Button settings
    public bool ShowAdvPfButtonOnNativePf { get; set; } = true;
    public float AdvPfButtonOffsetX { get; set; } = 0f;
    public float AdvPfButtonOffsetY { get; set; } = 0f;
    public bool ShowRawDescriptionToggle { get; set; } = false;
    public bool RequireAllSelectedTags { get; set; } = true;
    public bool Use24HourTime { get; set; } = false;

    // Lifestream & Web settings
    public bool ConfirmBeforeLifestreamTravel { get; set; } = false;
    public bool ConfirmBeforeOpeningWebLinks { get; set; } = false;
    public string LifestreamCommandPrefix { get; set; } = "/li";

    // User-customizable keyword tags & blacklist
    public List<CustomTagRule> CustomTags { get; set; } =
    [
        new CustomTagRule { TagName = "Live Band", KeywordsCsv = "band, bard, concert", Enabled = true },
    ];

    public List<string> BlacklistTerms { get; set; } =
    [
        "gil selling",
        "rmt",
    ];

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

        CustomTags ??= [];
        BlacklistTerms ??= [];
        PermanentlyHiddenVenueKeys = PermanentlyHiddenVenueKeys is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(PermanentlyHiddenVenueKeys, StringComparer.OrdinalIgnoreCase);

        if (Version < 2)
        {
            CustomTags.RemoveAll(r =>
                string.Equals(r.TagName?.Trim(), "Mare", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.KeywordsCsv?.Trim(), "mare, syncshell", StringComparison.OrdinalIgnoreCase));
            Version = 2;
            migrated = true;
        }

        return migrated;
    }
}
