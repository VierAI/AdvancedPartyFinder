using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Scans PF listings for built-in and custom venue tags, URLs, schedule hints, and blacklist terms.
/// </summary>
public static class KeywordTagger
{
    private sealed record BuiltInRule(TagDefinition Definition, Regex Pattern, bool CheckRaw = false);

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CustomRegexTimeout = TimeSpan.FromMilliseconds(50);
    private static readonly ConcurrentDictionary<string, Regex?> CustomRegexCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> TimedOutCustomPatterns = new(StringComparer.Ordinal);

    private static readonly HashSet<string> HousingUrlGuardTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "mist", "mists", "goblet", "gob", "shirogane", "shiro", "empyreum", "empy", "lavender", "lb", "lavbed", "lavbeds",
    };

    internal const string UrlPattern =
        @"(?:https?://(?:www\.)?(?:[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?\.)+[a-z]{2,24}(?:/[^\s|•★♥☃,)]*)?)|" +
        @"(?:\bwww\.(?:[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?\.)+[a-z]{2,24}(?:/[^\s|•★♥☃,)]*)?)|" +
        @"(?:\blinktr\.ee(?:/[^\s|•★♥☃,)]*)?)|" +
        @"(?:\b(?:[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?\.)+(?:carrd\.co|crd\.co|com|net|org|gg|tv|io|xyz|gay|lgbt|site|info|moe|ink|app|dev)(?![a-z0-9\-])(?:/[^\s|•★♥☃,)]*)?)";

    private static readonly Regex UrlRegex = new(
        UrlPattern,
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ScheduleRegex = new(
        @"\b(?:\d{1,2}(?::\d{2})?\s*(?:am|pm|a|p)\s*(?:[-–~]+|\bto\b)\s*\d{1,2}(?::\d{2})?\s*(?:am|pm|a|p)?(?:\s*(?:est|edt|et|pst|pdt|pt|cst|cdt|ct|mst|mdt|mt|gmt|utc|st))?|" +
        @"\d{1,2}(?::\d{2})?\s*(?:[-–~]+|\bto\b)\s*\d{1,2}(?::\d{2})?\s*(?:am|pm|a|p)(?:\s*(?:est|edt|et|pst|pdt|pt|cst|cdt|ct|mst|mdt|mt|gmt|utc|st))?|" +
        @"\d{1,2}:\d{2}\s*(?:[-–~]+|\bto\b)\s*\d{1,2}:\d{2}(?:\s*(?:est|edt|et|pst|pdt|pt|cst|cdt|ct|mst|mdt|mt|gmt|utc|st))?|" +
        @"\d{1,2}(?::\d{2})?\s*(?:am|pm)?\s*(?:est|edt|pst|pdt|cst|cdt|mst|mdt|gmt|utc|st))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly BuiltInRule[] BuiltInRules =
    [
        // Ratings & Atmosphere
        Rule("18+", TagCategory.Rating, "18+ mature venue", @"(?<![0-9])18\s*\+|\+\s*18(?![0-9])"),
        Rule("21+", TagCategory.Rating, "21+ mature venue", @"(?<![0-9])21\s*\+|\+\s*21(?![0-9])"),
        Rule("NSFW", TagCategory.Rating, "NSFW content", @"(?<![a-z])n[^a-z0-9\s]?sfw(?![a-z])|\(n\)sfw|\[n\]sfw|\bdegen\b"),
        Rule("SFW", TagCategory.Rating, "SFW venue", @"(?<![a-z])sfw(?![a-z])"),
        Rule("RP", TagCategory.Activity, "Roleplay friendly", @"(?<![a-z0-9])rp(?![a-z])|\broleplay(?:ing)?\b"),
        Rule("ERP", TagCategory.Rating, "ERP friendly", @"\berp\b"),
        Rule("LGBTQ+", TagCategory.Community, "LGBTQ+ friendly", @"\blgbt(?:q(?:ia)?\+?)?\b|\blgbq\+?\b|\bqueer\b"),
        Rule("AFK", TagCategory.Activity, "AFK friendly", @"\bafk\b"),
        Rule("24/7", TagCategory.Community, "Open 24/7", @"\b24\s*/\s*7\b"),

        // Gambling & Prizes
        Rule("Gamba", TagCategory.Gambling, "Gambling / casino games",
            @"\bgamba\b|\bgambl(?:e|ing)\b|\bcasino\b|\bdeath\s*roll(?:s|ing)?\b|\bdrts?\b|\bbingo\b|\b\d+\s*[mk]?\s*dr\b|\bdr\b|\bbj\b|\bblack\s*jack\b|\b50\s*/\s*50\b|\bhi(?:gh)?\s*/\s*lo(?:w)?\b|\broulette\b|\bslots?\b|\bpoker\b|\bdice\b|\bgil\s*games?\b"),
        Rule("Giveaways", TagCategory.Gambling, "Giveaways, raffles, or prizes",
            @"\bgive\s*aways?\b|\braffles?\b|\bprizes?|\bcontest\b|\bgil\s*drop\b"),

        // Music & Performance
        Rule("DJ", TagCategory.Music, "Live DJ / Twitch stream",
            @"(?<![a-z])dj(?:'?s)?\b|\blive\s*dj\b|\btwitch\b|\bmixcloud\b"),
        Rule("Music", TagCategory.Music, "Music, bards, or concerts",
            @"\bmusic\b|\bbards?\b|\bband\b|\bconcert\b|\blive\s*sets?\b|♪|♫", checkRaw: true),
        Rule("Open Stage", TagCategory.Activity, "Open stage / dancers / performers",
            @"\bopen\s*stage\b|\bstripper(?:s)?\b|\bdancer(?:s)?\b|\bperformer(?:s)?\b"),

        // Syncshell / Mod-Sync Friendly
        Rule("Sync", TagCategory.Community, "Syncshell / Wi-Fi / mod-sync friendly", SyncFriendlyPattern),

        // Activities & Services
        Rule("Gpose", TagCategory.Activity, "GPose / photography spots", @"\bgpose\b|\bphoto\s*booth\b"),
        Rule("Courtesans", TagCategory.Activity, "Courtesans / VIP hosts", @"\bcourtesans?\b|\bcourts\b|\bvip\b|\bhosts?\b|\bescorts?\b"),

        // Venue Types
        Rule("Club", TagCategory.VenueType, "Nightclub / rave", @"\b(?:night\s*)?club\b|\brave\b"),
        Rule("Bar", TagCategory.VenueType, "Bar / pub / tavern", @"\bbar\b|\bpub\b|\btavern\b|\bsaloon\b"),
        Rule("Bathhouse", TagCategory.VenueType, "Bathhouse / spa / onsen", @"\bbath\s*house\b|\bonsen\b|\bspa\b|\bhot\s*spring\b"),
        Rule("Lounge", TagCategory.VenueType, "Lounge / chill spot", @"\blounge\b"),
        Rule("Cafe", TagCategory.VenueType, "Cafe / bakery / restaurant / maid cafe", @"\bcafe\b|\bbakery\b|\bmaid\b|\bbistro\b|\brestaurant\b|\btea\s*house\b|\bcoffee\b"),
        Rule("Casino", TagCategory.VenueType, "Casino venue", @"\bcasino\b"),
        Rule("Festival", TagCategory.VenueType, "Festival / market / fair", @"\bfestival\b|\bmarket\b|\bfair\b|\bbazaar\b"),
        Rule("Brothel", TagCategory.VenueType, "Brothel / adult club", @"\bbrothel\b"),
    ];

    public static IReadOnlyList<TagDefinition> BuiltInDefinitions { get; } =
        BuiltInRules.Select(r => r.Definition).ToArray();

    private static BuiltInRule Rule(string name, TagCategory cat, string desc, string pattern, bool checkRaw = false)
        => new(new TagDefinition(name, cat, desc), new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout), checkRaw);

    private static readonly Regex ExplicitSfwLiteralRegex = new(
        @"(?<![a-z])sfw(?![a-z])|\[swf[\]\}]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ExplicitOpenStageLiteralRegex = new(
        @"\bopen\s*stage\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private const string SyncFriendlyPattern =
        @"\bwi[-\s]?fi\b|\bsync\s*shells?\b|(?<!\blip[-\s])(?<!\bin\s)\bsync\b(?!\s+with\b)|\blightless\b|\bsnowcloak\b|\bmare\b|" +
        @"\bmagic\s+(?:is\s+on\b(?!\s+stage\b)|on\b(?!\s+stage\b)|code|key|id\b|shell|sync|friendly|enabled|active|available|up\b|in\s+bio|on\s+carrd|on\s+discord)\b|\bfree\s+magic\b";

    private static readonly Regex ExplicitSyncFriendlyRegex = new(
        SyncFriendlyPattern,
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ExplicitNonNegatedErpRegex = new(
        @"(?<!\bno\s)(?<!\bnot\s)(?<!\banti[-\s])(?<!\bnon[-\s])\berp\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    public static IReadOnlyList<string> MergeEncoderAndCustomTags(
        IReadOnlyList<string> encoderTags,
        string normalizedText,
        IEnumerable<CustomTagRule>? customRules = null)
    {
        var tags = new List<string>(encoderTags.Count + 4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tag in encoderTags)
        {
            if (!string.IsNullOrWhiteSpace(tag) && seen.Add(tag))
                tags.Add(tag);
        }

        if (seen.Contains("DJ") && seen.Add("Music"))
            tags.Add("Music");

        if (!string.IsNullOrWhiteSpace(normalizedText))
        {
            if (!seen.Contains("SFW") && SafeIsMatch(ExplicitSfwLiteralRegex, normalizedText) && seen.Add("SFW"))
                tags.Add("SFW");
            if (!seen.Contains("Open Stage") && SafeIsMatch(ExplicitOpenStageLiteralRegex, normalizedText) && seen.Add("Open Stage"))
                tags.Add("Open Stage");
            if (!seen.Contains("ERP") && SafeIsMatch(ExplicitNonNegatedErpRegex, normalizedText) && seen.Add("ERP"))
                tags.Add("ERP");
            if (!seen.Contains("Sync") && SafeIsMatch(ExplicitSyncFriendlyRegex, normalizedText) && seen.Add("Sync"))
                tags.Add("Sync");
        }

        if (customRules is not null)
        {
            foreach (var custom in customRules)
            {
                if (!custom.Enabled || string.IsNullOrWhiteSpace(custom.TagName) || string.IsNullOrWhiteSpace(custom.KeywordsCsv))
                    continue;

                if (MatchesCustomRule(normalizedText, custom) && seen.Add(custom.TagName.Trim()))
                    tags.Add(custom.TagName.Trim());
            }
        }

        return tags;
    }

    public static IReadOnlyList<string> ExtractTags(
        string normalizedText,
        string rawText,
        IEnumerable<CustomTagRule>? customRules = null)
    {
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in BuiltInRules)
        {
            var matched = SafeIsMatch(rule.Pattern, normalizedText) ||
                          (rule.CheckRaw && SafeIsMatch(rule.Pattern, rawText));
            if (matched && seen.Add(rule.Definition.Name))
                tags.Add(rule.Definition.Name);
        }

        // If DJ is detected, also tag Music for easy searching
        if (seen.Contains("DJ") && seen.Add("Music"))
            tags.Add("Music");

        if (customRules is not null)
        {
            foreach (var custom in customRules)
            {
                if (!custom.Enabled || string.IsNullOrWhiteSpace(custom.TagName) || string.IsNullOrWhiteSpace(custom.KeywordsCsv))
                    continue;

                if (MatchesCustomRule(normalizedText, custom) && seen.Add(custom.TagName.Trim()))
                    tags.Add(custom.TagName.Trim());
            }
        }

        return tags;
    }

    public static IReadOnlyList<string> ExtractUrls(string normalizedText)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return Array.Empty<string>();

        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (Match m in UrlRegex.Matches(normalizedText))
            {
                var value = m.Value.TrimEnd('.', ',', ';', '!', '?', ')', ']');
                if (value.Length < 5)
                    continue;

                if (LooksLikeDotSeparatedHousingAddress(value))
                    continue;

                if (seen.Add(value))
                    urls.Add(value);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Degrade gracefully on pathological input
        }

        return urls;
    }

    public static string? ExtractScheduleHint(string normalizedText)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return null;

        try
        {
            var m = ScheduleRegex.Match(normalizedText);
            return m.Success ? m.Value.Trim() : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public static bool IsBlacklisted(string normalizedText, IEnumerable<string>? blacklistTerms)
    {
        if (blacklistTerms is null || string.IsNullOrWhiteSpace(normalizedText))
            return false;

        foreach (var term in blacklistTerms)
        {
            var trimmed = term.Trim();
            if (trimmed.Length == 0)
                continue;

            if (ContainsWholePhrase(normalizedText, trimmed))
                return true;
        }

        return false;
    }

    public static bool TryValidateCustomRegex(string pattern, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "Pattern is empty.";
            return false;
        }

        if (pattern.Length > 160)
        {
            error = "Pattern exceeds 160 characters.";
            return false;
        }

        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, CustomRegexTimeout);
            return true;
        }
        catch (NotSupportedException)
        {
            try
            {
                _ = new Regex(pattern, RegexOptions.IgnoreCase, CustomRegexTimeout);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool MatchesCustomRule(string text, CustomTagRule rule)
    {
        if (rule.UseRegex)
        {
            if (TimedOutCustomPatterns.ContainsKey(rule.KeywordsCsv))
                return false;

            var compiled = GetOrCompileCustomRegex(rule.KeywordsCsv);
            return compiled is not null && SafeIsMatchCustom(compiled, rule.KeywordsCsv, text);
        }

        var parts = rule.KeywordsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (ContainsWholePhrase(text, part))
                return true;
        }

        return false;
    }

    private static Regex? GetOrCompileCustomRegex(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 160)
            return null;

        if (CustomRegexCache.Count > 256)
        {
            CustomRegexCache.Clear();
            TimedOutCustomPatterns.Clear();
        }

        return CustomRegexCache.GetOrAdd(pattern, static p =>
        {
            try
            {
                return new Regex(p, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, CustomRegexTimeout);
            }
            catch (NotSupportedException)
            {
                try
                {
                    return new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled, CustomRegexTimeout);
                }
                catch
                {
                    return null;
                }
            }
            catch
            {
                return null;
            }
        });
    }

    private static bool SafeIsMatchCustom(Regex regex, string patternKey, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            // Circuit-break pathological user regexes so they don't stall every listing on the UI thread
            TimedOutCustomPatterns.TryAdd(patternKey, 0);
            return false;
        }
    }

    private static bool LooksLikeDotSeparatedHousingAddress(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return false;

        var slashIdx = url.IndexOf('/');
        var host = slashIdx >= 0 ? url[..slashIdx] : url;
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2)
            return false;

        foreach (var label in labels)
        {
            var lower = label.ToLowerInvariant();
            if (HousingUrlGuardTokens.Contains(lower) || LocationParser.IsLavenderSingleToken(lower))
                return true;
        }

        return false;
    }

    private static bool ContainsWholePhrase(string text, string phrase)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(phrase))
            return false;

        var idx = 0;
        while (idx <= text.Length - phrase.Length)
        {
            var found = text.IndexOf(phrase, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
                return false;

            var leftOk = found == 0 || !char.IsLetterOrDigit(text[found - 1]);
            var rightPos = found + phrase.Length;
            var rightOk = rightPos >= text.Length || !char.IsLetterOrDigit(text[rightPos]);
            if (leftOk && rightOk)
                return true;

            idx = found + 1;
        }

        return false;
    }

    private static bool SafeIsMatch(Regex regex, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
