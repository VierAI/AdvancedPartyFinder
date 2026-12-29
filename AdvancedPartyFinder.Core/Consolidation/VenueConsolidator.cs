using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Ml;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Core.Consolidation;

/// <summary>
/// Thread-local / UI-thread cache avoiding redundant normalization and regex parsing for unchanged PF listings.
/// </summary>
public sealed class ParsedListingCache
{
    private sealed record Entry(
        string RawDescription,
        string CurrentWorld,
        string HomeWorld,
        string CustomKey,
        string PreferredRegion,
        bool UsedEncoder,
        ParsedListing Parsed);

    private readonly Dictionary<ulong, Entry> cache = new();

    public void Clear() => cache.Clear();

    public ParsedListing GetOrParse(
        RawPfListing raw,
        string customKey,
        string preferredRegion,
        bool encoderAvailable,
        Func<RawPfListing, ParsedListing> parser)
    {
        if (cache.TryGetValue(raw.ListingId, out var entry) &&
            string.Equals(entry.RawDescription, raw.RawDescription, StringComparison.Ordinal) &&
            string.Equals(entry.CurrentWorld, raw.CurrentWorld, StringComparison.Ordinal) &&
            string.Equals(entry.HomeWorld, raw.HomeWorld, StringComparison.Ordinal) &&
            string.Equals(entry.CustomKey, customKey, StringComparison.Ordinal) &&
            string.Equals(entry.PreferredRegion, preferredRegion, StringComparison.Ordinal) &&
            (entry.UsedEncoder || !encoderAvailable))
        {
            if (ReferenceEquals(entry.Parsed.Raw, raw))
                return entry.Parsed;

            var refreshed = entry.Parsed with { Raw = raw };
            cache[raw.ListingId] = entry with { Parsed = refreshed };
            return refreshed;
        }

        var parsed = parser(raw);
        cache[raw.ListingId] = new Entry(
            raw.RawDescription,
            raw.CurrentWorld,
            raw.HomeWorld,
            customKey,
            preferredRegion,
            parsed.UsedEncoder,
            parsed);
        return parsed;
    }

    public void PruneExcept(HashSet<ulong> activeIds)
    {
        if (cache.Count <= activeIds.Count + 64)
            return;

        foreach (var id in cache.Keys.Where(id => !activeIds.Contains(id)).ToList())
            cache.Remove(id);
    }
}

/// <summary>
/// Parses raw PF listings, consolidates duplicate ads from multiple shouters into unified venues,
/// and applies search/tag/location filtering and sorting.
/// </summary>
public static class VenueConsolidator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex TokenSplitRegex = new(
        @"[^a-z0-9]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex NonAlnumStripRegex = new(
        @"[^a-z0-9]+",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ExplicitNonVenueLfgRegex = new(
        @"^\s*(?:[\[\(\{][^\]\)\}]{1,32}[\]\)\}]\s*)*(?:lf|lfg|lfm)\b|" +
        @"\b(?:lf|looking\s+for)\s+(?:an?\s+)?(?:active\s+|casual\s+|chill\s+|new\s+|steady\s+)?(?:18\+\s+|21\+\s+)?(?:fc|free\s+company|static|raid\s+group|friends?|rp\s+partner)\b|" +
        @"\b(?:gamba\s+dealer|dealer|dj|bartender|dancer|host|courtesan|photographer|gposer?|bard|security|bouncer)\b[^|.\n]{0,36}\b(?:lf|looking\s+for)\s+(?:steady\s+|venue\s+|club\s+|shift\s+)*(?:work|shifts?|venues?|bookings?|gigs?|employment|hire)\b|" +
        @"\b(?:lf|looking\s+for)\s+(?:steady\s+)?(?:venue\s+work|dj\s+work|dealer\s+work|bartend(?:er|ing)\s+work|shifts?|bookings?|gigs?)\b|" +
        @"\b(?:freelance|available)\s+(?:gamba\s+dealer|dealer|dj|bartender|dancer|courtesan|photographer|bard)\s+for\s+hire\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex HiringOnlyRecruitmentRegex = new(
        KeywordTagger.HiringPattern,
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ExplicitOpenNowPhraseRegex = new(
        @"\b(?:open\s+now|now\s+open|doors?\s+open|grand\s+opening|soft\s+opening)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    public static ParsedListing ParseListing(
        RawPfListing raw,
        IEnumerable<CustomTagRule>? customRules = null,
        string? preferredRegion = null,
        IEncoderPredictionProvider? encoderProvider = null)
    {
        var norm = TextNormalizer.Normalize(raw.RawDescription);
        var fallbackWorld = !string.IsNullOrWhiteSpace(raw.CurrentWorld) ? raw.CurrentWorld : raw.HomeWorld;
        var pred = encoderProvider is { IsEnabledAndReady: true }
            ? encoderProvider.TryGetOrEnqueue(norm.NormalizedText)
            : null;

        if (pred is not null)
            return BuildEncoderBackedParsedListing(raw, norm, fallbackWorld, preferredRegion, customRules, pred);

        var address = LocationParser.Parse(norm.NormalizedText, fallbackWorld, preferredRegion);
        var tags = KeywordTagger.ExtractTags(norm.NormalizedText, raw.RawDescription, customRules);
        var urls = KeywordTagger.ExtractUrls(norm.NormalizedText);
        var parsedSchedule = ScheduleParser.Parse(norm.NormalizedText);
        var scheduleHint = parsedSchedule?.RawText ?? KeywordTagger.ExtractScheduleHint(norm.NormalizedText);
        var name = VenueNameExtractor.Extract(norm, urls, address, raw.CreatorName);
        var flavor = FlavorDescriptionExtractor.ExtractGenerousResidual(
            norm.NormalizedText,
            name,
            bioSpans: null,
            urls,
            scheduleHint);

        return new ParsedListing
        {
            Raw = raw,
            NormalizedDescription = norm.NormalizedText,
            ExtractedName = name,
            FlavorDescription = flavor,
            Address = address,
            Tags = tags,
            Urls = urls,
            ScheduleHint = scheduleHint,
            Schedule = parsedSchedule,
            HasBoxedText = norm.HadStylizedOrBoxedText,
            EncoderIsVenue = null,
            UsedEncoder = false,
        };
    }

    private static ParsedListing BuildEncoderBackedParsedListing(
        RawPfListing raw,
        NormalizationResult norm,
        string fallbackWorld,
        string? preferredRegion,
        IEnumerable<CustomTagRule>? customRules,
        EncoderModelPrediction pred)
    {
        var bioAddress = BioSpanAddressResolver.Resolve(pred.Spans, norm.NormalizedText, fallbackWorld, preferredRegion);
        var regexAddress = LocationParser.Parse(norm.NormalizedText, fallbackWorld, preferredRegion);
        VenueAddress? address;
        if (bioAddress is { IsNavigable: true, WorldWasInferred: false })
            address = bioAddress;
        else if (regexAddress is { IsNavigable: true, WorldWasInferred: false })
            address = regexAddress;
        else
            address = bioAddress is { IsNavigable: true } ? bioAddress : (regexAddress ?? bioAddress);

        var tags = KeywordTagger.MergeEncoderAndCustomTags(pred.Tags, norm.NormalizedText, customRules);

        var urls = KeywordTagger.ExtractUrls(norm.NormalizedText).ToList();
        var seenUrls = new HashSet<string>(urls, StringComparer.OrdinalIgnoreCase);
        foreach (var sp in pred.Spans)
        {
            if (sp.Label == "URL" && sp.Text.Contains('.') && !sp.Text.Contains(' ') && seenUrls.Add(sp.Text.Trim()))
                urls.Add(sp.Text.Trim());
        }

        var parsedSchedule = ScheduleParser.Parse(norm.NormalizedText);
        string? bioTimeHint = null;
        if (parsedSchedule is null)
        {
            var timeParts = pred.Spans
                .Where(s => s.Label == "TIME" && !string.IsNullOrWhiteSpace(s.Text))
                .Select(s => s.Text.Trim())
                .ToList();
            if (timeParts.Count > 0)
                bioTimeHint = string.Join(" ", timeParts);
        }

        var scheduleHint = parsedSchedule?.RawText ?? bioTimeHint ?? KeywordTagger.ExtractScheduleHint(norm.NormalizedText);

        var bioName = ExtractBestBioName(pred.Spans, norm.NormalizedText, norm);
        var name = !string.IsNullOrWhiteSpace(bioName)
            ? bioName
            : VenueNameExtractor.Extract(norm, urls, address, raw.CreatorName);

        var flavor = FlavorDescriptionExtractor.ExtractForEncoderListing(
            norm.NormalizedText,
            name,
            pred,
            urls,
            scheduleHint);

        return new ParsedListing
        {
            Raw = raw,
            NormalizedDescription = norm.NormalizedText,
            ExtractedName = name,
            FlavorDescription = flavor,
            Address = address,
            Tags = tags,
            Urls = urls,
            ScheduleHint = scheduleHint,
            Schedule = parsedSchedule,
            HasBoxedText = norm.HadStylizedOrBoxedText,
            EncoderIsVenue = pred.IsVenue,
            UsedEncoder = true,
        };
    }

    private static string? ExtractBestBioName(
        IReadOnlyList<DecodedSpan> spans,
        string normalizedText,
        NormalizationResult norm)
    {
        const string trimChars = " \t|-–—•·★☆♥♡☀♦♣[](){}\u300C\u300D\u3010\u3011=<>♪♫\"'";

        var firstIdx = -1;
        for (var i = 0; i < spans.Count; i++)
        {
            if (spans[i].Label != "NAME")
                continue;

            var candidate = spans[i].Text.Trim(trimChars.ToCharArray());
            if (candidate.Length >= 2)
            {
                firstIdx = i;
                break;
            }
        }

        if (firstIdx < 0)
            return null;

        var nameStart = spans[firstIdx].Start;
        var nameEnd = spans[firstIdx].End;

        // 1. Merge consecutive NAME spans separated only by whitespace or inline title connectors
        for (var i = firstIdx + 1; i < spans.Count; i++)
        {
            if (spans[i].Label != "NAME")
                break;

            var gapStart = nameEnd;
            var gapEnd = spans[i].Start;
            if (gapEnd < gapStart || gapEnd - gapStart > 4)
                break;

            var gapOk = true;
            for (var p = gapStart; p < gapEnd; p++)
            {
                var ch = normalizedText[p];
                if (!char.IsWhiteSpace(ch) && ch is not ('&' or '-' or '/' or '\'' or '+' or '.'))
                {
                    gapOk = false;
                    break;
                }
            }

            if (!gapOk)
                break;

            nameEnd = spans[i].End;
        }

        // 2. If the NAME span sits inside a symmetric decorative marquee (e.g. ★DIV IDE★, 「The Black Diamond」),
        // expand to the full framed title when no location/time/URL span overlaps the frame.
        if (TryExpandToEnclosingMarquee(normalizedText, spans, nameStart, nameEnd, out var mStart, out var mEnd))
        {
            nameStart = mStart;
            nameEnd = mEnd;
        }

        // 2b. If the encoder only tagged the tail proper noun of an "X of Y" title (e.g. "Book Wyrms of Eorzea" -> "Eorzea"),
        // expand leftward across "of" + preceding TitleCase words when no non-NAME/DESC span overlaps.
        if (TryExpandLeftwardOfPhrase(normalizedText, spans, nameStart, nameEnd, out var expandedStart))
            nameStart = expandedStart;

        var cleaned = normalizedText[nameStart..nameEnd].Trim(trimChars.ToCharArray());
        if (cleaned.Length < 2)
            return null;

        // Capitalize leading lowercase "the " on multi-word capitalized venue names (e.g. "the Dewbell Cafe" -> "The Dewbell Cafe")
        if (cleaned.Length > 5 &&
            cleaned.StartsWith("the ", StringComparison.Ordinal) &&
            char.IsUpper(cleaned[4]))
        {
            cleaned = "The " + cleaned[4..];
        }

        // 3. Preserve complete standalone boxed title if the encoder truncated a boxed phrase (e.g. boxed "DIV IDE" -> "DIV"),
        // OR snap back to the boxed title if the encoder overshot mid-phrase into non-boxed theme text (e.g. "[ELUDED ECSTASY] Best Glams 2026" -> "ELUDED ECSTASY").
        var stoppedMidPhrase = DidBioNameStopMidPhrase(normalizedText, nameEnd);
        if (norm.BoxedSegments.Count > 0)
        {
            foreach (var boxed in norm.BoxedSegments)
            {
                if (boxed.Length > 42)
                    continue;

                if (boxed.Length > cleaned.Length &&
                    (boxed.StartsWith(cleaned + " ", StringComparison.OrdinalIgnoreCase) ||
                     boxed.EndsWith(" " + cleaned, StringComparison.OrdinalIgnoreCase)))
                {
                    var boxedIdx = normalizedText.IndexOf(boxed, StringComparison.OrdinalIgnoreCase);
                    if (boxedIdx >= 0 && !HasNonNameDescSpanOverlap(spans, boxedIdx, boxedIdx + boxed.Length))
                        return boxed;
                }

                if (stoppedMidPhrase &&
                    boxed.Length >= 4 &&
                    boxed.Length < cleaned.Length &&
                    cleaned.StartsWith(boxed + " ", StringComparison.OrdinalIgnoreCase) &&
                    IsMeaningfulTitlePrefix(boxed))
                {
                    return boxed;
                }
            }
        }

        // 4. Plain ALL-CAPS -> Mixed-Case mid-phrase overshoot snap (e.g. "ELUDED ECSTASY Best" before " Glams 2026")
        if (stoppedMidPhrase && TrySnapAllCapsPrefixBeforeMixedTail(cleaned, out var allCapsPrefix))
            return allCapsPrefix;

        return cleaned;
    }

    private static bool DidBioNameStopMidPhrase(string text, int nameEnd)
    {
        var pos = nameEnd;
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
        {
            if (text[pos] is '\r' or '\n')
                return false;
            pos++;
        }

        if (pos >= text.Length || !char.IsLetterOrDigit(text[pos]))
            return false;

        var tail = text[pos..];
        if (tail.StartsWith("is open", StringComparison.OrdinalIgnoreCase) ||
            tail.StartsWith("now open", StringComparison.OrdinalIgnoreCase) ||
            tail.StartsWith("open now", StringComparison.OrdinalIgnoreCase) ||
            tail.StartsWith("is hiring", StringComparison.OrdinalIgnoreCase) ||
            tail.StartsWith("now hiring", StringComparison.OrdinalIgnoreCase) ||
            tail.StartsWith("hiring ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool IsMeaningfulTitlePrefix(string prefix)
    {
        var letters = 0;
        foreach (var ch in prefix)
        {
            if (char.IsLetter(ch))
                letters++;
        }

        if (letters < 4)
            return false;

        var trimmed = prefix.Trim();
        return !trimmed.Equals("CLUB", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.Equals("OPEN", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.Equals("LIVE", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.Equals("NEW", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.Equals("VENUE", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.Equals("CAFE", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.Equals("LOUNGE", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.Equals("BATHHOUSE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySnapAllCapsPrefixBeforeMixedTail(string cleaned, out string prefix)
    {
        prefix = string.Empty;
        var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
            return false;

        var splitIdx = -1;
        for (var i = 0; i < words.Length; i++)
        {
            var hasUpper = false;
            var hasLower = false;
            foreach (var ch in words[i])
            {
                if (char.IsUpper(ch)) hasUpper = true;
                else if (char.IsLower(ch)) hasLower = true;
            }

            if (hasLower)
            {
                splitIdx = i;
                break;
            }

            if (!hasUpper && !words[i].All(c => char.IsDigit(c) || !char.IsLetter(c)))
                return false;
        }

        if (splitIdx <= 0 || words.Length - splitIdx > 2)
            return false;

        var candidate = string.Join(' ', words.Take(splitIdx));
        if (!IsMeaningfulTitlePrefix(candidate))
            return false;

        prefix = candidate;
        return true;
    }

    private static bool TryExpandToEnclosingMarquee(
        string text,
        IReadOnlyList<DecodedSpan> spans,
        int nameStart,
        int nameEnd,
        out int expandedStart,
        out int expandedEnd)
    {
        expandedStart = nameStart;
        expandedEnd = nameEnd;

        if (string.IsNullOrEmpty(text) || nameStart <= 0 || nameEnd > text.Length)
            return false;

        // Scan left up to 20 chars without crossing '|' or newline to find an opening marquee delimiter
        var scanLimit = Math.Max(0, nameStart - 20);
        var openIdx = -1;
        var closeDelim = '\0';

        for (var i = nameStart - 1; i >= scanLimit; i--)
        {
            var ch = text[i];
            if (ch is '|' or '│' or '\r' or '\n')
                break;

            if (TryGetMarqueeCloseChar(ch, out var close))
            {
                openIdx = i;
                closeDelim = close;
                break;
            }
        }

        if (openIdx < 0)
            return false;

        var maxClose = Math.Min(text.Length - 1, openIdx + 44);
        var closeIdx = -1;
        for (var i = Math.Max(nameEnd, openIdx + 2); i <= maxClose; i++)
        {
            var ch = text[i];
            if (ch is '|' or '│' or '\r' or '\n')
                break;

            if (ch == closeDelim)
            {
                closeIdx = i;
                break;
            }
        }

        if (closeIdx <= nameEnd && openIdx >= nameStart - 1)
            return false;
        if (closeIdx < nameEnd)
            return false;

        var innerStart = openIdx + 1;
        var innerEnd = closeIdx;
        if (HasNonNameDescSpanOverlap(spans, innerStart, innerEnd))
            return false;

        var inner = text[innerStart..innerEnd].Trim();
        if (inner.Length < 3 || inner.Length > 42)
            return false;

        var wordCount = inner.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount > 6)
            return false;

        expandedStart = innerStart;
        expandedEnd = innerEnd;
        return true;
    }

    private static bool TryGetMarqueeCloseChar(char open, out char close)
    {
        close = open switch
        {
            '★' => '★',
            '☆' => '☆',
            '♥' => '♥',
            '♡' => '♡',
            '☀' => '☀',
            '♦' => '♦',
            '♣' => '♣',
            '♪' => '♪',
            '=' => '=',
            '「' => '」',
            '『' => '』',
            '【' => '】',
            '《' => '》',
            _ => '\0',
        };
        return close != '\0';
    }

    private static bool HasNonNameDescSpanOverlap(IReadOnlyList<DecodedSpan> spans, int start, int end)
    {
        foreach (var sp in spans)
        {
            if (sp.Label is "NAME" or "DESC")
                continue;

            if (sp.Start < end && sp.End > start)
                return true;
        }

        return false;
    }

    private static bool TryExpandLeftwardOfPhrase(
        string text,
        IReadOnlyList<DecodedSpan> spans,
        int nameStart,
        int nameEnd,
        out int expandedStart)
    {
        expandedStart = nameStart;
        if (nameStart < 5 || nameEnd <= nameStart)
            return false;

        // Check if text immediately before nameStart ends with " of " (case-insensitive)
        var before = text[..nameStart];
        var trimmedBefore = before.TrimEnd();
        if (!trimmedBefore.EndsWith(" of", StringComparison.OrdinalIgnoreCase) &&
            !trimmedBefore.EndsWith(" of the", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var connLen = trimmedBefore.EndsWith(" of the", StringComparison.OrdinalIgnoreCase) ? 7 : 3;
        var prefixEnd = trimmedBefore.Length - connLen;
        while (prefixEnd > 0 && char.IsWhiteSpace(text[prefixEnd - 1]))
            prefixEnd--;

        // Walk backward across 1..3 consecutive TitleCase words (e.g. "Book Wyrms") stopping at punctuation/sentence breaks
        var cursor = prefixEnd;
        var wordsAdded = 0;
        var bestStart = nameStart;
        while (cursor > 0 && wordsAdded < 3)
        {
            var wordEnd = cursor;
            while (cursor > 0 && (char.IsLetterOrDigit(text[cursor - 1]) || text[cursor - 1] is '\'' or '-'))
                cursor--;

            var wordLen = wordEnd - cursor;
            if (wordLen < 2 || !char.IsUpper(text[cursor]))
                break;

            var word = text[cursor..wordEnd];
            if (word.Equals("The", StringComparison.OrdinalIgnoreCase) && wordsAdded == 0)
                break;

            bestStart = cursor;
            wordsAdded++;

            if (cursor == 0 || !char.IsWhiteSpace(text[cursor - 1]))
                break;

            while (cursor > 0 && char.IsWhiteSpace(text[cursor - 1]))
                cursor--;

            // Stop at sentence boundary (e.g. "? ", "! ", ". ", "| ")
            if (cursor > 0 && text[cursor - 1] is '?' or '!' or '.' or '|' or ']' or ')' or ':' or ';')
                break;
        }

        if (wordsAdded == 0 || (nameEnd - bestStart) > 48)
            return false;

        if (HasNonNameDescSpanOverlap(spans, bestStart, nameStart))
            return false;

        expandedStart = bestStart;
        return true;
    }

    public static IReadOnlyList<ConsolidatedVenue> Consolidate(
        IEnumerable<RawPfListing> rawListings,
        IEnumerable<CustomTagRule>? customRules = null,
        IEnumerable<string>? blacklistTerms = null,
        string? preferredRegion = null,
        IEncoderPredictionProvider? encoderProvider = null)
    {
        var parsed = new List<ParsedListing>();
        foreach (var raw in rawListings)
        {
            var item = ParseListing(raw, customRules, preferredRegion, encoderProvider);
            if (KeywordTagger.IsBlacklisted(item.NormalizedDescription, blacklistTerms))
                continue;
            parsed.Add(item);
        }

        return ConsolidateParsed(parsed);
    }

    public static IReadOnlyList<ConsolidatedVenue> ConsolidateCached(
        IEnumerable<RawPfListing> rawListings,
        ParsedListingCache cache,
        IEnumerable<CustomTagRule>? customRules = null,
        IEnumerable<string>? blacklistTerms = null,
        string? preferredRegion = null,
        IEncoderPredictionProvider? encoderProvider = null)
    {
        var customKey = BuildCustomRulesKey(customRules);
        var normRegion = preferredRegion?.Trim() ?? string.Empty;
        var encoderReady = encoderProvider is { IsEnabledAndReady: true };
        var activeIds = new HashSet<ulong>();
        var parsed = new List<ParsedListing>();

        foreach (var raw in rawListings)
        {
            activeIds.Add(raw.ListingId);
            var item = cache.GetOrParse(
                raw,
                customKey,
                normRegion,
                encoderReady,
                r => ParseListing(r, customRules, preferredRegion, encoderProvider));

            if (KeywordTagger.IsBlacklisted(item.NormalizedDescription, blacklistTerms))
                continue;

            parsed.Add(item);
        }

        cache.PruneExcept(activeIds);
        return ConsolidateParsed(parsed);
    }

    private static IReadOnlyList<ConsolidatedVenue> ConsolidateParsed(List<ParsedListing> parsed)
    {
        var n = parsed.Count;
        if (n == 0)
            return Array.Empty<ConsolidatedVenue>();

        // Disjoint-set (Union-Find) prevents order-dependent splits when ads arrive out of order
        var parent = new int[n];
        var compAddresses = new HashSet<string>?[n];
        var compTokens = new HashSet<string>[n];

        for (var i = 0; i < n; i++)
        {
            parent[i] = i;
            compTokens[i] = TokenizeForSimilarity(parsed[i].NormalizedDescription);
            if (parsed[i].Address is { IsNavigable: true } addr)
                compAddresses[i] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { addr.CanonicalKey };
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        bool ComponentsHaveConflictingAddresses(int rootA, int rootB)
        {
            var addrsA = compAddresses[rootA];
            var addrsB = compAddresses[rootB];
            if (addrsA is null || addrsB is null || addrsA.Count == 0 || addrsB.Count == 0)
                return false;

            return !addrsA.Overlaps(addrsB);
        }

        bool TryUnion(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra == rb)
                return false;

            if (ComponentsHaveConflictingAddresses(ra, rb))
                return false;

            parent[rb] = ra;

            if (compAddresses[rb] is { Count: > 0 } addrsB)
            {
                compAddresses[ra] ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                compAddresses[ra]!.UnionWith(addrsB);
                compAddresses[rb] = null;
            }

            if (compTokens[rb].Count > 0)
            {
                compTokens[ra].UnionWith(compTokens[rb]);
                compTokens[rb] = [];
            }

            return true;
        }

        // 1. Primary key: exact canonical housing address
        var addressIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < n; i++)
        {
            if (parsed[i].Address is not { IsNavigable: true } addr)
                continue;

            if (addressIndex.TryGetValue(addr.CanonicalKey, out var first))
                TryUnion(first, i);
            else
                addressIndex[addr.CanonicalKey] = i;
        }

        // 2. Secondary key: shared venue URL (carrd.co / custom website / discord invite with path slug)
        var urlBuckets = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < n; i++)
        {
            foreach (var url in parsed[i].Urls)
            {
                var normUrl = NormalizeUrlKey(url);
                if (!IsConsolidatableUrl(normUrl))
                    continue;

                if (!urlBuckets.TryGetValue(normUrl, out var bucket))
                {
                    urlBuckets[normUrl] = [i];
                    continue;
                }

                foreach (var peer in bucket)
                {
                    if (TryUnion(peer, i))
                        break;
                }

                bucket.Add(i);
            }
        }

        // 3. Tertiary key: normalized venue name + world (when specific enough and non-conflicting address)
        var nameWorldBuckets = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < n; i++)
        {
            var nameKey = BuildNameWorldKey(parsed[i]);
            if (nameKey is null)
                continue;

            if (!nameWorldBuckets.TryGetValue(nameKey, out var bucket))
            {
                nameWorldBuckets[nameKey] = [i];
                continue;
            }

            foreach (var peer in bucket)
            {
                if (TryUnion(peer, i))
                    break;
            }

            bucket.Add(i);
        }

        // 4. Quaternary fallback: high text token Jaccard similarity (>= 0.72) across remaining components
        var richRoots = new List<int>();
        for (var i = 0; i < n; i++)
        {
            if (parent[i] == i && compTokens[i].Count >= 5)
                richRoots.Add(i);
        }

        for (var aIdx = 0; aIdx < richRoots.Count; aIdx++)
        {
            var ra = Find(richRoots[aIdx]);
            if (compTokens[ra].Count < 5)
                continue;

            var bestRoot = -1;
            var bestSim = 0.0;

            for (var bIdx = aIdx + 1; bIdx < richRoots.Count; bIdx++)
            {
                var rb = Find(richRoots[bIdx]);
                if (rb == ra || compTokens[rb].Count < 5)
                    continue;

                if (ComponentsHaveConflictingAddresses(ra, rb))
                    continue;

                var sim = Jaccard(compTokens[ra], compTokens[rb]);
                if (sim >= 0.72 && sim > bestSim)
                {
                    bestSim = sim;
                    bestRoot = rb;
                }
            }

            if (bestRoot >= 0)
                TryUnion(ra, bestRoot);
        }

        // Collect components in stable order
        var componentOrder = new List<int>();
        var componentGroups = new Dictionary<int, List<ParsedListing>>();

        for (var i = 0; i < n; i++)
        {
            var root = Find(i);
            if (!componentGroups.TryGetValue(root, out var list))
            {
                list = [];
                componentGroups[root] = list;
                componentOrder.Add(root);
            }

            list.Add(parsed[i]);
        }

        var result = new List<ConsolidatedVenue>(componentOrder.Count);
        foreach (var root in componentOrder)
            result.Add(BuildConsolidatedVenue(componentGroups[root]));

        return result;
    }

    /// <summary>
    /// Enriches live in-game PF venues with external web directory metadata (websites, Discord invites,
    /// Sync/Mare codes, tags) and optionally appends non-PF web venues according to <paramref name="mode"/>.
    /// </summary>
    public static IReadOnlyList<ConsolidatedVenue> MergeWithWebDirectory(
        IReadOnlyList<ConsolidatedVenue> pfVenues,
        IReadOnlyList<WebVenueRecord> webRecords,
        WebVenueDisplayMode mode,
        DateTimeOffset? utcNow = null)
    {
        if (webRecords.Count == 0)
            return pfVenues;

        var now = utcNow ?? DateTimeOffset.UtcNow;
        var byAddress = new Dictionary<string, List<WebVenueRecord>>(StringComparer.OrdinalIgnoreCase);
        var byHost = new Dictionary<string, List<WebVenueRecord>>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in webRecords)
        {
            if (rec.Address is { IsNavigable: true } addr)
            {
                if (!byAddress.TryGetValue(addr.CanonicalKey, out var list))
                {
                    list = [];
                    byAddress[addr.CanonicalKey] = list;
                }

                list.Add(rec);
            }

            foreach (var url in rec.Urls)
            {
                var hostKey = ExtractCustomWebsiteHost(url);
                if (hostKey is null)
                    continue;

                if (!byHost.TryGetValue(hostKey, out var hList))
                {
                    hList = [];
                    byHost[hostKey] = hList;
                }

                hList.Add(rec);
            }
        }

        var matchedRecordIds = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<ConsolidatedVenue>(pfVenues.Count + 32);

        foreach (var venue in pfVenues)
        {
            List<WebVenueRecord>? matches = null;
            if (venue.Address is { IsNavigable: true } addr && byAddress.TryGetValue(addr.CanonicalKey, out var addrMatches))
            {
                matches = addrMatches;
            }
            else
            {
                foreach (var url in venue.Urls)
                {
                    var hostKey = ExtractCustomWebsiteHost(url);
                    if (hostKey is not null && byHost.TryGetValue(hostKey, out var hostMatches))
                    {
                        matches = hostMatches;
                        break;
                    }
                }
            }

            if (matches is null || matches.Count == 0)
            {
                merged.Add(venue);
                continue;
            }

            var extraUrls = new List<string>(venue.Urls);
            var seenUrls = new HashSet<string>(venue.Urls, StringComparer.OrdinalIgnoreCase);
            var extraTags = new List<string>(venue.Tags);
            var seenTags = new HashSet<string>(venue.Tags, StringComparer.OrdinalIgnoreCase);
            var sources = new List<string>(2);
            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? bannerUrl = venue.WebBannerUrl;
            var mergedShells = new List<VenueSyncShell>(venue.SyncShells);
            DateTimeOffset? lastMod = venue.WebLastModifiedUtc;
            var flavor = venue.FlavorDescription;

            foreach (var rec in matches)
            {
                matchedRecordIds.Add($"{rec.Source}:{rec.SourceId}");
                if (seenSources.Add(rec.Source))
                    sources.Add(rec.Source);

                foreach (var u in rec.Urls)
                {
                    if (seenUrls.Add(u))
                        extraUrls.Add(u);
                }

                foreach (var t in rec.Tags)
                {
                    if (seenTags.Add(t))
                        extraTags.Add(t);
                }

                if (string.IsNullOrEmpty(bannerUrl) && !string.IsNullOrWhiteSpace(rec.BannerUrl))
                    bannerUrl = rec.BannerUrl;

                if (rec.SyncShells.Count > 0)
                    mergedShells.AddRange(rec.SyncShells);

                if (string.IsNullOrWhiteSpace(flavor) && !string.IsNullOrWhiteSpace(rec.FlavorDescription))
                    flavor = rec.FlavorDescription;

                if (rec.LastModifiedUtc is { } lm && (!lastMod.HasValue || lm > lastMod.Value))
                    lastMod = lm;
            }

            var dedupShells = WebDirectoryParsers.MergeSyncShells(mergedShells);
            foreach (var st in WebDirectoryParsers.GetTagsForSyncShells(dedupShells))
            {
                if (seenTags.Add(st))
                    extraTags.Add(st);
            }

            var orderedTags = KeywordTagger.OrderTagsByPriority(extraTags);
            var syncSearch = string.Join(' ', dedupShells.Select(s => s.DisplayText));
            var extraSearch = $"{string.Join(' ', extraUrls)} {string.Join(' ', orderedTags)} {syncSearch}".ToLowerInvariant();
            merged.Add(venue with
            {
                Urls = extraUrls,
                Tags = orderedTags,
                FlavorDescription = flavor,
                WebSources = sources,
                WebBannerUrl = bannerUrl,
                SyncShells = dedupShells,
                WebLastModifiedUtc = lastMod,
                SearchBlob = string.IsNullOrWhiteSpace(extraSearch) ? venue.SearchBlob : $"{venue.SearchBlob} {extraSearch}",
            });
        }

        if (mode == WebVenueDisplayMode.EnrichOnly)
            return merged;

        var webIndexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < merged.Count; i++)
            webIndexByKey[merged[i].ConsolidationKey] = i;

        foreach (var rec in webRecords)
        {
            if (matchedRecordIds.Contains($"{rec.Source}:{rec.SourceId}"))
                continue;

            var eligible = mode == WebVenueDisplayMode.IncludeLiveConfirmed
                ? rec.IsLiveConfirmedToday
                : (rec.IsLiveConfirmedToday || rec.IsScheduledOpenNow);
            if (!eligible)
                continue;

            var key = rec.Address is { IsNavigable: true } wAddr
                ? $"addr:{wAddr.CanonicalKey}"
                : $"web:{rec.Source.ToLowerInvariant()}:{rec.SourceId}";

            if (webIndexByKey.TryGetValue(key, out var existingIdx))
            {
                // Merge second external directory (e.g. Partake.gg + FFXIV Venues) into the existing non-PF row
                var existing = merged[existingIdx];
                if (existing.IsWebOnly)
                {
                    var combSources = existing.WebSources.Contains(rec.Source, StringComparer.OrdinalIgnoreCase)
                        ? existing.WebSources
                        : existing.WebSources.Concat([rec.Source]).ToList();
                    var combUrls = existing.Urls.Concat(rec.Urls).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var combTags = KeywordTagger.OrderTagsByPriority(existing.Tags.Concat(rec.Tags));
                    var combShells = WebDirectoryParsers.MergeSyncShells(existing.SyncShells, rec.SyncShells);
                    var combBanner = !string.IsNullOrWhiteSpace(existing.WebBannerUrl) ? existing.WebBannerUrl : rec.BannerUrl;
                    var combLastMod = existing.WebLastModifiedUtc is { } eLm && rec.LastModifiedUtc is { } rLm
                        ? (rLm > eLm ? rLm : eLm)
                        : (existing.WebLastModifiedUtc ?? rec.LastModifiedUtc);
                    merged[existingIdx] = existing with
                    {
                        IsWebLiveConfirmed = existing.IsWebLiveConfirmed || rec.IsLiveConfirmedToday,
                        WebSources = combSources,
                        Urls = combUrls,
                        Tags = combTags,
                        SyncShells = combShells,
                        WebBannerUrl = combBanner,
                        WebLastModifiedUtc = combLastMod,
                    };
                }

                continue;
            }

            webIndexByKey[key] = merged.Count;

            VenueSchedule? sched = null;
            if (rec.Is24x7)
            {
                sched = new VenueSchedule { RawText = "24/7", Is24x7 = true, IsExplicitOpenNow = true, HasTimezone = true };
            }
            else if (rec.ActiveWindowStartUtc.HasValue || rec.ActiveWindowEndUtc.HasValue)
            {
                sched = new VenueSchedule
                {
                    RawText = rec.IsLiveConfirmedToday ? "Live (Web)" : "Scheduled (Web)",
                    IsExplicitOpenNow = rec.IsLiveConfirmedToday || rec.IsScheduledOpenNow,
                    HasTimezone = true,
                    StartUtc = rec.ActiveWindowStartUtc,
                    EndUtc = rec.ActiveWindowEndUtc,
                };
            }

            var primaryWorld = rec.Address?.World ?? string.Empty;
            var primaryDc = rec.Address?.DataCenter ?? string.Empty;
            var primaryRegion = rec.Address?.Region ?? string.Empty;
            var searchBlob = string.Join(' ',
                rec.Name,
                rec.FlavorDescription,
                rec.Description,
                rec.Address?.DisplayString ?? string.Empty,
                primaryWorld,
                primaryDc,
                primaryRegion,
                string.Join(' ', rec.Tags),
                string.Join(' ', rec.Urls),
                string.Join(' ', rec.SyncShells.Select(s => s.DisplayText)),
                rec.Source).ToLowerInvariant();

            merged.Add(new ConsolidatedVenue
            {
                ConsolidationKey = key,
                DisplayName = rec.Name,
                FlavorDescription = rec.FlavorDescription,
                PrimaryNormalizedDescription = string.IsNullOrWhiteSpace(rec.Description) ? rec.FlavorDescription : rec.Description,
                PrimaryRawDescription = string.IsNullOrWhiteSpace(rec.Description) ? rec.FlavorDescription : rec.Description,
                PrimaryListingId = 0,
                Address = rec.Address,
                PrimaryWorld = primaryWorld,
                PrimaryDataCenter = primaryDc,
                PrimaryRegion = primaryRegion,
                Tags = rec.Tags,
                Urls = rec.Urls,
                ScheduleHint = sched?.RawText,
                Schedule = sched,
                Shouters = Array.Empty<ParsedListing>(),
                FirstSeenUtc = rec.ActiveWindowStartUtc ?? now,
                LastSeenUtc = rec.LastModifiedUtc ?? now,
                MaxSecondsRemaining = 0,
                IsOtherCategory = true,
                IsLikelyVenue = true,
                IsWebOnly = true,
                IsWebLiveConfirmed = rec.IsLiveConfirmedToday,
                WebSources = [rec.Source],
                WebBannerUrl = rec.BannerUrl,
                SyncShells = rec.SyncShells,
                WebLastModifiedUtc = rec.LastModifiedUtc,
                SearchBlob = searchBlob,
            });
        }

        return merged;
    }

    /// <summary>
    /// Folds cached website-discovered SyncShells, client tags (PSync, LL, Snow, Sync),
    /// fallback Carrd housing locations (when the PF ad itself omitted an address),
    /// and Carrd page title rescue into consolidated venues.
    /// </summary>
    public static IReadOnlyList<ConsolidatedVenue> ApplyWebsiteSyncEnrichment(
        IReadOnlyList<ConsolidatedVenue> venues,
        Func<IReadOnlyList<string>, WebDirectoryParsers.WebsiteScrapedMetadata?> lookup)
    {
        if (venues.Count == 0)
            return venues;

        List<ConsolidatedVenue>? updated = null;
        for (var i = 0; i < venues.Count; i++)
        {
            var venue = venues[i];
            if (venue.Urls.Count == 0)
            {
                updated?.Add(venue);
                continue;
            }

            var extra = lookup(venue.Urls);
            if (extra is null)
            {
                updated?.Add(venue);
                continue;
            }

            var hasShellsOrTags = extra.Shells.Count > 0 || extra.ClientTags.Count > 0;
            var adoptWebAddress = venue.Address is not { IsNavigable: true } && extra.Address is { IsNavigable: true };
            var adoptWebTitle = !string.IsNullOrWhiteSpace(extra.PageTitle) &&
                                !venue.DisplayName.Contains(' ') &&
                                extra.PageTitle.Length > venue.DisplayName.Length &&
                                extra.PageTitle.Contains(venue.DisplayName, StringComparison.OrdinalIgnoreCase) &&
                                venue.PrimaryNormalizedDescription.Contains(extra.PageTitle, StringComparison.OrdinalIgnoreCase);

            if (!hasShellsOrTags && !adoptWebAddress && !adoptWebTitle)
            {
                updated?.Add(venue);
                continue;
            }

            var mergedShells = extra.Shells.Count > 0
                ? WebDirectoryParsers.MergeSyncShells(venue.SyncShells, extra.Shells)
                : venue.SyncShells;
            var mergedTags = hasShellsOrTags
                ? KeywordTagger.OrderTagsByPriority(
                    venue.Tags
                        .Concat(extra.ClientTags)
                        .Concat(WebDirectoryParsers.GetTagsForSyncShells(mergedShells)))
                : venue.Tags;

            if (updated is null)
            {
                updated = new List<ConsolidatedVenue>(venues.Count);
                for (var k = 0; k < i; k++)
                    updated.Add(venues[k]);
            }

            var nextAddress = adoptWebAddress ? extra.Address : venue.Address;
            var nextWorld = adoptWebAddress && !string.IsNullOrWhiteSpace(extra.Address!.World) ? extra.Address.World : venue.PrimaryWorld;
            var nextDc = adoptWebAddress && !string.IsNullOrWhiteSpace(extra.Address!.DataCenter) ? extra.Address.DataCenter : venue.PrimaryDataCenter;
            var nextRegion = adoptWebAddress && !string.IsNullOrWhiteSpace(extra.Address!.Region) ? extra.Address.Region : venue.PrimaryRegion;
            var nextName = adoptWebTitle ? extra.PageTitle! : venue.DisplayName;

            var syncText = string.Join(' ', mergedShells.Select(s => s.DisplayText));
            var tagText = string.Join(' ', extra.ClientTags);
            var addrText = adoptWebAddress ? extra.Address!.DisplayString : string.Empty;
            var titleText = adoptWebTitle ? extra.PageTitle! : string.Empty;
            var addSearch = $"{tagText} {syncText} {addrText} {titleText}".Trim().ToLowerInvariant();

            updated.Add(venue with
            {
                DisplayName = nextName,
                Address = nextAddress,
                AddressFromWebsite = adoptWebAddress || venue.AddressFromWebsite,
                PrimaryWorld = nextWorld,
                PrimaryDataCenter = nextDc,
                PrimaryRegion = nextRegion,
                SyncShells = mergedShells,
                Tags = mergedTags,
                SearchBlob = string.IsNullOrEmpty(addSearch) ? venue.SearchBlob : $"{venue.SearchBlob} {addSearch}",
            });
        }

        return updated ?? venues;
    }

    private static string? ExtractCustomWebsiteHost(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var candidate = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? url
            : $"https://{url}";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return null;

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];

        if (host is "ffxivvenues.com" or "partake.gg" or "discord.gg" or "discord.com" or "twitch.tv" or "linktr.ee" or "x.com" or "twitter.com")
            return null;

        return host;
    }

    private static bool HasLocalizedScript(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if ((c >= 0x00C0 && c <= 0x017F) ||
                (c >= 0x3040 && c <= 0x30FF) ||
                (c >= 0x4E00 && c <= 0x9FFF))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<ConsolidatedVenue> FilterAndSort(
        IEnumerable<ConsolidatedVenue> venues,
        VenueFilterOptions options,
        DateTimeOffset? utcNow = null)
    {
        var now = utcNow ?? DateTimeOffset.UtcNow;
        var positiveTokens = new List<string>();
        var excludeTokens = new List<string>();

        if (!string.IsNullOrWhiteSpace(options.SearchQuery))
        {
            var queryTokens = options.SearchQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var qt in queryTokens)
            {
                if (qt.StartsWith('-') && qt.Length > 1)
                    excludeTokens.Add(qt[1..]);
                else
                    positiveTokens.Add(qt);
            }
        }

        var filtered = venues.Where(v =>
        {
            if (options.HiddenVenueKeys.Contains(v.ConsolidationKey))
                return false;

            if (options.OnlyOtherCategory && !v.IsOtherCategory)
                return false;

            if (options.OnlyWithAddress && v.Address is not { IsNavigable: true })
                return false;

            if (options.HideNonVenues && !v.IsLikelyVenue)
                return false;

            if ((options.OnlyReachableRegions || v.IsWebOnly) &&
                !string.IsNullOrEmpty(options.PlayerHomeRegion) &&
                !string.IsNullOrEmpty(v.PrimaryRegion) &&
                !WorldCatalog.CanTravelBetweenRegions(options.PlayerHomeRegion, v.PrimaryRegion))
                return false;

            if (!string.IsNullOrWhiteSpace(options.DataCenterFilter) &&
                !string.Equals(v.PrimaryDataCenter, options.DataCenterFilter, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(options.WorldFilter) &&
                !string.Equals(v.PrimaryWorld, options.WorldFilter, StringComparison.OrdinalIgnoreCase))
                return false;

            if (options.OnlyOutdoorLocations)
            {
                var isOutdoorOrWardLandmark = v.Address is { IsOutdoor: true } ||
                                              v.Address is { HasWardOnly: true, Landmark: not null };
                if (!isOutdoorOrWardLandmark)
                    return false;
            }
            else if (options.DistrictFilter is { } dist && dist != HousingDistrict.Unknown &&
                     v.Address?.District != dist)
            {
                return false;
            }

            if (options.ExcludedTags.Count > 0)
            {
                foreach (var tag in v.Tags)
                {
                    if (options.ExcludedTags.Contains(tag))
                        return false;
                }
            }

            if (options.RequiredTags.Count > 0)
            {
                if (options.RequireAllSelectedTags)
                {
                    foreach (var req in options.RequiredTags)
                    {
                        if (!v.Tags.Contains(req, StringComparer.OrdinalIgnoreCase))
                            return false;
                    }
                }
                else
                {
                    var anyMatch = false;
                    foreach (var req in options.RequiredTags)
                    {
                        if (v.Tags.Contains(req, StringComparer.OrdinalIgnoreCase))
                        {
                            anyMatch = true;
                            break;
                        }
                    }

                    if (!anyMatch)
                        return false;
                }
            }

            foreach (var neg in excludeTokens)
            {
                if (ContainsWholeAsciiToken(v.SearchBlob, neg))
                    return false;
            }

            foreach (var pos in positiveTokens)
            {
                if (!v.SearchBlob.Contains(pos, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        });

        return options.SortMode switch
        {
            VenueSortMode.NameAscending => filtered
                .OrderBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.OpenNowFirst => filtered
                .OrderBy(v => v.Schedule?.GetSortRank(now) ?? 4)
                .ThenBy(v => v.Schedule?.StartUtc ?? DateTimeOffset.MaxValue)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.RecentlySeen => filtered
                .OrderByDescending(v => v.LastSeenUtc)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.WorldAscending => filtered
                .OrderBy(v => string.IsNullOrEmpty(v.PrimaryWorld) ? "zzz" : v.PrimaryWorld, StringComparer.OrdinalIgnoreCase)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.TimeRemainingDescending => filtered
                .OrderByDescending(v => v.GetEffectiveMaxSecondsRemaining(now))
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            _ => filtered
                .OrderBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    private static ConsolidatedVenue BuildConsolidatedVenue(List<ParsedListing> group)
    {
        var primary = group
            .OrderByDescending(x => x.Address is { IsNavigable: true, WorldWasInferred: false })
            .ThenByDescending(x => x.Address is { IsNavigable: true })
            .ThenByDescending(x => x.HasBoxedText)
            .ThenByDescending(x => x.Urls.Count)
            .ThenByDescending(x => x.NormalizedDescription.Length)
            .First();

        var bestAddress = group
            .Select(x => x.Address)
            .Where(a => a is not null)
            .OrderByDescending(a => a!.IsNavigable && !a.WorldWasInferred)
            .ThenByDescending(a => a!.IsNavigable)
            .FirstOrDefault();

        var mergedTags = group
            .SelectMany(x => x.Tags)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var mergedUrls = RankMergedUrls(group, primary);

        var bestParsedSchedule = group
            .Select(x => x.Schedule)
            .Where(s => s is not null)
            .OrderByDescending(s => s!.RichnessScore)
            .FirstOrDefault();

        var bestSchedule = bestParsedSchedule?.RawText
            ?? group.Select(x => x.ScheduleHint).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

        var bestName = SelectBestDisplayName(group);
        var bestFlavor = group
            .Select(x => x.FlavorDescription)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .OrderByDescending(d => d.Length)
            .FirstOrDefault() ?? string.Empty;

        var primaryWorld = bestAddress?.World
                           ?? group.Select(x => x.Raw.CurrentWorld).FirstOrDefault(w => !string.IsNullOrWhiteSpace(w))
                           ?? primary.Raw.HomeWorld;

        WorldInfo? resolvedWorld = null;
        if (!string.IsNullOrWhiteSpace(primaryWorld))
            WorldCatalog.TryGetExact(primaryWorld, out resolvedWorld);

        var primaryDc = !string.IsNullOrEmpty(bestAddress?.DataCenter)
            ? bestAddress.DataCenter
            : resolvedWorld?.DataCenter ?? string.Empty;

        var primaryRegion = !string.IsNullOrEmpty(bestAddress?.Region)
            ? bestAddress.Region
            : resolvedWorld?.Region ?? string.Empty;

        var consolidationKey = bestAddress is { IsNavigable: true }
            ? $"addr:{bestAddress.CanonicalKey}"
            : mergedUrls.Count > 0
                ? $"url:{NormalizeUrlKey(mergedUrls[0])}"
                : $"name:{bestName.ToLowerInvariant()}|{primary.Raw.CurrentWorld.ToLowerInvariant()}";

        var searchParts = new List<string>(group.Count * 4 + 9)
        {
            bestName,
            bestFlavor,
            bestAddress?.DisplayString ?? string.Empty,
            primaryWorld,
            primaryDc,
            primaryRegion,
            bestAddress?.ToLifestreamCommand() ?? string.Empty,
            string.Join(' ', mergedTags),
            string.Join(' ', mergedUrls),
        };

        foreach (var shouter in group)
        {
            searchParts.Add(shouter.NormalizedDescription);
            searchParts.Add(shouter.Raw.CreatorName);
            searchParts.Add(shouter.Raw.HomeWorld);
            searchParts.Add(shouter.Raw.CurrentWorld);
        }

        var hasVenueAnchor = bestAddress is not null ||
                             mergedUrls.Count > 0 ||
                             bestParsedSchedule is not null ||
                             !string.IsNullOrWhiteSpace(bestSchedule);

        var isExplicitNonVenueLfg = false;
        if (bestAddress is null)
        {
            try
            {
                isExplicitNonVenueLfg = ExplicitNonVenueLfgRegex.IsMatch(primary.NormalizedDescription);
            }
            catch (RegexMatchTimeoutException)
            {
                isExplicitNonVenueLfg = false;
            }
        }

        var isHiringOnly = false;
        if (bestAddress is not { IsNavigable: true } &&
            bestParsedSchedule is not { IsExplicitOpenNow: true })
        {
            try
            {
                isHiringOnly = HiringOnlyRecruitmentRegex.IsMatch(primary.NormalizedDescription) &&
                               !ExplicitOpenNowPhraseRegex.IsMatch(primary.NormalizedDescription);
            }
            catch (RegexMatchTimeoutException)
            {
                isHiringOnly = false;
            }
        }

        var anyEncoder = group.Any(x => x.EncoderIsVenue.HasValue);
        var encoderOrOutdoorOk = !anyEncoder ||
                                 group.Any(x => x.EncoderIsVenue == true) ||
                                 bestAddress is { IsOutdoor: true };
        var isLikelyVenue = hasVenueAnchor &&
                            !isExplicitNonVenueLfg &&
                            !isHiringOnly &&
                            encoderOrOutdoorOk;

        // Rescue localized FR/DE/JP ads with a navigable housing address when English-vocab MiniLM misses them
        if (!isLikelyVenue &&
            bestAddress is { IsNavigable: true } &&
            !isExplicitNonVenueLfg &&
            !isHiringOnly &&
            HasLocalizedScript(primary.NormalizedDescription))
        {
            isLikelyVenue = true;
        }

        var pfSyncShells = WebDirectoryParsers.MergeSyncShells(
            group.Select(x => WebDirectoryParsers.ExtractSyncShellsFromText(x.NormalizedDescription)).ToArray());
        var finalTags = KeywordTagger.OrderTagsByPriority(
            mergedTags.Concat(WebDirectoryParsers.GetTagsForSyncShells(pfSyncShells)));

        return new ConsolidatedVenue
        {
            ConsolidationKey = consolidationKey,
            DisplayName = bestName,
            FlavorDescription = bestFlavor,
            PrimaryNormalizedDescription = primary.NormalizedDescription,
            PrimaryRawDescription = primary.Raw.RawDescription,
            PrimaryListingId = primary.Raw.ListingId,
            Address = bestAddress,
            PrimaryWorld = primaryWorld,
            PrimaryDataCenter = primaryDc,
            PrimaryRegion = primaryRegion,
            Tags = finalTags,
            Urls = mergedUrls,
            ScheduleHint = bestSchedule,
            Schedule = bestParsedSchedule,
            SyncShells = pfSyncShells,
            Shouters = group
                .OrderByDescending(x => x.Raw.LastSeenUtc)
                .ThenBy(x => x.Raw.CreatorName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FirstSeenUtc = group.Min(x => x.Raw.FirstSeenUtc),
            LastSeenUtc = group.Max(x => x.Raw.LastSeenUtc),
            MaxSecondsRemaining = group.Max(x => x.Raw.SecondsRemaining),
            IsOtherCategory = group.Any(x => x.Raw.IsOtherCategory),
            IsLikelyVenue = isLikelyVenue,
            IsHiringOnly = isHiringOnly,
            SearchBlob = string.Join(' ', searchParts).ToLowerInvariant(),
        };
    }

    private static string SelectBestDisplayName(List<ParsedListing> group)
    {
        if (group.Count == 1)
            return group[0].ExtractedName;

        static bool IsFallbackName(string name) =>
            name.StartsWith("Venue @", StringComparison.Ordinal) ||
            name.EndsWith("'s Listing", StringComparison.Ordinal) ||
            name.Equals("Unnamed Venue", StringComparison.Ordinal);

        static bool LooksLikeConversationalCta(string name) =>
            name.StartsWith("come ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("join ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("check ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("visit ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("welcome to ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("hiring ", StringComparison.OrdinalIgnoreCase);

        static bool ContainsWholeWord(string haystack, string needle)
        {
            var idx = 0;
            while (idx <= haystack.Length - needle.Length)
            {
                var found = haystack.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                    return false;

                var leftOk = found == 0 || !char.IsLetterOrDigit(haystack[found - 1]);
                var rightPos = found + needle.Length;
                var rightOk = rightPos >= haystack.Length || !char.IsLetterOrDigit(haystack[rightPos]);
                if (leftOk && rightOk)
                    return true;

                idx = found + 1;
            }

            return false;
        }

        // Single-word candidate names (e.g. truncated boxed "Cuddle") so a fuller shouter name ("The Cuddle Puddle - HIdeaway") wins
        var singleWordNames = new List<string>();
        foreach (var item in group)
        {
            var n = item.ExtractedName;
            if (!IsFallbackName(n) && n.Length >= 3 && !n.Contains(' ') && !singleWordNames.Contains(n, StringComparer.OrdinalIgnoreCase))
                singleWordNames.Add(n);
        }

        var bestName = group[0].ExtractedName;
        var bestScore = int.MinValue;
        var bestLen = -1;

        foreach (var item in group)
        {
            var name = item.ExtractedName;
            var isFallback = IsFallbackName(name);
            var isTruncated = name.EndsWith('…');
            var score = 0;

            if (!isFallback)
                score += 100;

            if (!isTruncated)
                score += 20;

            if (item.HasBoxedText)
                score += 15;

            if (name.Length is >= 6 and <= 36)
                score += 5;

            if (!isFallback && !isTruncated && name.Length <= 42 && !LooksLikeConversationalCta(name))
            {
                foreach (var single in singleWordNames)
                {
                    if (name.Length > single.Length && ContainsWholeWord(name, single))
                    {
                        score += 35;
                        break;
                    }
                }
            }

            var cappedLen = Math.Min(name.Length, 42);
            if (score > bestScore || (score == bestScore && cappedLen > bestLen))
            {
                bestScore = score;
                bestLen = cappedLen;
                bestName = name;
            }
        }

        return bestName;
    }

    private static string BuildCustomRulesKey(IEnumerable<CustomTagRule>? customRules)
    {
        if (customRules is null)
            return string.Empty;

        return string.Join('\u001F',
            customRules
                .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.TagName) && !string.IsNullOrWhiteSpace(r.KeywordsCsv))
                .Select(r => $"{r.TagName.Trim()}\t{r.KeywordsCsv.Trim()}\t{r.UseRegex}"));
    }

    private static readonly HashSet<string> SharedPlatformHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord.gg", "discord.com", "twitch.tv", "youtube.com", "youtu.be",
        "x.com", "twitter.com", "bsky.app", "linktr.ee", "carrd.co", "crd.co",
    };

    private static bool IsConsolidatableUrl(string normUrl)
    {
        if (string.IsNullOrWhiteSpace(normUrl))
            return false;

        var slashIdx = normUrl.IndexOf('/');
        var host = slashIdx >= 0 ? normUrl[..slashIdx] : normUrl;
        var hasPath = slashIdx >= 0 && slashIdx + 1 < normUrl.Length;

        if (SharedPlatformHosts.Contains(host) && !hasPath)
            return false;

        return true;
    }

    private static List<string> RankMergedUrls(List<ParsedListing> group, ParsedListing primary)
    {
        var primaryNorms = new HashSet<string>(
            primary.Urls.Select(NormalizeUrlKey),
            StringComparer.OrdinalIgnoreCase);

        var counts = new Dictionary<string, (string Display, int Count, bool InPrimary)>(StringComparer.OrdinalIgnoreCase);
        foreach (var shouter in group)
        {
            var seenInShouter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var url in shouter.Urls)
            {
                var norm = NormalizeUrlKey(url);
                if (!seenInShouter.Add(norm))
                    continue;

                if (counts.TryGetValue(norm, out var existing))
                    counts[norm] = (existing.Display, existing.Count + 1, existing.InPrimary);
                else
                    counts[norm] = (url, 1, primaryNorms.Contains(norm));
            }
        }

        return counts.Values
            .OrderByDescending(x => x.Count)
            .ThenByDescending(x => x.InPrimary)
            .Select(x => x.Display)
            .ToList();
    }

    private static bool ContainsWholeAsciiToken(string haystack, string token)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(token))
            return false;

        static bool IsAsciiAlnum(char c) =>
            (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9');

        var idx = 0;
        while (idx <= haystack.Length - token.Length)
        {
            var found = haystack.IndexOf(token, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
                return false;

            var leftOk = found == 0 || !IsAsciiAlnum(haystack[found - 1]);
            var rightPos = found + token.Length;
            var rightOk = rightPos >= haystack.Length || !IsAsciiAlnum(haystack[rightPos]);
            if (leftOk && rightOk)
                return true;

            idx = found + 1;
        }

        return false;
    }

    private static string NormalizeUrlKey(string url)
    {
        var s = url.Trim().ToLowerInvariant();
        if (s.StartsWith("https://", StringComparison.Ordinal)) s = s[8..];
        else if (s.StartsWith("http://", StringComparison.Ordinal)) s = s[7..];
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        return s.TrimEnd('/');
    }

    private static string? BuildNameWorldKey(ParsedListing item)
    {
        if (item.ExtractedName.Length < 4 ||
            item.ExtractedName.StartsWith("Venue @", StringComparison.Ordinal) ||
            item.ExtractedName.EndsWith("'s Listing", StringComparison.Ordinal))
        {
            return null;
        }

        string cleanName;
        try
        {
            cleanName = NonAlnumStripRegex.Replace(item.ExtractedName.ToLowerInvariant(), string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (cleanName.Length < 4)
            return null;

        var world = item.Address?.World ?? item.Raw.CurrentWorld;
        return $"{cleanName}|{world.ToLowerInvariant()}";
    }

    private static HashSet<string> TokenizeForSimilarity(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var tok in TokenSplitRegex.Split(text.ToLowerInvariant()))
            {
                if (tok.Length >= 3)
                    set.Add(tok);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Degrade gracefully
        }

        return set;
    }

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0.0;

        var intersection = 0;
        foreach (var item in a)
        {
            if (b.Contains(item))
                intersection++;
        }

        var union = a.Count + b.Count - intersection;
        return union == 0 ? 0.0 : (double)intersection / union;
    }
}
