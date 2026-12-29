using System.Text.RegularExpressions;

namespace AdvancedPartyFinder.Core.Parsing;

public sealed record OutdoorSpotMatch(
    string DisplayName,
    string LifestreamAetheryte,
    int Index,
    int Length);

/// <summary>
/// Recognizes outdoor FFXIV event/festival/beach destinations (e.g. Costa del Sol, Mih Khetto's Amphitheatre,
/// Gold Saucer Event Square, Camp Bronze Lake) and housing-ward outdoor landmarks (e.g. Ward 6 Beach, Brimming Heart).
/// Avoids broad overworld region names (like "Black Shroud" or "Thanalan") so casual walk-up RP hooks aren't misclassified.
/// </summary>
public static class OutdoorLocationCatalog
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private sealed record SpotRule(string DisplayName, string LifestreamAetheryte, Regex Pattern);

    private static readonly SpotRule[] Rules =
    [
        Rule("Costa del Sol", "Costa del Sol", @"\bcosta\s+del\s+sol\b"),
        Rule("Bloodshore (Costa del Sol)", "Costa del Sol", @"\bbloodshore\b"),
        Rule("Hidden Falls (Costa del Sol)", "Costa del Sol", @"\bhidden\s+falls\b"),
        Rule("Camp Bronze Lake", "Camp Bronze Lake", @"\b(?:camp\s+)?bronze\s+lake\b"),
        Rule("Forgotten Springs", "Forgotten Springs", @"\bforgotten\s+springs\b"),
        Rule("Mih Khetto's Amphitheatre", "Mih Khetto's Amphitheatre", @"\bmih\s+khetto(?:'?s)?(?:\s+amphitheat(?:re|er))?\b|\bgridania\s+amphitheat(?:re|er)\b"),
        Rule("Gold Saucer (Event Square)", "The Gold Saucer", @"\bevent\s+square\b"),
        Rule("Gold Saucer (Round Square)", "The Gold Saucer", @"\bround\s+square\b"),
        Rule("Gold Saucer (Wonder Square)", "The Gold Saucer", @"\bwonder\s+square\b"),
        Rule("The Gold Saucer", "The Gold Saucer", @"\bgold\s+saucer\b"),
        Rule("Limsa (Aftcastle)", "Limsa Lominsa", @"\b(?:the\s+)?aftcastle\b"),
        Rule("Limsa (Lower Decks)", "Limsa Lominsa", @"\blimsa(?:\s+lominsa)?\s+lower\s+decks\b|\blower\s+decks\b"),
        Rule("Limsa (Upper Decks)", "Limsa Lominsa", @"\blimsa(?:\s+lominsa)?\s+upper\s+decks\b|\bdrowning\s+wench\b"),
        Rule("Ul'dah (Quicksand)", "Ul'dah", @"\b(?:the\s+)?quicksands?\b"),
        Rule("Ul'dah (Ruby Road)", "Ul'dah", @"\bruby\s+road\s+exchange\b"),
        Rule("Ul'dah (Steps of Nald)", "Ul'dah", @"\bsteps\s+of\s+nald\b"),
        Rule("Ul'dah (Steps of Thal)", "Ul'dah", @"\bsteps\s+of\s+thal\b"),
        Rule("Kugane (Shiokaze Hostelry)", "Kugane", @"\bshiokaze(?:\s+hostelry)?\b"),
        Rule("Kugane (Bokairo Inn)", "Kugane", @"\bbokairo(?:\s+inn)?\b"),
        Rule("Ruby Sea (Onokoro)", "Onokoro", @"\bonokoro\b"),
        Rule("Ruby Sea (Tamamizu)", "Tamamizu", @"\btamamizu\b"),
        Rule("Ishgard (Firmament)", "Foundation", @"\b(?:the\s+)?firmament\b"),
        Rule("Eulmore (The Beehive)", "Eulmore", @"\b(?:the\s+)?beehive\b|\beulmore\b"),
        Rule("Solution Nine (True Vue)", "Solution Nine", @"\btrue\s+vue\b"),
        Rule("Solution Nine (Nexus Arcade)", "Solution Nine", @"\bnexus\s+arcade\b"),
    ];

    private static readonly Regex WardLandmarkRegex = new(
        @"\b(?<lm>(?:north|south|east|west|hidden|private)\s+beach|beach|shore|shoreline|docks?|pier|boardwalk|brimming\s+heart|amphitheat(?:re|er)|plaza|courtyard|hot\s+springs?|onsen|pool|waterfall|gazebo|windmill|lighthouse)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex OutdoorEventSignalRegex = new(
        @"\b(?:party|bash|rave|festival|fest|concert|live\s+dj|djs?|bard|band|music|dance|dancing|beach\s+party|fireworks|giveaways?|prizes?|gamba|contest|glam|gpose|venue|club|bar|cafe|lounge|open\s+now|now\s+open)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static SpotRule Rule(string display, string aetheryte, string pattern) =>
        new(display, aetheryte, new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout));

    public static OutdoorSpotMatch? TryFindOutdoorSpot(string scrubbedText)
    {
        if (string.IsNullOrWhiteSpace(scrubbedText))
            return null;

        try
        {
            foreach (var rule in Rules)
            {
                var m = rule.Pattern.Match(scrubbedText);
                if (m.Success)
                    return new OutdoorSpotMatch(rule.DisplayName, rule.LifestreamAetheryte, m.Index, m.Length);
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return null;
    }

    public static string? TryFindWardLandmark(string localWindowText)
    {
        if (string.IsNullOrWhiteSpace(localWindowText))
            return null;

        try
        {
            var m = WardLandmarkRegex.Match(localWindowText);
            if (!m.Success)
                return null;

            var words = m.Groups["lm"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < words.Length; i++)
                words[i] = char.ToUpperInvariant(words[i][0]) + (words[i].Length > 1 ? words[i][1..].ToLowerInvariant() : string.Empty);
            return string.Join(' ', words);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public static bool HasEventOrVenueSignal(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        try
        {
            return OutdoorEventSignalRegex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
