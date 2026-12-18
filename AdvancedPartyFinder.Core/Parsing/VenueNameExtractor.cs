using System.Globalization;
using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Extracts a concise display name for a venue from boxed title glyphs, leading ad text, or URL fallback.
/// </summary>
public static class VenueNameExtractor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex LeadingTagPrefixRegex = new(
        @"^(?:[\[\(][\s/\-+]*(?:(?:18\+|21\+|nsfw|sfw|rp|erp|afk|gamba|dj|open|new|24/7)[\s/\-+]*)+[\]\)]\s*)+",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex SplitTriggersRegex = new(
        @"\s*(?:\||★|☆|♥|♡|☃|•|·|—|--|\bis\s+open\b|\bnow\s+open\b|\blive\s+dj|\b18\+|\b21\+|\bnsfw\b|\bsfw\b|\b\d{1,2}/\d{1,2}\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex GenericPhraseRegex = new(
        @"^(?:now|open|now\s+open|is\s+open|open\s+now|open\s+late|open\s+24\s*/\s*7|tonight|live|new|hiring|come\s+vibe|welcome|free|gamba|gambling|bingo|drts?|prizes?|giveaways?|raffles?|slots?|courts?|courtesans?|live\s+dj'?s?|dj'?s?|for\s+dj'?s?.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex RatingStatusOnlyRegex = new(
        @"^(?:(?:18\+|21\+|\+18|\+21|nsfw|sfw|n/sfw|rp|erp|afk|lgbtq?\+?|lgbq\+?|only|friendly|24\s*/\s*7|est|edt|et|pst|pdt|pt|cst|cdt|ct|mst|mdt|mt|gmt|utc|st|now|open|live|new|tonight)[\s/+&\-]*)+$",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex TrailingRatingSuffixRegex = new(
        @"(?:\s*[-/:]\s*(?:18\+|21\+|\+18|\+21|nsfw|sfw|n/sfw))+$",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex OpenTimePhraseRegex = new(
        @"^(?:open\s+\d|\d+\s*(?:djs?|m\b|k\b|gil\b|dr\b|drts?\b|am\b|pm\b)|\d{1,2}(?::\d{2})?\s*(?:am|pm|a|p)?\s*(?:[-–~]+|\bto\b)\s*\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex StandaloneStopWordRegex = new(
        @"^(?:the|and|for|with|from|this|that|our|your)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ClauseSplitRegex = new(
        @"[|│★☆♥♡☃•·]+",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ApostropheSuffixUpperRegex = new(
        @"(?<=[\p{L}\p{N}])'(S|T|D|M|Ll|Ve|Re)\b",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UrlSchemeStripRegex = new(
        @"^https?://(?:www\.)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex MultiSpaceRegex = new(
        @"\s{2,}",
        RegexOptions.Compiled,
        RegexTimeout);

    public static string Extract(
        NormalizationResult norm,
        IReadOnlyList<string> urls,
        VenueAddress? address,
        string creatorName)
    {
        // 1. Prefer FFXIV boxed/stylized text (bridging inline connectors & decorative separators, skipping generic tags)
        if (TryExtractFromStylizedSegments(norm) is { } stylizedName)
            return stylizedName;

        // 2. Try leading clause before separators / "is open" / "Live DJ" / tags
        var text = StripLeadingTagsAndDecor(norm.NormalizedText);
        var leading = SplitBeforeTrigger(text);
        if (IsUsefulName(leading))
            return CapLength(leading, 42);

        // If the very first clause was just a status/time/tag banner (e.g. "Open 2-6am EST | Bold's Bday!"), try next clauses
        foreach (var rawClause in SafeSplitClauses(text).Take(3))
        {
            var clause = CleanCandidate(StripLeadingTagsAndDecor(rawClause));
            if (IsUsefulName(clause))
                return CapLength(clause, 42);
        }

        // 3. Fallback to website / carrd subdomain (e.g. "starmistbathlounge.carrd.co" -> "starmistbathlounge", "the-florette.com" -> "The Florette")
        foreach (var url in urls)
        {
            var hostName = ExtractNameFromUrl(url);
            if (IsUsefulName(hostName))
                return hostName;
        }

        // 4. Fallback to first 38 chars of cleaned text
        var fallback = CleanCandidate(text);
        if (fallback.Length >= 3)
            return CapLength(fallback, 38);

        // 5. Fallback to location or creator name
        if (address is not null)
            return $"Venue @ {address.DisplayString}";

        return string.IsNullOrWhiteSpace(creatorName) ? "Unnamed Venue" : $"{creatorName}'s Listing";
    }

    private static string? TryExtractFromStylizedSegments(NormalizationResult norm)
    {
        IReadOnlyList<StylizedSegment> segments;
        if (norm.StylizedSegments is { Count: > 0 } rich)
        {
            segments = rich;
        }
        else if (norm.BoxedSegments.Count > 0)
        {
            var wrapped = new StylizedSegment[norm.BoxedSegments.Count];
            for (var k = 0; k < norm.BoxedSegments.Count; k++)
                wrapped[k] = new StylizedSegment(norm.BoxedSegments[k], string.Empty);
            segments = wrapped;
        }
        else
        {
            return null;
        }

        for (var i = 0; i < segments.Count; i++)
        {
            var first = StripTrailingRatingSuffix(CleanCandidate(segments[i].Text));
            if (string.IsNullOrWhiteSpace(first) || IsGenericOrMetaSegment(first))
                continue;

            var combined = new System.Text.StringBuilder(first);
            var j = i + 1;
            while (j < segments.Count)
            {
                if (!IsPureDecorativeGap(segments[j].GapBefore))
                    break;

                var next = StripTrailingRatingSuffix(CleanCandidate(segments[j].Text));
                if (string.IsNullOrWhiteSpace(next) || IsGenericOrMetaSegment(next))
                    break;

                if (combined.Length + 1 + next.Length > 48)
                    break;

                combined.Append(' ').Append(next);
                j++;
            }

            var merged = StripTrailingRatingSuffix(CleanCandidate(combined.ToString()));
            if (!IsUsefulName(merged))
                continue;

            var cased = TitleCaseIfAllCaps(merged);
            return CapLength(cased, 48);
        }

        return null;
    }

    private static string StripLeadingTagsAndDecor(string input)
    {
        string text;
        try
        {
            text = LeadingTagPrefixRegex.Replace(input, string.Empty).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            text = input.Trim();
        }

        return text.TrimStart('-', ':', '|', '★', '☆', '♥', '♡', '☃', '♪', '♫', '•', '·', '~', '✦', '✧', '♦', '◆', '†', ' ');
    }

    private static string SplitBeforeTrigger(string text)
    {
        var leading = text;
        try
        {
            var splitMatch = SplitTriggersRegex.Match(text);
            if (splitMatch.Success && splitMatch.Index > 0)
                leading = text[..splitMatch.Index];
        }
        catch (RegexMatchTimeoutException)
        {
            leading = text;
        }

        return CleanCandidate(leading);
    }

    private static string[] SafeSplitClauses(string text)
    {
        try
        {
            return ClauseSplitRegex.Split(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    private static string CapLength(string s, int maxLen) =>
        s.Length > maxLen ? s[..maxLen].TrimEnd() + "…" : s;

    private static bool IsPureDecorativeGap(string gapBefore)
    {
        if (string.IsNullOrWhiteSpace(gapBefore))
            return false;

        var trimmed = gapBefore.Trim();
        if (trimmed.Length is < 1 or > 6)
            return false;

        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (System.Text.Rune.IsLetterOrDigit(rune))
                return false;

            if (rune.Value is '|' or '│' or '║' or '(' or ')' or '[' or ']' or '{' or '}' or '<' or '>' or ';' or ',' or '/' or '\\')
                return false;
        }

        return true;
    }

    private static string StripTrailingRatingSuffix(string s)
    {
        if (string.IsNullOrEmpty(s))
            return s;

        try
        {
            return TrailingRatingSuffixRegex.Replace(s, string.Empty).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return s;
        }
    }

    private static bool IsGenericOrMetaSegment(string candidate) =>
        SafeIsMatch(GenericPhraseRegex, candidate) ||
        SafeIsMatch(RatingStatusOnlyRegex, candidate) ||
        SafeIsMatch(OpenTimePhraseRegex, candidate);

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

    private static string ExtractNameFromUrl(string url)
    {
        var stripped = UrlSchemeStripRegex.Replace(url, string.Empty);
        var slashIdx = stripped.IndexOf('/');
        var host = slashIdx >= 0 ? stripped[..slashIdx] : stripped;

        // Skip generic hosts like discord.gg or twitch.tv where path is the slug
        if (host.Equals("discord.gg", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("twitch.tv", StringComparison.OrdinalIgnoreCase))
        {
            if (slashIdx >= 0 && slashIdx + 1 < stripped.Length)
                return stripped[(slashIdx + 1)..].Replace('-', ' ').Replace('_', ' ').Trim();
            return string.Empty;
        }

        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return string.Empty;

        var slug = parts[0].Replace('-', ' ').Replace('_', ' ').Trim();
        return slug.Length >= 3 ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(slug) : string.Empty;
    }

    private static string CleanCandidate(string s)
    {
        var trimmed = s.Trim(' ', '-', ':', '|', '★', '☆', '♥', '♡', '☃', '♪', '♫', '•', '·', '!', '?', '/', '\\', ',', '.');
        return MultiSpaceRegex.Replace(trimmed, " ");
    }

    private static bool IsUsefulName(string candidate)
    {
        if (candidate.Length < 3 || candidate.Length > 60)
            return false;

        if (SafeIsMatch(StandaloneStopWordRegex, candidate) || IsGenericOrMetaSegment(candidate))
            return false;

        // Reject pure numbers/punctuation
        var letters = 0;
        foreach (var ch in candidate)
        {
            if (char.IsLetter(ch))
                letters++;
        }

        return letters >= 3;
    }

    private static string TitleCaseIfAllCaps(string s)
    {
        var lowerCount = 0;
        var upperCount = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (char.IsUpper(ch))
            {
                upperCount++;
            }
            else if (char.IsLower(ch))
            {
                var isPossessiveSuffix =
                    i >= 2 &&
                    s[i - 1] == '\'' &&
                    char.IsLetterOrDigit(s[i - 2]) &&
                    ch is 's' or 't' or 'd' or 'm' &&
                    (i + 1 >= s.Length || !char.IsLetterOrDigit(s[i + 1]));

                if (!isPossessiveSuffix)
                    lowerCount++;
            }
        }

        if (upperCount >= 3 && lowerCount == 0 && s.Length >= 4)
        {
            var titled = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());
            try
            {
                return ApostropheSuffixUpperRegex.Replace(
                    titled,
                    m => "'" + m.Groups[1].Value.ToLowerInvariant());
            }
            catch (RegexMatchTimeoutException)
            {
                return titled;
            }
        }

        return s;
    }
}
