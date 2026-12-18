using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Parses messy FFXIV Party Finder housing addresses into canonical <see cref="VenueAddress"/> records.
/// </summary>
public static partial class LocationParser
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex UrlStripRegex = new(
        KeywordTagger.UrlPattern,
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TokenSplitRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled, RegexTimeout);

    // Pattern 1: Explicit Ward + Plot (handles arbitrary separators like †, →, │, /, |, ., •, spaces, or compact W27P13)
    private static readonly Regex WardPlotRegex = new(
        @"(?:(?:\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b)(?:[^\p{L}\p{N}]{1,10}(?:(?<sub>sub(?:div(?:ision)?)?)[^\p{L}\p{N}]{1,6})?|(?=[pP]))(?:\b(?:p(?:lot)?)\s*[:#\-]?\s*(?<p>\d{1,2})\b|\b(?<p>\d{1,2})(?:st|nd|rd|th)\s+plot\b))|" +
        @"(?:\b[wW](?<w>\d{1,2})[pP](?<p>\d{1,2})\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 2: Reversed Plot then Ward (e.g. P13 W16, P13 Sub W16, Plot 13 Ward 16)
    private static readonly Regex PlotWardRegex = new(
        @"\b(?:p(?:lot)?)\s*[:#\-]?\s*(?<p>\d{1,2})\b[^\p{L}\p{N}]{1,10}(?:(?<sub>sub(?:div(?:ision)?)?)[^\p{L}\p{N}]{1,6})?\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 3a: Ward + Named Apartment Building + Room/Apt (e.g. W16→Lily Hills Rm43Z, W2 · TOP · RM. 77)
    private static readonly Regex WardNamedBuildingAptRegex = new(
        @"(?:\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b)[^\p{L}\p{N}]{1,10}" +
        @"(?:(?<sub>sub(?:division)?|wing)[^\p{L}\p{N}]{1,10})?" +
        @"(?<bldg>topmast|top|lily\s*hills|lilyhills|lily|lh|sultana(?:'?s)?\s*breath|sultana|kobai\s*goten|kobaigoten|kobai|kg|ingleside|ingle)[^\p{L}\p{N}]{1,10}" +
        @"(?:(?<sub2>sub(?:division)?|wing)[^\p{L}\p{N}]{1,10})?" +
        @"(?:apt|apartment|ap|rm|room|#|a)\s*[\.:#\-]?\s*(?<a>\d{1,2})(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 3b: Standard Ward + Apartment (e.g. W9 Apt 12, W9 Sub Apt 4, W9 A12, 5th ward apt 22)
    private static readonly Regex WardAptRegex = new(
        @"(?:\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b)[^\p{L}\p{N}]{1,10}" +
        @"(?:(?<sub>sub(?:division)?|wing)[^\p{L}\p{N}]{1,10})?" +
        @"\b(?:apt|apartment|ap|a)\s*[\.:#\-]?\s*(?<a>\d{1,2})(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 3c: Ward + Subdivision shorthand apartment (e.g. "W14 s22", "W14S22", "W14 sub22", "W14 sub 22")
    private static readonly Regex WardSubAptRegex = new(
        @"(?:(?:\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b)[^\p{L}\p{N}]{1,10}(?:\bs[:#\-]?(?<a>\d{1,2})|\bsub(?:div(?:ision)?)?\s*[\.:#\-]?\s*(?<a>\d{1,2}))|" +
        @"\b[wW](?<w>\d{1,2})(?:[sS]|[sS][uU][bB])(?<a>\d{1,2}))" +
        @"(?![0-9])(?!\s*(?:am|pm|est|edt|et|pst|pdt|pt|cst|cdt|ct|mst|mdt|mt|gmt|utc|st|m\b|k\b|%|:))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 4: Optional FC Room / Private Chamber after plot (e.g. Rm 3, Room 4, FC Room 2)
    private static readonly Regex RoomRegex = new(
        @"\b(?:(?:fc\s*)?(?:room|rm|chamber|ch))\s*[\.:#\-]?\s*(?<r>\d{1,3})(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 5: Subdivision hint nearby
    private static readonly Regex SubdivisionRegex = new(
        @"\b(?:sub|subdivision|subdiv)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 6: Compact district + numeric pair (e.g. "Mist 9-5", "LB 6/33", "Shiro 16 13")
    private static readonly Regex DistrictNumericPairRegex = new(
        @"\b(?<dist>the\s+mist|mists?|lavender\s+beds?|lav\s+beds?|lavenderbeds?|lavbeds?|lavender|lav|lbeds?|lb|the\s+goblet|goblets?|gobs?|shirogane|shirog|shiro|empyreum|empyrium|empyrean|empyr|empy|emp)\b[^\p{L}\p{N}]{1,10}(?<w>\d{1,2})[^\p{L}\p{N}]{1,6}(?<p>\d{1,2})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 7: Ward-only fallback (e.g. "Gol/Gob/W16/Sub!") — accepted only when a known District is adjacent
    private static readonly Regex WardOnlyRegex = new(
        @"\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private sealed record AnchorMatch(
        int StartIndex,
        int Length,
        int Ward,
        int? Plot,
        int? Apartment,
        bool IsSubdivision,
        HousingDistrict? InlineDistrict = null,
        bool RequiresAdjacentDistrict = false);

    public static VenueAddress? Parse(
        string normalizedText,
        string? fallbackWorld = null,
        string? preferredRegion = null)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return null;

        // Replace URLs with spaces of identical length so indices stay aligned and domain words don't cause false positives.
        string scrubbed;
        try
        {
            scrubbed = UrlStripRegex.Replace(normalizedText, m => new string(' ', m.Length));
        }
        catch (RegexMatchTimeoutException)
        {
            scrubbed = normalizedText;
        }

        AnchorMatch? anchor;
        try
        {
            anchor = FindBestAnchor(scrubbed);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (anchor is null)
            return null;

        // Search around the ward/plot anchor for District and World
        var windowStart = Math.Max(0, anchor.StartIndex - 55);
        var windowEnd = Math.Min(scrubbed.Length, anchor.StartIndex + anchor.Length + 45);
        var beforeText = scrubbed[windowStart..anchor.StartIndex];
        var afterStart = Math.Min(scrubbed.Length, anchor.StartIndex + anchor.Length);
        var afterText = scrubbed[afterStart..windowEnd];

        var windowDistrict = FindDistrict(beforeText, afterText, out var matchedDistrictToken);
        var district = anchor.InlineDistrict ?? windowDistrict;

        if (anchor.RequiresAdjacentDistrict && district == HousingDistrict.Unknown)
            return null;

        // If district wasn't in the tight window, check the whole ad (ignoring URLs)
        if (district == HousingDistrict.Unknown)
            district = FindDistrict(scrubbed, string.Empty, out matchedDistrictToken);

        var worldInfo = FindWorld(beforeText, afterText, matchedDistrictToken, preferredRegion);
        var worldWasInferred = false;

        // If world wasn't in the local window, check the whole ad (exact/alias only without glued-suffix noise)
        if (worldInfo is null)
            worldInfo = FindWorld(scrubbed, string.Empty, matchedDistrictToken, preferredRegion, strictWholeScan: true);

        if (worldInfo is null && !string.IsNullOrWhiteSpace(fallbackWorld) &&
            WorldCatalog.TryGetExact(fallbackWorld, out var fb))
        {
            worldInfo = fb;
            worldWasInferred = true;
        }

        if (district == HousingDistrict.Unknown && worldInfo is null)
            return null;

        int? room = null;
        if (anchor.Plot is not null)
        {
            try
            {
                var roomMatch = RoomRegex.Match(afterText);
                if (roomMatch.Success && int.TryParse(roomMatch.Groups["r"].Value, out var r) && r is >= 1 and <= 512)
                    room = r;
            }
            catch (RegexMatchTimeoutException)
            {
                room = null;
            }
        }

        var isSub = anchor.IsSubdivision ||
                    SafeIsMatch(SubdivisionRegex, beforeText) ||
                    SafeIsMatch(SubdivisionRegex, afterText);

        return new VenueAddress
        {
            World = worldInfo?.Name ?? string.Empty,
            DataCenter = worldInfo?.DataCenter ?? string.Empty,
            Region = worldInfo?.Region ?? string.Empty,
            District = district,
            Ward = anchor.Ward,
            Plot = anchor.Plot,
            Apartment = anchor.Apartment,
            Room = room,
            IsSubdivision = isSub,
            WorldWasInferred = worldWasInferred,
        };
    }

    private static AnchorMatch? FindBestAnchor(string text)
    {
        // 1. Ward + Plot (highest confidence)
        foreach (Match m in WardPlotRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) &&
                int.TryParse(m.Groups["p"].Value, out var p) &&
                w is >= 1 and <= 30 &&
                p is >= 1 and <= 60)
            {
                return new AnchorMatch(m.Index, m.Length, w, p, null, m.Groups["sub"].Success);
            }
        }

        // 2. Reversed Plot + Ward
        foreach (Match m in PlotWardRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) &&
                int.TryParse(m.Groups["p"].Value, out var p) &&
                w is >= 1 and <= 30 &&
                p is >= 1 and <= 60)
            {
                return new AnchorMatch(m.Index, m.Length, w, p, null, m.Groups["sub"].Success);
            }
        }

        // 3a. Ward + Named Apartment Building + Room/Apt (e.g. "W16→Lily Hills Rm43Z", "W2 · TOP · RM. 77")
        foreach (Match m in WardNamedBuildingAptRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) &&
                int.TryParse(m.Groups["a"].Value, out var a) &&
                w is >= 1 and <= 30 &&
                a is >= 1 and <= 90)
            {
                var dist = MapApartmentBuilding(m.Groups["bldg"].Value);
                var isSub = m.Groups["sub"].Success || m.Groups["sub2"].Success;
                return new AnchorMatch(m.Index, m.Length, w, null, a, isSub, dist);
            }
        }

        // 3b. Standard Ward + Apartment
        foreach (Match m in WardAptRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) &&
                int.TryParse(m.Groups["a"].Value, out var a) &&
                w is >= 1 and <= 30 &&
                a is >= 1 and <= 90)
            {
                var isSub = m.Groups["sub"].Success;
                return new AnchorMatch(m.Index, m.Length, w, null, a, isSub);
            }
        }

        // 3c. Ward + Subdivision shorthand apartment (e.g. "W14 s22", "W14S22", "W14 sub22", "W14 sub 22")
        foreach (Match m in WardSubAptRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) &&
                int.TryParse(m.Groups["a"].Value, out var a) &&
                w is >= 1 and <= 30 &&
                a is >= 1 and <= 90)
            {
                return new AnchorMatch(m.Index, m.Length, w, null, a, true);
            }
        }

        // 4. District + bare numeric pair (e.g. "Mist 9-5")
        foreach (Match m in DistrictNumericPairRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) &&
                int.TryParse(m.Groups["p"].Value, out var p) &&
                w is >= 1 and <= 30 &&
                p is >= 1 and <= 60)
            {
                var dist = MapDistrictPhrase(m.Groups["dist"].Value);
                if (dist != HousingDistrict.Unknown)
                    return new AnchorMatch(m.Index, m.Length, w, p, null, false, dist);
            }
        }

        // 5. Ward-only fallback (requires adjacent District in local window)
        foreach (Match m in WardOnlyRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) && w is >= 1 and <= 30)
                return new AnchorMatch(m.Index, m.Length, w, null, null, false, RequiresAdjacentDistrict: true);
        }

        return null;
    }

    private static HousingDistrict MapApartmentBuilding(string bldg)
    {
        var lower = bldg.Trim().ToLowerInvariant();
        if (lower.StartsWith("top", StringComparison.Ordinal))
            return HousingDistrict.Mist;
        if (lower.StartsWith("lily", StringComparison.Ordinal) || lower == "lh")
            return HousingDistrict.LavenderBeds;
        if (lower.StartsWith("sultana", StringComparison.Ordinal))
            return HousingDistrict.Goblet;
        if (lower.StartsWith("kobai", StringComparison.Ordinal) || lower == "kg")
            return HousingDistrict.Shirogane;
        if (lower.StartsWith("ingle", StringComparison.Ordinal))
            return HousingDistrict.Empyreum;
        return HousingDistrict.Unknown;
    }

    private static HousingDistrict FindDistrict(string beforeText, string afterText, out string? matchedToken)
    {
        matchedToken = null;

        // Prefer closest token BEFORE the ward/plot anchor (scan right-to-left)
        var beforeTokens = Tokenize(beforeText);
        for (var i = beforeTokens.Length - 1; i >= 0; i--)
        {
            var d = MapDistrictToken(beforeTokens[i], i > 0 ? beforeTokens[i - 1] : null);
            if (d != HousingDistrict.Unknown)
            {
                matchedToken = beforeTokens[i];
                return d;
            }
        }

        // Fallback: closest token AFTER the ward/plot anchor (e.g. "chuculainn 16th ward p13 shiro")
        var afterTokens = Tokenize(afterText);
        for (var i = 0; i < afterTokens.Length; i++)
        {
            var d = MapDistrictToken(afterTokens[i], i > 0 ? afterTokens[i - 1] : null);
            if (d != HousingDistrict.Unknown)
            {
                matchedToken = afterTokens[i];
                return d;
            }
        }

        return HousingDistrict.Unknown;
    }

    private static HousingDistrict MapDistrictPhrase(string phrase)
    {
        var lower = phrase.Trim().ToLowerInvariant();
        if (lower.Contains("lavender") || lower.Contains("lav") || lower is "lb" or "lbed" or "lbeds")
            return HousingDistrict.LavenderBeds;
        if (lower.Contains("mist"))
            return HousingDistrict.Mist;
        if (lower.Contains("gob"))
            return HousingDistrict.Goblet;
        if (lower.Contains("shiro"))
            return HousingDistrict.Shirogane;
        if (lower.Contains("emp"))
            return HousingDistrict.Empyreum;
        return HousingDistrict.Unknown;
    }

    private static HousingDistrict MapDistrictToken(string token, string? prevToken)
    {
        var t = token.Trim().ToLowerInvariant();
        return t switch
        {
            "mist" or "mists" or "themist" or "topmast" => HousingDistrict.Mist,
            "lb" or "lbed" or "lbeds" or "lav" or "lavs" or "lavender" or "lavenderbed" or "lavenderbeds" or "lavbed" or "lavbeds" or "lilyhills" => HousingDistrict.LavenderBeds,
            "hills" when string.Equals(prevToken, "lily", StringComparison.OrdinalIgnoreCase) => HousingDistrict.LavenderBeds,
            "bed" or "beds" when string.Equals(prevToken, "lavender", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(prevToken, "lav", StringComparison.OrdinalIgnoreCase) => HousingDistrict.LavenderBeds,
            "gob" or "gobs" or "goblet" or "thegoblet" or "sultana" or "sultanas" or "sultanasbreath" => HousingDistrict.Goblet,
            "breath" when string.Equals(prevToken, "sultana", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(prevToken, "sultanas", StringComparison.OrdinalIgnoreCase) => HousingDistrict.Goblet,
            "shiro" or "shirog" or "shirogane" or "kugane" or "kobaigoten" => HousingDistrict.Shirogane,
            "goten" when string.Equals(prevToken, "kobai", StringComparison.OrdinalIgnoreCase) => HousingDistrict.Shirogane,
            "emp" or "empy" or "empyr" or "empyreum" or "empyrium" or "empyrean" or "ishgard" or "ingleside" => HousingDistrict.Empyreum,
            _ => MatchGluedDistrictSuffix(t),
        };
    }

    private static HousingDistrict MatchGluedDistrictSuffix(string lowerToken)
    {
        if (lowerToken.Length < 6)
            return HousingDistrict.Unknown;

        if (lowerToken.EndsWith("shirogane", StringComparison.Ordinal))
            return HousingDistrict.Shirogane;
        if (lowerToken.EndsWith("empyreum", StringComparison.Ordinal) ||
            lowerToken.EndsWith("empyrium", StringComparison.Ordinal) ||
            lowerToken.EndsWith("empyrean", StringComparison.Ordinal))
            return HousingDistrict.Empyreum;
        if (lowerToken.EndsWith("goblet", StringComparison.Ordinal))
            return HousingDistrict.Goblet;
        if (lowerToken.EndsWith("lavenderbeds", StringComparison.Ordinal) ||
            lowerToken.EndsWith("lavenderbed", StringComparison.Ordinal) ||
            lowerToken.EndsWith("lavbeds", StringComparison.Ordinal) ||
            lowerToken.EndsWith("lavbed", StringComparison.Ordinal) ||
            lowerToken.EndsWith("lavender", StringComparison.Ordinal))
            return HousingDistrict.LavenderBeds;

        return HousingDistrict.Unknown;
    }

    private static WorldInfo? FindWorld(
        string beforeText,
        string afterText,
        string? skipToken,
        string? preferredRegion,
        bool strictWholeScan = false)
    {
        // Prefer tokens closest to the anchor on the BEFORE side (right-to-left)
        var beforeTokens = Tokenize(beforeText);
        var skipConsumed = false;
        for (var i = beforeTokens.Length - 1; i >= 0; i--)
        {
            var tok = beforeTokens[i];
            if (!skipConsumed && skipToken is not null && string.Equals(tok, skipToken, StringComparison.OrdinalIgnoreCase))
            {
                skipConsumed = true;
                continue;
            }

            if (MapDistrictToken(tok, i > 0 ? beforeTokens[i - 1] : null) != HousingDistrict.Unknown)
                continue;

            if (strictWholeScan)
            {
                if (WorldCatalog.TryGetExact(tok, out var exact))
                    return exact;
            }
            else if (WorldCatalog.TryResolveToken(tok, out var resolved, allowGluedSuffix: true, preferredRegion: preferredRegion))
            {
                return resolved;
            }
        }

        // Check AFTER side (left-to-right)
        var afterTokens = Tokenize(afterText);
        for (var i = 0; i < afterTokens.Length; i++)
        {
            var tok = afterTokens[i];
            if (!skipConsumed && skipToken is not null && string.Equals(tok, skipToken, StringComparison.OrdinalIgnoreCase))
            {
                skipConsumed = true;
                continue;
            }

            if (MapDistrictToken(tok, i > 0 ? afterTokens[i - 1] : null) != HousingDistrict.Unknown)
                continue;

            if (strictWholeScan)
            {
                if (WorldCatalog.TryGetExact(tok, out var exact))
                    return exact;
            }
            else if (WorldCatalog.TryResolveToken(tok, out var resolved, allowGluedSuffix: true, preferredRegion: preferredRegion))
            {
                return resolved;
            }
        }

        return null;
    }

    private static string[] Tokenize(string text)
    {
        try
        {
            return TokenSplitRegex.Split(text).Where(s => s.Length > 0).ToArray();
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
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
