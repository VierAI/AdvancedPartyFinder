using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>One housing address found in a chat message, with its span in the ORIGINAL text (UTF-16 indices).</summary>
public readonly record struct HousingAddressSpan(
    int Start,
    int Length,
    string DisplayLabel,
    string LifestreamArgs,
    VenueAddress Address);

/// <summary>
/// Finds every travelable housing address in a chat message (deterministic parser only, no ONNX) and maps each
/// match back to exact UTF-16 character spans in the original, possibly stylized/boxed, text.
/// </summary>
public static class HousingAddressSpanFinder
{
    private static readonly Regex TokenRegex = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));

    private static readonly HashSet<string> AddressWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ward", "plot", "apt", "apartment", "sub", "subdivision", "subdiv", "wing", "room", "rm",
        "w", "p", "a", "s", "the", "secteur", "terrain", "bezirk",
    };

    /// <summary>Fast-path digit check: ASCII/Unicode digits plus FFXIV boxed/outlined PUA digits.</summary>
    public static bool HasDigit(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp is >= '0' and <= '9')
                return true;
            if (cp is >= 0xE08F and <= 0xE0AE) // FFXIV boxed numbers 0-31
                return true;
            if (cp is >= 0xE060 and <= 0xE069) // FFXIV outlined numbers 0-9
                return true;
            if (Rune.IsDigit(rune))
                return true;
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.OtherNumber)
                return true;
        }

        return false;
    }

    public static List<HousingAddressSpan> Find(string? text, string? fallbackWorld = null)
    {
        var results = new List<HousingAddressSpan>();
        if (string.IsNullOrWhiteSpace(text) || !HasDigit(text))
            return results;

        try
        {
            FindCore(text, fallbackWorld, results);
        }
        catch (Exception)
        {
            results.Clear();
        }

        return results;
    }

    private static void FindCore(string text, string? fallbackWorld, List<HousingAddressSpan> results)
    {
        var map = MappedNormalizer.Normalize(text);
        var norm = map.Text;
        if (norm.Length == 0)
            return;

        var scrubbed = LocationParser.ScrubUrls(norm);
        var anchors = LocationParser.FindAllAnchors(scrubbed);
        if (anchors.Count == 0)
            return;

        string? preferredRegion = null;
        string? homeRegion = null;
        if (!string.IsNullOrWhiteSpace(fallbackWorld) && WorldCatalog.TryGetExact(fallbackWorld.Trim(), out var fb) && fb is not null)
        {
            preferredRegion = fb.Region;
            homeRegion = fb.Region;
        }

        // Parse each anchor's segment once.
        var tokens = Tokenize(scrubbed);
        var segments = ComputeSegments(anchors, tokens, scrubbed);
        var parsed = new List<VenueAddress?>();
        for (var i = 0; i < anchors.Count; i++)
        {
            var (segStart, segEnd) = segments[i];
            segments.Add((segStart, segEnd));
            parsed.Add(LocationParser.Parse(scrubbed[segStart..segEnd], fallbackWorld, preferredRegion));
        }

        // If the caller gave no usable fallback world, and the message names exactly one world explicitly,
        // use that world for addresses that omitted theirs (e.g. "mist w4 p12 ... balmung shi w16 p5").
        if (homeRegion is null && anchors.Count > 1)
        {
            var explicitWorlds = parsed
                .Where(p => p is not null && !p.WorldWasInferred && !string.IsNullOrWhiteSpace(p!.World))
                .Select(p => p!.World)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (explicitWorlds.Count == 1)
            {
                fallbackWorld = explicitWorlds[0];
                preferredRegion = WorldCatalog.GetRegionForWorld(fallbackWorld);
                for (var i = 0; i < anchors.Count; i++)
                {
                    if (parsed[i] is null || string.IsNullOrWhiteSpace(parsed[i]?.World))
                        parsed[i] = LocationParser.Parse(scrubbed[segments[i].Start..segments[i].End], fallbackWorld, preferredRegion);
                }
            }
        }

        for (var i = 0; i < anchors.Count; i++)
        {
            var anchor = anchors[i];
            var aStart = anchor.StartIndex;
            var aEnd = anchor.StartIndex + anchor.Length;

            var (segStart, segEnd) = segments[i];
            var address = parsed[i];
            if (address is null || address.District == HousingDistrict.Unknown || !address.IsNavigable)
                continue;

            if (homeRegion is not null && !WorldCatalog.CanTravelBetweenRegions(homeRegion, address.Region))
                continue;

            var args = address.ToLifestreamArguments();
            if (string.IsNullOrWhiteSpace(args))
                continue;

            // Expand the span over adjacent world/district/address tokens inside this segment.
            var spanStart = aStart;
            var spanEnd = aEnd;
            for (var t = tokens.Count - 1; t >= 0; t--)
            {
                var tok = tokens[t];
                if (tok.End > spanStart || tok.Start < segStart)
                    continue;
                if (tok.End < spanStart && !OnlySeparators(scrubbed, tok.End, spanStart))
                    break;
                if (IsAddressToken(tok.Text, address, preferredRegion))
                    spanStart = tok.Start;
                else
                    break;
            }

            for (var t = 0; t < tokens.Count; t++)
            {
                var tok = tokens[t];
                if (tok.Start < spanEnd || tok.End > segEnd)
                    continue;
                if (tok.Start > spanEnd && !OnlySeparators(scrubbed, spanEnd, tok.Start))
                    break;
                if (IsAddressToken(tok.Text, address, preferredRegion))
                    spanEnd = tok.End;
                else
                    break;
            }

            var (origStart, origEnd) = map.ToOriginalSpan(spanStart, spanEnd);
            if (origStart < 0 || origEnd > text.Length || origEnd <= origStart)
                continue;

            // Never split a surrogate pair.
            if (origStart > 0 && char.IsLowSurrogate(text[origStart]) && char.IsHighSurrogate(text[origStart - 1]))
                origStart--;
            if (origEnd < text.Length && char.IsLowSurrogate(text[origEnd]) && char.IsHighSurrogate(text[origEnd - 1]))
                origEnd++;

            if (results.Count > 0)
            {
                var prev = results[^1];
                if (origStart < prev.Start + prev.Length)
                    continue;
            }

            results.Add(new HousingAddressSpan(origStart, origEnd - origStart, BuildLabel(address), args, address));
        }
    }

    /// <summary>
    /// Splits the text into one segment per anchor. In the gap between two anchors, a trailing run of
    /// world/district tokens directly before the next anchor goes to the next anchor, a leading run directly
    /// after the previous anchor goes to the previous one, and the rest of the gap is split in the middle.
    /// </summary>
    private static List<(int Start, int End)> ComputeSegments(List<HousingAnchorInfo> anchors, List<Tok> tokens, string text)
    {
        var cuts = new int[Math.Max(0, anchors.Count - 1)];
        for (var i = 0; i + 1 < anchors.Count; i++)
        {
            var gapStart = anchors[i].StartIndex + anchors[i].Length;
            var gapEnd = anchors[i + 1].StartIndex;
            var gap = tokens.Where(t => t.Start >= gapStart && t.End <= gapEnd).ToList();

            // Leading run attached to previous anchor.
            var lead = 0;
            var cursor = gapStart;
            while (lead < gap.Count && OnlySeparators(text, cursor, gap[lead].Start) && IsLocatorToken(gap[lead].Text))
            {
                cursor = gap[lead].End;
                lead++;
            }

            // Trailing run attached to next anchor.
            var trail = gap.Count;
            cursor = gapEnd;
            while (trail > 0 && OnlySeparators(text, gap[trail - 1].End, cursor) && IsLocatorToken(gap[trail - 1].Text))
            {
                cursor = gap[trail - 1].Start;
                trail--;
            }

            int cut;
            if (trail <= lead)
            {
                // Runs collide (e.g. "w4 p12 mist w16 p5"): give the shared tokens to the previous anchor.
                cut = lead < gap.Count ? gap[lead].Start : gapEnd;
                if (lead == 0 && trail == 0)
                    cut = (gapStart + gapEnd) / 2;
            }
            else if (lead == 0 && trail == gap.Count)
            {
                cut = gapStart;
            }
            else
            {
                var lo = lead < gap.Count ? gap[lead].Start : gapEnd;
                var hi = trail > 0 ? gap[trail - 1].End : gapStart;
                cut = trail < gap.Count ? gap[trail].Start : gapEnd;
                if (lead == 0 && trail > 0 && hi < lo)
                    cut = gap[trail].Start;
            }

            cuts[i] = Math.Clamp(cut, gapStart, gapEnd);
        }

        var result = new List<(int Start, int End)>();
        for (var i = 0; i < anchors.Count; i++)
        {
            var start = i == 0 ? 0 : cuts[i - 1];
            var end = i == anchors.Count - 1 ? text.Length : cuts[i];
            result.Add((start, end));
        }

        return result;
    }

    private static bool IsLocatorToken(string tok)
    {
        var lower = tok.ToLowerInvariant();
        if (lower is "mist" or "mists" or "lavender" or "lav" or "lb" or "lbs" or "beds" or "goblet" or "gob" or "shirogane" or "shiro" or "shir" or "shi" or "empyreum" or "emp" or "empy" or "sub" or "subdivision")
            return true;
        if (lower.Length >= 4 && ("shirogane".StartsWith(lower, StringComparison.Ordinal) || "empyreum".StartsWith(lower, StringComparison.Ordinal) || "lavender".StartsWith(lower, StringComparison.Ordinal) || "goblet".StartsWith(lower, StringComparison.Ordinal)))
            return true;
        return WorldCatalog.TryResolveToken(tok, out var w, allowGluedSuffix: true) && w is not null;
    }

    private static string BuildLabel(VenueAddress a)
    {
        var sb = new StringBuilder();
        sb.Append(a.World).Append(" · ").Append(a.DistrictDisplayName).Append(" W").Append(a.Ward);
        if (a.Plot is > 0)
        {
            sb.Append(" P").Append(a.Plot);
            if (a.Room is > 0)
                sb.Append(" Rm").Append(a.Room);
        }
        else if (a.Apartment is > 0)
        {
            sb.Append(a.IsSubdivision ? " Sub" : string.Empty).Append(" (Apt ").Append(a.Apartment).Append(')');
        }
        else if (a.IsSubdivision)
        {
            sb.Append(" (Sub)");
        }

        return sb.ToString();
    }

    private readonly record struct Tok(int Start, int End, string Text);

    private static List<Tok> Tokenize(string s)
    {
        var list = new List<Tok>();
        try
        {
            foreach (Match m in TokenRegex.Matches(s))
                list.Add(new Tok(m.Index, m.Index + m.Length, m.Value));
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return list;
    }

    private static bool OnlySeparators(string s, int from, int to)
    {
        if (to - from > 6)
            return false;
        for (var i = from; i < to; i++)
        {
            var c = s[i];
            if (char.IsLetterOrDigit(c) || c is '|' or '\n')
                return false;
        }

        return true;
    }

    private static bool IsAddressToken(string tok, VenueAddress address, string? preferredRegion)
    {
        var lower = tok.ToLowerInvariant();
        if (AddressWords.Contains(lower))
            return true;

        // Ward/plot markers glued to numbers, e.g. "w4", "p12", "w16s30", "4th".
        if (Regex.IsMatch(lower, @"^(?:w|p|a|s|sub|apt|ward|plot)?\d{1,3}(?:st|nd|rd|th|s\d{1,2}|p\d{1,2})?$", RegexOptions.None, TimeSpan.FromMilliseconds(50)))
            return true;

        if (lower is "mist" or "mists" or "lavender" or "lav" or "lb" or "lbs" or "beds" or "goblet" or "gob" or "shirogane" or "shiro" or "shir" or "shi" or "empyreum" or "emp" or "empy")
            return true;

        if (MapDistrictSafe(lower))
            return true;

        if (string.Equals(tok, address.World, StringComparison.OrdinalIgnoreCase))
            return true;

        if (WorldCatalog.TryResolveToken(tok, out var w, allowGluedSuffix: true, preferredRegion: preferredRegion) && w is not null &&
            string.Equals(w.Name, address.World, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool MapDistrictSafe(string lower)
    {
        // District words of 4+ letters that prefix a district name, plus glued world+district tokens.
        if (lower.Length >= 4 && ("shirogane".StartsWith(lower, StringComparison.Ordinal) || "empyreum".StartsWith(lower, StringComparison.Ordinal) || "lavender".StartsWith(lower, StringComparison.Ordinal) || "goblet".StartsWith(lower, StringComparison.Ordinal)))
            return true;
        return false;
    }
}

