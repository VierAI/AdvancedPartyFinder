namespace AdvancedPartyFinder.Core.Models;

public enum VenueSortMode
{
    MostShouters,
    OpenNowFirst,
    RecentlySeen,
    NameAscending,
    WorldAscending,
    TimeRemainingDescending,
}

public sealed class VenueFilterOptions
{
    public string SearchQuery { get; set; } = string.Empty;
    public HashSet<string> RequiredTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ExcludedTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string DataCenterFilter { get; set; } = string.Empty;
    public string WorldFilter { get; set; } = string.Empty;
    public HousingDistrict? DistrictFilter { get; set; }
    public bool OnlyWithAddress { get; set; }
    public bool OnlyOtherCategory { get; set; } = true;
    public bool OnlyReachableRegions { get; set; }
    public string PlayerHomeRegion { get; set; } = string.Empty;
    public bool RequireAllSelectedTags { get; set; } = true;
    public VenueSortMode SortMode { get; set; } = VenueSortMode.MostShouters;
    public HashSet<string> HiddenVenueKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
}
