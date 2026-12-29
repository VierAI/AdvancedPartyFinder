namespace AdvancedPartyFinder.Core.Models;

/// <summary>
/// A single shouter's parsed listing within a consolidated venue group.
/// </summary>
public sealed record ParsedListing
{
    public required RawPfListing Raw { get; init; }
    public required string NormalizedDescription { get; init; }
    public required string ExtractedName { get; init; }
    public string FlavorDescription { get; init; } = string.Empty;
    public VenueAddress? Address { get; init; }
    public required IReadOnlyList<string> Tags { get; init; }
    public required IReadOnlyList<string> Urls { get; init; }
    public string? ScheduleHint { get; init; }
    public VenueSchedule? Schedule { get; init; }
    public bool HasBoxedText { get; init; }
    public bool? EncoderIsVenue { get; init; }
    public bool UsedEncoder { get; init; }
}

/// <summary>
/// One deduplicated venue representing 1 or more PF listings/shouters.
/// </summary>
public sealed record ConsolidatedVenue
{
    public required string ConsolidationKey { get; init; }
    public required string DisplayName { get; init; }
    public string FlavorDescription { get; init; } = string.Empty;
    public required string PrimaryNormalizedDescription { get; init; }
    public required string PrimaryRawDescription { get; init; }
    public required ulong PrimaryListingId { get; init; }
    public VenueAddress? Address { get; init; }
    public bool AddressFromWebsite { get; init; }
    public required IReadOnlyList<string> Tags { get; init; }
    public required IReadOnlyList<string> Urls { get; init; }
    public string? ScheduleHint { get; init; }
    public VenueSchedule? Schedule { get; init; }
    public required IReadOnlyList<ParsedListing> Shouters { get; init; }
    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; }
    public ushort MaxSecondsRemaining { get; init; }
    public bool IsOtherCategory { get; init; }
    public bool IsLikelyVenue { get; init; } = true;
    public bool IsHiringOnly { get; init; }
    public bool IsWebOnly { get; init; }
    public bool IsWebLiveConfirmed { get; init; }
    public IReadOnlyList<string> WebSources { get; init; } = Array.Empty<string>();
    public string? WebBannerUrl { get; init; }
    public IReadOnlyList<VenueSyncShell> SyncShells { get; init; } = Array.Empty<VenueSyncShell>();
    public DateTimeOffset? WebLastModifiedUtc { get; init; }

    public int ShouterCount => Shouters.Count;
    public required string PrimaryWorld { get; init; }
    public required string PrimaryDataCenter { get; init; }
    public required string PrimaryRegion { get; init; }

    public int GetEffectiveMaxSecondsRemaining(DateTimeOffset now)
    {
        if (Shouters.Count == 0)
            return MaxSecondsRemaining;

        var max = 0;
        foreach (var shouter in Shouters)
        {
            var eff = shouter.Raw.GetEffectiveSecondsRemaining(now);
            if (eff > max)
                max = eff;
        }

        return max;
    }

    /// <summary>
    /// Pre-built lowercase searchable text across name, normalized ads, shouter names, worlds, URLs, and tags.
    /// </summary>
    public required string SearchBlob { get; init; }
}
