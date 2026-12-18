namespace AdvancedPartyFinder.Core.Models;

public enum TagCategory
{
    Rating,
    VenueType,
    Activity,
    Music,
    Gambling,
    Community,
    Custom,
}

public sealed record TagDefinition(
    string Name,
    TagCategory Category,
    string Description);

public sealed class CustomTagRule
{
    public string TagName { get; set; } = string.Empty;
    public string KeywordsCsv { get; set; } = string.Empty;
    public bool UseRegex { get; set; }
    public bool Enabled { get; set; } = true;
}
