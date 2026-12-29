namespace AdvancedPartyFinder.Core.Models;

public enum HousingDistrict
{
    Unknown = 0,
    Mist = 1,
    LavenderBeds = 2,
    Goblet = 3,
    Shirogane = 4,
    Empyreum = 5,
}

/// <summary>
/// Parsed and normalized housing or outdoor event location ready for deduplication and Lifestream navigation.
/// </summary>
public sealed record VenueAddress
{
    public required string World { get; init; }
    public string DataCenter { get; init; } = string.Empty;
    public string Region { get; init; } = string.Empty;
    public required HousingDistrict District { get; init; }
    public required int Ward { get; init; }
    public int? Plot { get; init; }
    public int? Apartment { get; init; }
    public int? Room { get; init; }
    public bool IsSubdivision { get; init; }
    public bool WorldWasInferred { get; init; }
    public string? Landmark { get; init; }
    public string? OutdoorLocationName { get; init; }
    public string? LifestreamAetheryte { get; init; }

    public bool HasExactPlot => District != HousingDistrict.Unknown && Ward is >= 1 and <= 30 && Plot is >= 1 and <= 60;
    public bool HasApartment => District != HousingDistrict.Unknown && Ward is >= 1 and <= 30 && Apartment is >= 1 and <= 90;
    public bool HasWardOnly => District != HousingDistrict.Unknown && Ward is >= 1 and <= 30 && Plot is null && Apartment is null;
    public bool IsOutdoor => District == HousingDistrict.Unknown &&
                             !string.IsNullOrWhiteSpace(OutdoorLocationName) &&
                             !string.IsNullOrWhiteSpace(LifestreamAetheryte);

    public bool IsNavigable => !string.IsNullOrWhiteSpace(World) && (HasExactPlot || HasApartment || HasWardOnly || IsOutdoor);

    public string DistrictDisplayName => District switch
    {
        HousingDistrict.Mist => "Mist",
        HousingDistrict.LavenderBeds => "Lavender Beds",
        HousingDistrict.Goblet => "Goblet",
        HousingDistrict.Shirogane => "Shirogane",
        HousingDistrict.Empyreum => "Empyreum",
        _ => "Unknown",
    };

    public string DistrictLifestreamToken => District switch
    {
        HousingDistrict.Mist => "Mist",
        HousingDistrict.LavenderBeds => "Lavender",
        HousingDistrict.Goblet => "Goblet",
        HousingDistrict.Shirogane => "Shirogane",
        HousingDistrict.Empyreum => "Empyreum",
        _ => string.Empty,
    };

    private string? cachedCanonicalKey;
    private string? cachedDisplayString;
    private string? cachedLifestreamArgs;
    private string? cachedLifestreamCmd;

    /// <summary>
    /// Canonical lowercase key used to consolidate multiple shouters advertising the same location.
    /// </summary>
    public string CanonicalKey => cachedCanonicalKey ??= BuildCanonicalKey();

    private string BuildCanonicalKey()
    {
        var world = World.Trim().ToLowerInvariant();
        if (IsOutdoor)
            return $"{world}|outdoor|{OutdoorLocationName!.Trim().ToLowerInvariant()}";

        var district = District.ToString().ToLowerInvariant();
        if (HasExactPlot)
        {
            return Room is > 0
                ? $"{world}|{district}|w{Ward}|p{Plot}|r{Room}"
                : $"{world}|{district}|w{Ward}|p{Plot}";
        }

        if (HasApartment)
        {
            var sub = IsSubdivision ? "|sub" : string.Empty;
            return $"{world}|{district}|w{Ward}{sub}|a{Apartment}";
        }

        var wardSub = IsSubdivision ? "|sub" : string.Empty;
        var lm = !string.IsNullOrWhiteSpace(Landmark) ? $"|{Landmark.Trim().ToLowerInvariant()}" : string.Empty;
        return $"{world}|{district}|w{Ward}{wardSub}{lm}";
    }

    public string DisplayString => cachedDisplayString ??= BuildDisplayString();

    private string BuildDisplayString()
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(World))
            parts.Add(WorldWasInferred ? $"{World}*" : World);

        if (IsOutdoor)
        {
            parts.Add(OutdoorLocationName!);
            return string.Join(" · ", parts);
        }

        if (District != HousingDistrict.Unknown)
            parts.Add(DistrictDisplayName);

        var wardPlot = $"W{Ward}";
        if (Plot is > 0)
        {
            wardPlot += $" P{Plot}";
            if (Room is > 0)
                wardPlot += $" Rm{Room}";
        }
        else if (Apartment is > 0)
        {
            wardPlot += IsSubdivision ? $" Sub Apt {Apartment}" : $" Apt {Apartment}";
        }
        else
        {
            if (IsSubdivision)
                wardPlot += " (Sub)";
            if (!string.IsNullOrWhiteSpace(Landmark))
                wardPlot += $" ({Landmark})";
        }

        parts.Add(wardPlot);
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Argument string passed to Lifestream's ExecuteCommand IPC (without leading "/li ").
    /// For outdoor locations, returns "<World> -> <Aetheryte>" for display/copy while LifestreamBridge
    /// executes world-hop + aetheryte teleport automatically.
    /// </summary>
    public string ToLifestreamArguments() => cachedLifestreamArgs ??= BuildLifestreamArguments();

    private string BuildLifestreamArguments()
    {
        if (!IsNavigable)
            return string.Empty;

        if (IsOutdoor)
            return $"{World} -> {LifestreamAetheryte}";

        if (HasExactPlot)
            return $"{World} {DistrictLifestreamToken} w{Ward} p{Plot}";

        if (HasApartment)
        {
            return IsSubdivision
                ? $"{World} {DistrictLifestreamToken} w{Ward} s a{Apartment}"
                : $"{World} {DistrictLifestreamToken} w{Ward} a{Apartment}";
        }

        return $"{World} {DistrictLifestreamToken} w{Ward}";
    }

    /// <summary>
    /// Full chat command suitable for clipboard copy or /li execution.
    /// </summary>
    public string ToLifestreamCommand() => cachedLifestreamCmd ??= BuildLifestreamCommand();

    private string BuildLifestreamCommand()
    {
        if (!IsNavigable)
            return string.Empty;

        if (IsOutdoor)
            return $"/li {World} (then /li {LifestreamAetheryte})";

        var args = ToLifestreamArguments();
        return string.IsNullOrEmpty(args) ? string.Empty : $"/li {args}";
    }
}
