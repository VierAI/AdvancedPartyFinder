namespace AdvancedPartyFinder.Core.Models;

/// <summary>
/// A single Party Finder listing captured from the game client.
/// </summary>
public sealed record RawPfListing
{
    public required ulong ListingId { get; init; }
    public required string CreatorName { get; init; }
    public required string HomeWorld { get; init; }
    public required string CurrentWorld { get; init; }
    public required string Category { get; init; }
    public required bool IsOtherCategory { get; init; }
    public required string RawDescription { get; init; }
    public ushort SecondsRemaining { get; init; }
    public byte SlotsAvailable { get; init; }
    public byte SlotsFilled { get; init; }
    public DateTimeOffset FirstSeenUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenUtc { get; init; } = DateTimeOffset.UtcNow;

    public int GetEffectiveSecondsRemaining(DateTimeOffset now)
    {
        if (SecondsRemaining == 0)
            return 0;

        var elapsed = (int)Math.Max(0, (now - LastSeenUtc).TotalSeconds);
        return Math.Max(0, SecondsRemaining - elapsed);
    }
}

/// <summary>
/// A listing that recently vanished from PF or reached 0s remaining, retained up to 15 minutes.
/// </summary>
public readonly record struct EndedPfListing(RawPfListing Listing, DateTimeOffset EndedUtc);
