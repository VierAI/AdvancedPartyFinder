using System.Text;
using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Ml;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Builds a clean, generous venue flavor description for the main table's Description column.
/// Errs on the side of keeping too much description rather than chopping or blanking prose:
/// strips only location (WORLD/DISTRICT/WARD/PLOT/APT/ROOM/SUB + DC prefixes), explicit clock TIME,
/// and URL spans, and only prefers trial-v4 DESC spans when they retain nearly all residual prose.
/// </summary>
public static class FlavorDescriptionExtractor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> StripBioLabels = new(StringComparer.Ordinal)
    {
        "WORLD", "DISTRICT", "WARD", "PLOT", "APT", "ROOM", "SUB", "TIME", "URL",
    };

    private static readonly HashSet<string> LocationBioLabels = new(StringComparer.Ordinal)
    {
        "WORLD", "DISTRICT", "WARD", "PLOT", "APT", "ROOM", "SUB",
    };

    private static readonly HashSet<string> DataCenterPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "aether", "aeth", "primal", "prim", "pri", "crystal", "crys", "cry",
        "dynamis", "dyna", "dyn", "chaos", "light", "materia",
        "elemental", "elem", "gaia", "mana", "meteor", "na", "eu", "oce", "jp",
    };

    private static readonly HashSet<string> AptBuildingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "topmast", "kobai", "goten", "lily", "hills", "sultana", "sultana's", "breath", "ingleside",
    };

    private static readonly Regex FallbackAddressClusterRegex = new(
        @"(?:(?:\b(?:aether|aeth|primal|prim|pri|crystal|crys|cry|dynamis|dyna|dyn|chaos|light|materia)\b[^\p{L}\p{N}]{0,4})?" +
        @"(?:\b[A-Za-z]{2,14}\b[^\p{L}\p{N}]{0,4}){0,2}" +
        @"\b(?:(?:w(?:ard)?\s*[:#\-]?\s*\d{1,2}|\d{1,2}(?:st|nd|rd|th)\s+ward)|(?:p(?:lot)?\s*[:#\-]?\s*\d{1,2}))" +
        @"(?:[^\p{L}\p{N}]{0,6}(?:sub(?:div(?:ision)?)?|wing\s*\d|s\d{1,2}|p(?:lot)?\s*[:#\-]?\s*\d{1,2}|w(?:ard)?\s*[:#\-]?\s*\d{1,2}|apt\.?\s*#?\s*\d{1,2}|apartment\s*#?\s*\d{1,2}|(?:fc\s*)?(?:room|rm|chambers?)\s*#?\s*\d{1,3}|r\d{1,2}))*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex BareOpenStatusPrefixRegex = new(
        @"^(?:is\s+)?(?:now\s+)?open(?:\s+(?:now|rn|tonight|right\s+now|for\s+business))?[\s!.,:\-|•·~]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PureOpenStatusOnlyRegex = new(
        @"^(?:is\s+)?(?:now\s+)?open(?:\s+(?:now|rn|tonight|right\s+now|for\s+business))?[\s!.,:\-|•·~]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex EmptyShellRegex = new(
        @"[\[\(\{<【「『《]\s*[\s\-/|•·~,:;!?★☆♥♡☀♦♣♪※]*\s*[\]\)\}>】」』》]",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex RepeatedDelimiterRegex = new(
        @"(?:\s*[|│•·※★☆♥♡☀♦♣♪]+\s*){2,}",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex MultiSpaceRegex = new(
        @"\s{2,}",
        RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// Extracts merged, cleaned DESC spans directly from a trial-v4 prediction, strictly gated on IsVenue.
    /// Absorbs sandwiched all-lowercase secondary NAME glitches (e.g. "Your [local] GOTH club!") and merges
    /// consecutive DESC spans separated only by whitespace or inline punctuation.
    /// </summary>
    public static string ExtractMergedEncoderDesc(string normalizedText, EncoderModelPrediction pred)
    {
        if (!pred.IsVenue || string.IsNullOrWhiteSpace(normalizedText) || pred.Spans.Count == 0)
            return string.Empty;

        // Collect DESC spans and promote any secondary all-lowercase NAME span flanked directly by DESC spans
        var primaryNameIndex = -1;
        for (var i = 0; i < pred.Spans.Count; i++)
        {
            if (pred.Spans[i].Label == "NAME")
            {
                primaryNameIndex = i;
                break;
            }
        }

        var descSpans = new List<DecodedSpan>(4);
        for (var i = 0; i < pred.Spans.Count; i++)
        {
            var sp = pred.Spans[i];
            if (sp.Label == "DESC")
            {
                descSpans.Add(sp);
                continue;
            }

            if (sp.Label == "NAME" &&
                i != primaryNameIndex &&
                i > 0 && i + 1 < pred.Spans.Count &&
                pred.Spans[i - 1].Label == "DESC" &&
                pred.Spans[i + 1].Label == "DESC" &&
                sp.Text.Length <= 16 &&
                string.Equals(sp.Text, sp.Text.ToLowerInvariant(), StringComparison.Ordinal) &&
                IsOnlyWhitespaceOrInlineSep(normalizedText, pred.Spans[i - 1].End, sp.Start) &&
                IsOnlyWhitespaceOrInlineSep(normalizedText, sp.End, pred.Spans[i + 1].Start))
            {
                descSpans.Add(sp with { Label = "DESC" });
            }
        }

        if (descSpans.Count == 0)
            return string.Empty;

        descSpans.Sort((a, b) => a.Start.CompareTo(b.Start));

        // Snap every DESC span to whole hyphenated-word boundaries so subword splits never slice "WI-FI" -> "FI"
        var nonDescSpans = new List<DecodedSpan>(pred.Spans.Count);
        for (var i = 0; i < pred.Spans.Count; i++)
        {
            var sp = pred.Spans[i];
            if (sp.Label == "DESC")
                continue;
            if (StripBioLabels.Contains(sp.Label) || i == primaryNameIndex)
                nonDescSpans.Add(sp);
        }

        for (var i = 0; i < descSpans.Count; i++)
        {
            var (snapStart, snapEnd) = ExpandDescSpanToWordBoundaries(
                normalizedText,
                descSpans[i].Start,
                descSpans[i].End,
                nonDescSpans);
            if (snapStart != descSpans[i].Start || snapEnd != descSpans[i].End)
                descSpans[i] = descSpans[i] with { Start = snapStart, End = snapEnd };
        }

        var mergedSegments = new List<string>(descSpans.Count);
        var curStart = descSpans[0].Start;
        var curEnd = descSpans[0].End;

        for (var i = 1; i < descSpans.Count; i++)
        {
            var next = descSpans[i];
            if (next.Start <= curEnd ||
                IsOnlyWhitespaceOrInlineSep(normalizedText, curEnd, next.Start) ||
                CanBridgeShortProseGap(normalizedText, curEnd, next.Start, nonDescSpans))
            {
                curEnd = Math.Max(curEnd, next.End);
            }
            else
            {
                AddCleanedSegment(mergedSegments, normalizedText[curStart..curEnd]);
                curStart = next.Start;
                curEnd = next.End;
            }
        }

        AddCleanedSegment(mergedSegments, normalizedText[curStart..curEnd]);
        return mergedSegments.Count == 0 ? string.Empty : string.Join(" — ", mergedSegments);
    }

    /// <summary>
    /// Generous-first description extractor for encoder-backed listings:
    /// computes the generous residual (stripping only location, clock time, and URLs) and uses
    /// trial-v4's merged DESC only when it retains >= 85% of the residual's alphanumeric content.
    /// </summary>
    public static string ExtractForEncoderListing(
        string normalizedText,
        string extractedName,
        EncoderModelPrediction pred,
        IReadOnlyList<string> urls,
        string? scheduleHint)
    {
        var residual = ExtractGenerousResidual(normalizedText, extractedName, pred.Spans, urls, scheduleHint);
        if (!pred.IsVenue)
            return residual;

        var encoderDesc = ExtractMergedEncoderDesc(normalizedText, pred);
        if (string.IsNullOrWhiteSpace(encoderDesc))
            return residual;

        encoderDesc = TryTrimRedundantLeadingName(encoderDesc, extractedName);
        if (string.IsNullOrWhiteSpace(encoderDesc) || PureOpenStatusOnlyRegex.IsMatch(encoderDesc))
            return residual;

        if (string.IsNullOrWhiteSpace(residual))
            return encoderDesc;

        // If residual strictly preserves leading word(s) before encoderDesc (e.g. "Best " rescued from an overshot BIO NAME), prefer residual
        if (residual.Length > encoderDesc.Length &&
            residual.EndsWith(encoderDesc, StringComparison.OrdinalIgnoreCase))
        {
            return residual;
        }

        var residualAlnum = CountAlphaNum(residual);
        var descAlnum = CountAlphaNum(encoderDesc);
        return descAlnum * 100 >= residualAlnum * 85 ? encoderDesc : residual;
    }

    /// <summary>
    /// Computes generous residual text by excising only location spans (+ adjacent DC prefixes),
    /// explicit clock time spans, URLs, and emptied bracket wrappers. Keeps venue names and tag
    /// words intact whenever stripping a leading prefix would leave too little prose.
    /// </summary>
    public static string ExtractGenerousResidual(
        string normalizedText,
        string extractedName,
        IReadOnlyList<DecodedSpan>? bioSpans,
        IReadOnlyList<string> urls,
        string? scheduleHint)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return string.Empty;

        var len = normalizedText.Length;
        var remove = new bool[len];
        var hasBioLocation = false;

        if (bioSpans is { Count: > 0 })
        {
            var hasConcreteHousingAnchor = bioSpans.Any(sp =>
                sp.Label is "DISTRICT" or "WARD" or "PLOT" or "APT" or "ROOM" or "SUB");

            foreach (var sp in bioSpans)
            {
                if (!StripBioLabels.Contains(sp.Label))
                    continue;

                // Never delete standalone WORLD spans when there is no housing anchor (e.g. "Behemoth FC", "signpost in kugane")
                // or when the BIO WORLD span isn't actually a known FFXIV world/DC (e.g. DJ names like "VALKIA")
                if (sp.Label == "WORLD")
                {
                    var tok = sp.Text.Trim();
                    if (!hasConcreteHousingAnchor)
                        continue;

                    var isKnownWorldOrDc = DataCenterPrefixes.Contains(tok) ||
                                           WorldCatalog.TryGetExact(tok, out _) ||
                                           WorldCatalog.TryResolveToken(tok, out _, allowGluedSuffix: true);
                    if (!isKnownWorldOrDc)
                        continue;
                }

                MarkRange(remove, sp.Start, sp.End);
                if (LocationBioLabels.Contains(sp.Label))
                    hasBioLocation = true;
            }

            // Expand removed location clusters to consume adjacent Data Center prefixes (e.g. "Prim-", "Crystal")
            // and apartment building names immediately flanking APT/SUB spans, plus pure connector chars between removed spans.
            if (hasBioLocation)
                ExpandAdjacentLocationContext(normalizedText, remove);
        }
        else
        {
            // Regex fallback when encoder is warming up or disabled
            try
            {
                foreach (Match m in FallbackAddressClusterRegex.Matches(normalizedText))
                    MarkRange(remove, m.Index, m.Index + m.Length);
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }

        // Always strip extracted URLs (and optional leading "Rules:" label immediately before a URL)
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url))
                continue;

            var idx = normalizedText.IndexOf(url, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                MarkRange(remove, idx, idx + url.Length);
                var before = normalizedText[..idx].TrimEnd();
                if (before.EndsWith("Rules:", StringComparison.OrdinalIgnoreCase))
                    MarkRange(remove, before.Length - 6, idx);
                else if (before.EndsWith("Visit", StringComparison.OrdinalIgnoreCase) &&
                         (before.Length == 5 || !char.IsLetterOrDigit(before[^6])))
                    MarkRange(remove, before.Length - 5, idx);
                else if (before.EndsWith("Check out", StringComparison.OrdinalIgnoreCase) &&
                         (before.Length == 9 || !char.IsLetterOrDigit(before[^10])))
                    MarkRange(remove, before.Length - 9, idx);
            }
        }

        // Strip explicit clock schedule hint if not already covered by BIO TIME
        if (!string.IsNullOrWhiteSpace(scheduleHint) && scheduleHint.Length >= 3)
        {
            var idx = normalizedText.IndexOf(scheduleHint, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                MarkRange(remove, idx, idx + scheduleHint.Length);
        }

        // Bridge short connector-only gaps between two removed spans (e.g. " - ", " | ", " > ", " / ", " @ ")
        BridgeConnectorGapsBetweenRemoved(normalizedText, remove);

        // Reconstruct remaining text
        var sb = new StringBuilder(len);
        var inRemoved = false;
        for (var i = 0; i < len; i++)
        {
            if (remove[i])
            {
                if (!inRemoved && sb.Length > 0 && sb[^1] != ' ')
                    sb.Append(' ');
                inRemoved = true;
            }
            else
            {
                sb.Append(normalizedText[i]);
                inRemoved = false;
            }
        }

        var cleaned = CleanupResidualText(sb.ToString());
        if (string.IsNullOrEmpty(cleaned))
            return string.Empty;

        // Safe leading-name deduplication: ONLY trim an exact leading ExtractedName (optionally after a
        // single leading [tag] bracket) when >= 18 alphanumeric chars of prose remain afterward.
        cleaned = TryTrimRedundantLeadingName(cleaned, extractedName);

        return PureOpenStatusOnlyRegex.IsMatch(cleaned) ? string.Empty : cleaned;
    }

    private static void ExpandAdjacentLocationContext(string text, bool[] remove)
    {
        // Repeatedly check tokens immediately preceding a removed range for DC prefixes / apt buildings / "@"/"in"
        for (var pass = 0; pass < 3; pass++)
        {
            var changed = false;
            for (var i = 0; i < text.Length; i++)
            {
                if (!remove[i] || (i > 0 && remove[i - 1]))
                    continue;

                // Walk left across separators/whitespace to find the preceding word
                var sepEnd = i;
                var pos = i - 1;
                while (pos >= 0 && IsLocationConnectorChar(text[pos]))
                    pos--;

                if (pos < 0 || sepEnd - pos > 6)
                    continue;

                var wordEnd = pos + 1;
                var wordStart = pos;
                while (wordStart > 0 && (char.IsLetterOrDigit(text[wordStart - 1]) || text[wordStart - 1] == '\''))
                    wordStart--;

                var word = text[wordStart..wordEnd];
                if (DataCenterPrefixes.Contains(word) ||
                    AptBuildingWords.Contains(word) ||
                    word.Equals("located", StringComparison.OrdinalIgnoreCase) ||
                    word.Equals("server", StringComparison.OrdinalIgnoreCase))
                {
                    MarkRange(remove, wordStart, sepEnd);
                    changed = true;
                }
            }

            if (!changed)
                break;
        }
    }

    private static void BridgeConnectorGapsBetweenRemoved(string text, bool[] remove)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (!remove[i])
            {
                i++;
                continue;
            }

            while (i < text.Length && remove[i])
                i++;

            var gapStart = i;
            while (i < text.Length && !remove[i] && IsLocationConnectorChar(text[i]))
                i++;

            if (i < text.Length && remove[i] && i > gapStart && i - gapStart <= 6)
                MarkRange(remove, gapStart, i);
        }
    }

    private static string CleanupResidualText(string raw)
    {
        var s = raw;
        try
        {
            for (var k = 0; k < 3; k++)
            {
                var next = EmptyShellRegex.Replace(s, " ");
                if (next.Length == s.Length)
                    break;
                s = next;
            }

            s = RepeatedDelimiterRegex.Replace(s, " | ");
            s = MultiSpaceRegex.Replace(s, " ");
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return TrimOuterWrappers(s);
    }

    private static string TryTrimRedundantLeadingName(string cleaned, string extractedName)
    {
        if (string.IsNullOrWhiteSpace(extractedName) || extractedName.Length < 3)
            return cleaned;

        var candidate = cleaned;
        var prefixOffset = 0;

        var openingMarquee = '\0';

        // Allow skipping 1..4 consecutive short leading bracket prefixes like "{Aether}[18+] " or "[21+][RP] "
        for (var bPass = 0; bPass < 4 && prefixOffset + 3 < candidate.Length; bPass++)
        {
            var ch = candidate[prefixOffset];
            if (ch is '[' or '(' or '{')
            {
                var closeCh = ch switch { '[' => ']', '(' => ')', _ => '}' };
                var closeIdx = candidate.IndexOf(closeCh, prefixOffset + 1);
                if (closeIdx > prefixOffset + 1 && (closeIdx - prefixOffset) <= 32)
                {
                    prefixOffset = closeIdx + 1;
                    while (prefixOffset < candidate.Length && IsOuterWrapperChar(candidate[prefixOffset]))
                    {
                        if (TryGetMarqueeCloseChar(candidate[prefixOffset], out var mc))
                            openingMarquee = mc;
                        prefixOffset++;
                    }
                    continue;
                }
            }
            else if (bPass == 0 && TryGetMarqueeCloseChar(ch, out var leadMc))
            {
                openingMarquee = leadMc;
                prefixOffset++;
                while (prefixOffset < candidate.Length && char.IsWhiteSpace(candidate[prefixOffset]))
                    prefixOffset++;
            }

            break;
        }

        if (prefixOffset >= candidate.Length)
            return cleaned;

        var afterPrefix = candidate[prefixOffset..];
        if (!afterPrefix.StartsWith(extractedName, StringComparison.OrdinalIgnoreCase))
        {
            // Also trim an orphan trailing word of extractedName right before a '|' delimiter (e.g. NAME="NYE BASH", DESC="BASH | Glam Contest...")
            var lastSpace = extractedName.LastIndexOf(' ');
            if (lastSpace > 0 && lastSpace + 3 <= extractedName.Length)
            {
                var tailWord = extractedName[(lastSpace + 1)..];
                if (afterPrefix.StartsWith(tailWord, StringComparison.OrdinalIgnoreCase) &&
                    afterPrefix.Length > tailWord.Length)
                {
                    var remAfterTail = afterPrefix[tailWord.Length..].TrimStart();
                    if (remAfterTail.StartsWith('|') || remAfterTail.StartsWith('•') || remAfterTail.StartsWith('—'))
                    {
                        var trimmedTail = TrimOuterWrappers(remAfterTail[1..]);
                        if (CountAlphaNum(trimmedTail) >= 8)
                            return trimmedTail;
                    }
                }
            }

            return cleaned;
        }

        var afterNamePos = extractedName.Length;
        if (afterNamePos < afterPrefix.Length && char.IsLetterOrDigit(afterPrefix[afterNamePos]))
            return cleaned;

        // If the name opened with a marquee delimiter (e.g. ★DIV IDE★), require the matching closing
        // delimiter right after extractedName so a truncated name can never leave "IDE★" in Description.
        if (openingMarquee != '\0')
        {
            var checkPos = afterNamePos;
            while (checkPos < afterPrefix.Length && char.IsWhiteSpace(afterPrefix[checkPos]))
                checkPos++;

            if (checkPos >= afterPrefix.Length || afterPrefix[checkPos] != openingMarquee)
                return cleaned;

            afterNamePos = checkPos + 1;
        }

        var rest = afterPrefix[afterNamePos..].TrimStart(' ', '\t', '.', ',', ':', ';', '-', '–', '—', '|', '/', '!', '★', '☆', '♥', '♡', '☀', '•', '·', '」', '】', ']', ')', '}');
        try
        {
            rest = BareOpenStatusPrefixRegex.Replace(rest, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
        }

        rest = TrimOuterWrappers(rest);
        return CountAlphaNum(rest) >= 8 ? rest : cleaned;
    }

    private static void AddCleanedSegment(List<string> segments, string raw)
    {
        var cleaned = TrimOuterWrappers(MultiSpaceRegex.Replace(raw, " "));
        if (cleaned.Length < 2 || CountAlphaNum(cleaned) < 2)
            return;

        if (PureOpenStatusOnlyRegex.IsMatch(cleaned))
            return;

        segments.Add(cleaned);
    }

    private static string TrimOuterWrappers(string s)
    {
        if (string.IsNullOrEmpty(s))
            return string.Empty;

        var start = 0;
        var end = s.Length - 1;
        while (start <= end && IsOuterWrapperChar(s[start]))
            start++;
        while (end >= start && IsOuterWrapperChar(s[end]))
            end--;

        if (start > end)
            return string.Empty;

        var res = s[start..(end + 1)];

        // Unwrap balanced outer parentheses/brackets if the whole string is wrapped in them
        if (res.Length >= 4 &&
            ((res[0] == '(' && res[^1] == ')' && res.IndexOf(')', 1) == res.Length - 1) ||
             (res[0] == '[' && res[^1] == ']' && res.IndexOf(']', 1) == res.Length - 1)))
        {
            res = res[1..^1].Trim();
        }

        return res;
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

    private static bool IsOuterWrapperChar(char c) =>
        char.IsWhiteSpace(c) ||
        c is '|' or '│' or '-' or '–' or '—' or '•' or '·' or '★' or '☆' or '♥' or '♡'
            or '☀' or '☃' or '♦' or '♣' or '♪' or '♫' or '※' or '†' or '◇' or '>' or '<' or '=' or '/' or '@' or ':';

    private static bool IsLocationConnectorChar(char c) =>
        char.IsWhiteSpace(c) ||
        c is '-' or '–' or '—' or '/' or '|' or '│' or '>' or '<' or ',' or '.' or ':' or '@' or '•' or '·' or '★' or '☆' or '♥' or '♡' or '☀';

    private static (int Start, int End) ExpandDescSpanToWordBoundaries(
        string text,
        int start,
        int end,
        IReadOnlyList<DecodedSpan> nonDescSpans)
    {
        var lo = Math.Clamp(start, 0, text.Length);
        var hi = Math.Clamp(end, lo, text.Length);

        var minAllowed = 0;
        var maxAllowed = text.Length;
        for (var i = 0; i < nonDescSpans.Count; i++)
        {
            var sp = nonDescSpans[i];
            if (sp.End <= lo && sp.End > minAllowed)
                minAllowed = sp.End;
            if (sp.Start >= hi && sp.Start < maxAllowed)
                maxAllowed = sp.Start;
        }

        while (lo > minAllowed && IsWordContinuationLeft(text, lo - 1))
            lo--;

        while (hi < maxAllowed && IsWordContinuationRight(text, hi))
            hi++;

        return (lo, hi);
    }

    private static bool IsWordContinuationLeft(string text, int idx)
    {
        var c = text[idx];
        if (char.IsLetterOrDigit(c))
            return true;
        if (c is '-' or '\'' or '\u2019' && idx > 0 && char.IsLetterOrDigit(text[idx - 1]))
            return true;
        return false;
    }

    private static bool IsWordContinuationRight(string text, int idx)
    {
        var c = text[idx];
        if (char.IsLetterOrDigit(c))
            return true;
        if (c is '-' or '\'' or '\u2019' && idx + 1 < text.Length && char.IsLetterOrDigit(text[idx + 1]))
            return true;
        return false;
    }

    private static bool CanBridgeShortProseGap(
        string text,
        int gapStart,
        int gapEnd,
        IReadOnlyList<DecodedSpan> nonDescSpans)
    {
        if (gapStart < 0 || gapEnd > text.Length || gapEnd <= gapStart || gapEnd - gapStart > 24)
            return false;

        for (var i = 0; i < nonDescSpans.Count; i++)
        {
            var sp = nonDescSpans[i];
            if (sp.Start < gapEnd && sp.End > gapStart)
                return false;
        }

        for (var i = gapStart; i < gapEnd; i++)
        {
            var c = text[i];
            if (c is '|' or '│' or '\r' or '\n' or '•' or '★' or '☆' or '♥' or '♡' or '☀' or '♦' or '♣')
                return false;
        }

        return true;
    }

    private static bool IsOnlyWhitespaceOrInlineSep(string text, int start, int end)
    {
        if (start < 0 || end > text.Length || start > end)
            return false;

        for (var i = start; i < end; i++)
        {
            var c = text[i];
            if (!char.IsWhiteSpace(c) &&
                c is not ('|' or '│' or '/' or '-' or '–' or '—' or '•' or '·' or '†' or '◇' or '★' or '☆' or '♥' or '♡' or '☀' or ',' or ';' or ':' or '&' or '+'))
            {
                return false;
            }
        }

        return true;
    }

    private static void MarkRange(bool[] mask, int start, int end)
    {
        var lo = Math.Clamp(start, 0, mask.Length);
        var hi = Math.Clamp(end, lo, mask.Length);
        for (var i = lo; i < hi; i++)
            mask[i] = true;
    }

    private static int CountAlphaNum(string s)
    {
        var count = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsLetterOrDigit(s[i]))
                count++;
        }

        return count;
    }
}
