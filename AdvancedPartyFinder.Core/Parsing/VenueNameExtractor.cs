using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Extracts a concise display name for a venue from boxed title glyphs, leading ad text, or URL fallback.
/// </summary>
public static class VenueNameExtractor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex SplitTriggersRegex = new(
        @"\s*(?:\||│|★|☆|♥|♡|☃|•|·|※|—|--|\bis\s+open\b|\bnow\s+open\b|\bis\s+hiring\b|\bnow\s+hiring\b|\bhiring\b|\blive\s+dj|\b18\+|\b21\+|\bnsfw\b|\bsfw\b|\b\d{1,2}/\d{1,2}\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ConversationalPreambleRegex = new(
        @"^(?:welcome\s+to|come\s+(?:hang\s+out|chill|vibe|visit|relax)\s+at|just\s+an?\s+(?:[a-z']+\s+){1,3}at)\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TitleAbbrevSuffixRegex = new(
        @"\b(?:st|mt|dr|mr|mrs|ms|vs|jr|sr)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SpacedDashRegex = new(
        @"\s+[-–—]\s+",
        RegexOptions.Compiled,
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
        @"[|│★☆♥♡☃•·※]+",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex WordTokenSplitRegex = new(
        @"[^a-z0-9+]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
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

    private static readonly HashSet<string> GenericBannerTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "bathhouse", "bath", "house", "lounge", "club", "nightclub", "dance", "hall",
        "bar", "pub", "tavern", "saloon", "cafe", "bakery", "bistro", "casino", "brothel",
        "spa", "onsen", "venue", "spot", "hangout", "hanging",
        "open", "now", "is", "24", "7", "late", "tonight", "live", "djs", "dj",
        "18+", "21+", "+18", "+21", "18", "21", "nsfw", "sfw", "rp", "erp", "afk",
        "lala", "friendly", "only", "and", "or", "for", "all", "welcome", "new", "location",
    };

    private static readonly HashSet<string> TaglineCtaStarters = new(StringComparer.OrdinalIgnoreCase)
    {
        "come", "bring", "join", "swing", "stop", "check", "visit", "open", "now", "live",
        "we", "a", "an", "for", "where", "featuring", "hiring", "looking", "new", "chill", "relax",
    };

    public static string Extract(
        NormalizationResult norm,
        IReadOnlyList<string> urls,
        VenueAddress? address,
        string creatorName)
    {
        // 1. Prefer FFXIV boxed/stylized text (bridging inline connectors & decorative separators, skipping generic tags)
        if (TryExtractFromStylizedSegments(norm) is { } stylizedName)
            return stylizedName;

        // 2. Try leading clause before separators / "is open" / "Live DJ" / tags / sentence breaks
        var text = StripLeadingTagsAndDecor(norm.NormalizedText);
        var leading = SplitBeforeTrigger(text);
        if (IsUsefulName(leading))
            return CapLength(leading, 42);

        // If the very first clause was just a status/time/tag/venue-type banner (e.g. "Bathhouse Open 24/7 | [The Dead Of Night]"), try next clauses
        foreach (var rawClause in SafeSplitClauses(text).Take(4))
        {
            var clause = SplitBeforeTrigger(UnwrapOuterBrackets(StripLeadingTagsAndDecor(rawClause)));
            if (IsUsefulName(clause))
                return CapLength(clause, 42);
        }

        // 3. Fallback to website / carrd subdomain (e.g. "starmistbathlounge.carrd.co" -> "Starmistbathlounge", "the-florette.com" -> "The Florette")
        foreach (var url in urls)
        {
            var hostName = ExtractNameFromUrl(url);
            if (IsUsefulName(hostName))
                return hostName;
        }

        // 4. Fallback to first 38 chars of cleaned text
        var fallback = CleanCandidate(UnwrapOuterBrackets(text));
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

            var combined = new StringBuilder(first);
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

        // Second pass: if the ad's ONLY boxed/stylized title is an explicit >=2-word venue name composed
        // of venue/tag words (e.g. boxed "[AFK CLUB]" or "[RP TAVERN]"), prefer it over surrounding prose
        // as long as it is not pure rating/status/open/time boilerplate.
        for (var i = 0; i < segments.Count; i++)
        {
            var candidate = StripTrailingRatingSuffix(CleanCandidate(segments[i].Text));
            if (candidate.Length < 4 || !candidate.Contains(' '))
                continue;

            if (SafeIsMatch(GenericPhraseRegex, candidate) ||
                SafeIsMatch(RatingStatusOnlyRegex, candidate) ||
                SafeIsMatch(OpenTimePhraseRegex, candidate) ||
                CountLetters(candidate) < 4)
            {
                continue;
            }

            return CapLength(TitleCaseIfAllCaps(candidate), 48);
        }

        return null;
    }

    /// <summary>
    /// Backtracking-free O(N) stripper that interleaves decorative leading symbols with
    /// short closed bracket prefixes ([...], {...}, (...), &lt;...&gt;, 【...】, 「...」) when
    /// at least 3 letters of venue text remain afterward.
    /// </summary>
    private static string StripLeadingTagsAndDecor(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var span = input.AsSpan();

        for (var iter = 0; iter < 10; iter++)
        {
            span = TrimLeadingDecor(span);
            if (span.IsEmpty)
                break;

            if (!TryGetMatchingCloseBracket(span[0], out var closeCh))
                break;

            var maxScan = Math.Min(span.Length, 46);
            var closeIdx = -1;
            for (var k = 1; k < maxScan; k++)
            {
                var c = span[k];
                if (c == span[0])
                    break;
                if (c == closeCh)
                {
                    closeIdx = k;
                    break;
                }
            }

            if (closeIdx < 1)
                break;

            var remainder = TrimLeadingDecor(span[(closeIdx + 1)..]);
            if (CountLetters(remainder) < 3)
                break;

            span = remainder;
        }

        return span.ToString();
    }

    private static ReadOnlySpan<char> TrimLeadingDecor(ReadOnlySpan<char> span)
    {
        var idx = 0;
        while (idx < span.Length && IsDecorativeEdgeChar(span[idx], allowTerminalSentencePunct: false))
            idx++;
        return span[idx..];
    }

    private static string UnwrapOuterBrackets(string s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return string.Empty;

        var trimmed = s.Trim();
        if (trimmed.Length >= 5 &&
            TryGetMatchingCloseBracket(trimmed[0], out var closeCh) &&
            trimmed[^1] == closeCh)
        {
            var inner = trimmed.AsSpan(1, trimmed.Length - 2);
            if (inner.IndexOf(closeCh) < 0)
                return inner.Trim().ToString();
        }

        return trimmed;
    }

    private static bool TryGetMatchingCloseBracket(char open, out char close)
    {
        close = open switch
        {
            '[' => ']',
            '{' => '}',
            '(' => ')',
            '<' => '>',
            '【' => '】',
            '「' => '」',
            '『' => '』',
            '〔' => '〕',
            '〖' => '〗',
            '《' => '》',
            '«' => '»',
            _ => '\0',
        };
        return close != '\0';
    }

    private static string SplitBeforeTrigger(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var working = UnwrapOuterBrackets(text);

        // 1. Strip conversational preambles ("Welcome to X", "Just a lazy afternoon at X", "Come hang out at X")
        try
        {
            var pm = ConversationalPreambleRegex.Match(working);
            if (pm.Success && pm.Length < working.Length)
            {
                var afterPreamble = working[pm.Length..].TrimStart();
                if (CountLetters(afterPreamble) >= 3)
                    working = afterPreamble;
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        // 2. Split on primary symbol / status / rating triggers
        var leading = working;
        try
        {
            var splitMatch = SplitTriggersRegex.Match(working);
            if (splitMatch.Success && splitMatch.Index > 0)
                leading = working[..splitMatch.Index];
        }
        catch (RegexMatchTimeoutException)
        {
            leading = working;
        }

        // 3. Split on sentence boundary (!, ?, ~, or ". " when not a title abbreviation like St./Mt./Dr.)
        leading = CutAtSentenceBoundary(leading);

        // 4. Split "Name - Tagline" on spaced dashes while preserving short "Name - Subtitle" titles
        leading = CutAtTaglineDashIfNeeded(leading);

        return CleanCandidate(UnwrapOuterBrackets(leading));
    }

    private static string CutAtSentenceBoundary(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '!' or '?' or '~')
            {
                var prefix = text[..i];
                if (CountLetters(prefix) >= 3)
                    return prefix;
            }
            else if (ch == '.' && (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1])))
            {
                var prefix = text[..i].TrimEnd();
                if (CountLetters(prefix) >= 3 && !SafeIsMatch(TitleAbbrevSuffixRegex, prefix))
                    return prefix;
            }
        }

        return text;
    }

    private static string CutAtTaglineDashIfNeeded(string text)
    {
        Match m;
        try
        {
            m = SpacedDashRegex.Match(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }

        if (!m.Success || m.Index <= 0)
            return text;

        var left = text[..m.Index].Trim();
        var right = text[(m.Index + m.Length)..].Trim();
        if (CountLetters(left) < 3 || string.IsNullOrEmpty(right))
            return text;

        // Keep short "Name - Subtitle" titles (e.g., "The Cuddle Puddle - HIdeaway", "Ophe'lia - Lounge")
        if (text.Length <= 34)
        {
            var rightWords = right.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (rightWords.Length is >= 1 and <= 3)
            {
                var firstRightWord = rightWords[0].Trim(',', '.', '!', '?', ':', ';');
                var isCtaOrWorld = TaglineCtaStarters.Contains(firstRightWord) ||
                                   LocationParser.IsLavenderSingleToken(firstRightWord.ToLowerInvariant()) ||
                                   WorldCatalog.TryResolveToken(firstRightWord, out _, allowGluedSuffix: false, allowFuzzy: false);
                if (!isCtaOrWorld)
                    return text;
            }
        }

        return left;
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
            if (Rune.IsLetterOrDigit(rune))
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
        SafeIsMatch(OpenTimePhraseRegex, candidate) ||
        IsPureGenericVenueBanner(candidate);

    private static bool IsPureGenericVenueBanner(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return true;

        string[] tokens;
        try
        {
            tokens = WordTokenSplitRegex.Split(candidate);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        var count = 0;
        foreach (var tok in tokens)
        {
            if (string.IsNullOrEmpty(tok))
                continue;

            count++;
            if (!GenericBannerTokens.Contains(tok))
                return false;
        }

        return count > 0;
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
        if (string.IsNullOrEmpty(s))
            return string.Empty;

        var start = 0;
        while (start < s.Length && IsDecorativeEdgeChar(s[start], allowTerminalSentencePunct: true))
            start++;

        var end = s.Length - 1;
        while (end >= start && IsDecorativeEdgeChar(s[end], allowTerminalSentencePunct: true))
            end--;

        if (start > end)
            return string.Empty;

        return MultiSpaceRegex.Replace(s[start..(end + 1)], " ");
    }

    private static bool IsDecorativeEdgeChar(char ch, bool allowTerminalSentencePunct)
    {
        if (char.IsWhiteSpace(ch))
            return true;

        if (ch is '-' or ':' or '|' or '│' or '★' or '☆' or '♥' or '♡' or '☃' or '♪' or '♫' or '•' or '·' or '~' or '✦' or '✧' or '♦' or '◆' or '†' or '‡' or '※')
            return true;

        if (allowTerminalSentencePunct && ch is '!' or '?' or '/' or '\\' or ',' or '.')
            return true;

        if (!allowTerminalSentencePunct && ch is '\'')
            return true;

        var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
        return cat is UnicodeCategory.OtherSymbol or UnicodeCategory.ModifierSymbol;
    }

    private static int CountLetters(ReadOnlySpan<char> span)
    {
        var letters = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if (char.IsLetter(span[i]))
                letters++;
        }

        return letters;
    }

    private static bool IsUsefulName(string candidate)
    {
        if (candidate.Length < 3 || candidate.Length > 60)
            return false;

        if (SafeIsMatch(StandaloneStopWordRegex, candidate) || IsGenericOrMetaSegment(candidate))
            return false;

        return CountLetters(candidate) >= 3;
    }

    private static readonly HashSet<string> PreservedUpperAcronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        "AFK", "RP", "ERP", "DJ", "DJS", "VIP", "SFW", "NSFW",
        "LGBT", "LGBTQ", "LGBTQ+", "LGBTQIA", "LGBTQIA+",
        "FFXIV", "XIV", "FC", "WFH", "HQ", "OTB", "DR", "DRT", "BJ",
        "NA", "EU", "JP", "OCE", "II", "III", "IV", "VI", "VII", "VIII", "IX",
    };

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
                titled = ApostropheSuffixUpperRegex.Replace(
                    titled,
                    m => "'" + m.Groups[1].Value.ToLowerInvariant());
            }
            catch (RegexMatchTimeoutException)
            {
            }

            // Preserve intentional acronyms (e.g. "AFK CLUB" -> "AFK Club", "VIP LOUNGE" -> "VIP Lounge")
            var parts = titled.Split(' ');
            var changed = false;
            for (var i = 0; i < parts.Length; i++)
            {
                var core = parts[i].Trim(',', '.', '!', '?', ':', ';', '-', '(', ')', '[', ']');
                if (core.Length >= 2 && PreservedUpperAcronyms.Contains(core))
                {
                    parts[i] = parts[i].Replace(core, core.ToUpperInvariant(), StringComparison.Ordinal);
                    changed = true;
                }
            }

            return changed ? string.Join(' ', parts) : titled;
        }

        return s;
    }
}
