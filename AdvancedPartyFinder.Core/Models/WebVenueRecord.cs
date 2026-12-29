namespace AdvancedPartyFinder.Core.Models;

/// <summary>
/// Controls how external web venue directories (ffxivvenues.com, Partake.gg) interact with live in-game PF results.
/// </summary>
public enum WebVenueDisplayMode
{
    /// <summary>Only enrich live in-game PF listings (fill missing links, Discord, Sync info, and tags).</summary>
    EnrichOnly = 0,

    /// <summary>Enrich live PF listings AND show non-PF venues confirmed open today (Veni live override / Partake active event).</summary>
    IncludeLiveConfirmed = 1,

    /// <summary>Enrich live PF listings AND show both live-confirmed and recurring scheduled-open approved venues (e.g. modded non-PF venues).</summary>
    IncludeScheduledOpen = 2,
}

/// <summary>
/// One parsed syncshell entry (PlayerSync, Lightless, Snowcloak, or generic Sync) with optional password.
/// </summary>
public sealed record VenueSyncShell(string ClientLabel, string Code, string? Password = null)
{
    public string DisplayText => string.IsNullOrWhiteSpace(Password)
        ? $"{ClientLabel}: {Code}"
        : $"{ClientLabel}: {Code} (pw: {Password})";
}

/// <summary>
/// Normalized external directory record fetched from ffxivvenues.com (REST) or Partake.gg (GraphQL).
/// </summary>
public sealed record WebVenueRecord
{
    public required string Source { get; init; }
    public required string SourceId { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public string FlavorDescription { get; init; } = string.Empty;
    public VenueAddress? Address { get; init; }
    public required IReadOnlyList<string> Urls { get; init; }
    public required IReadOnlyList<string> Tags { get; init; }
    public string? BannerUrl { get; init; }
    public IReadOnlyList<VenueSyncShell> SyncShells { get; init; } = Array.Empty<VenueSyncShell>();
    public bool IsLiveConfirmedToday { get; init; }
    public bool IsScheduledOpenNow { get; init; }
    public bool Is24x7 { get; init; }
    public DateTimeOffset? ActiveWindowStartUtc { get; init; }
    public DateTimeOffset? ActiveWindowEndUtc { get; init; }
    public DateTimeOffset? LastModifiedUtc { get; init; }
}
