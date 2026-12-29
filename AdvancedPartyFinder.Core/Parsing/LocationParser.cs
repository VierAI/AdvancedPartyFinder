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

    private static readonly Regex DynamisRaffleWorldRegex = new(
        @"\b(?:dynamis|dyna|dyn)\b[^\p{L}\p{N}]{1,6}\braffle\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ExplicitDataCenterRegex = new(
        @"\b(?<dc>aether|aeth|primal|prim|crystal|crys|dynamis|dyna|dyn|chaos|light|materia|elemental|gaia|mana|meteor)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    internal static string? TryExtractExplicitDataCenter(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            var m = ExplicitDataCenterRegex.Match(text);
            if (!m.Success)
                return null;

            return m.Groups["dc"].Value.ToLowerInvariant() switch
            {
                "aether" or "aeth" => "Aether",
                "primal" or "prim" => "Primal",
                "crystal" or "crys" => "Crystal",
                "dynamis" or "dyna" or "dyn" => "Dynamis",
                "chaos" => "Chaos",
                "light" => "Light",
                "materia" => "Materia",
                "elemental" => "Elemental",
                "gaia" => "Gaia",
                "mana" => "Mana",
                "meteor" => "Meteor",
                _ => null,
            };
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static readonly Regex TokenSplitRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled, RegexTimeout);

    // Pattern 1: Explicit Ward + Plot (EN + FR Secteur/Terrain + DE Bezirk/Grundstück, or compact W27P13)
    private static readonly Regex WardPlotRegex = new(
        @"(?:(?:\b(?:w(?:ard)?|sect(?:eur)?\.?|bez(?:irk)?\.?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th|e|er|ème)\s+(?:ward|secteur|bezirk)\b)(?:[^\p{L}\p{N}]{1,10}(?:(?<sub>sub(?:div(?:ision)?)?|annexe|erweiterung)[^\p{L}\p{N}]{1,6})?|(?=[pP]))(?:\b(?:p(?:lot)?|terr(?:ain)?\.?|grundst(?:ü|ue)ck)\s*[:#\-]?\s*(?<p>\d{1,2})\b|\b(?<p>\d{1,2})(?:st|nd|rd|th)\s+plot\b))|" +
        @"(?:\b[wW](?<w>\d{1,2})[pP](?<p>\d{1,2})\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 2: Reversed Plot then Ward (EN + FR + DE)
    private static readonly Regex PlotWardRegex = new(
        @"\b(?:p(?:lot)?|terr(?:ain)?\.?|grundst(?:ü|ue)ck)\s*[:#\-]?\s*(?<p>\d{1,2})\b[^\p{L}\p{N}]{1,10}(?:(?<sub>sub(?:div(?:ision)?)?|annexe|erweiterung)[^\p{L}\p{N}]{1,6})?\b(?:w(?:ard)?|sect(?:eur)?\.?|bez(?:irk)?\.?)\s*[:#\-]?\s*(?<w>\d{1,2})\b",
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

    // Pattern 3b: Standard Ward + Apartment (EN + FR Appartement + DE Wohnung)
    private static readonly Regex WardAptRegex = new(
        @"(?:\b(?:w(?:ard)?|sect(?:eur)?\.?|bez(?:irk)?\.?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b)[^\p{L}\p{N}]{1,10}" +
        @"(?:(?<sub>sub(?:division)?|wing|annexe|erweiterung)[^\p{L}\p{N}]{1,10})?" +
        @"\b(?:apt|apartment|appart(?:ement)?|wohnung|whg|ap|a)\s*[\.:#\-]?\s*(?<a>\d{1,2})(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 3c: Ward + Subdivision shorthand apartment (e.g. "W14 s22", "W14S22", "W14 sub22", "W14 sub 22")
    private static readonly Regex WardSubAptRegex = new(
        @"(?:(?:\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b)[^\p{L}\p{N}]{1,10}(?:\bs[:#\-]?(?<a>\d{1,2})|\bsub(?:div(?:ision)?)?\s*[\.:#\-]?\s*(?<a>\d{1,2}))|" +
        @"\b[wW](?<w>\d{1,2})(?:[sS]|[sS][uU][bB])(?<a>\d{1,2}))" +
        @"(?![0-9])(?!\s*(?:am|pm|est|edt|et|pst|pdt|pt|cst|cdt|ct|mst|mdt|mt|gmt|utc|st|m\b|k\b|%|:))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 4: Optional FC Room / Private Chamber after plot (EN + FR Chambre + DE Zimmer + JP 号室)
    private static readonly Regex RoomRegex = new(
        @"\b(?:(?:fc\s*)?(?:room|rm|chamber|ch|chambre|zimmer))\s*[\.:#\-]?\s*(?<r>\d{1,3})(?![0-9])|(?:個室|FC個室)\s*(?<r>\d{1,3})\s*号室?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 5: Subdivision hint nearby (EN + FR Annexe + DE Erweiterung + JP 拡張街)
    private static readonly Regex SubdivisionRegex = new(
        @"\b(?:sub|subdivision|subdiv|annexe|erweiterung)\b|拡張街?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 5b: Japanese housing ward+plot / ward+apartment (e.g. "ミスト12区30番地", "ゴブ第5区拡張街アパルトメント2号室", "ラベ8-45")
    private static readonly Regex JpWardAddressRegex = new(
        @"(?:第)?(?<w>30|[12][0-9]|[1-9])\s*区(?:\s*(?<sub>拡張街?))?(?:\s*[-/・]?\s*(?<p>60|[1-5][0-9]|[1-9])\s*番地?|\s*(?:アパルトメント|アパ|トップマスト|リリーヒルズ|ナナモ大風車|紅梅御殿|イングルサイド)(?:\s*(?<sub2>拡張街?))?\s*(?<a>90|[1-8][0-9]|[1-9])\s*号室?)?",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex JpDistrictCompactPairRegex = new(
        @"(?<dist>ミスト(?:・?ヴィレッジ)?|ラベンダーベッド|ラベ|ゴブレットビュート|ゴブ|シロガネ|エンピレアム|エンピ)\s*(?<w>30|[12][0-9]|[1-9])\s*[-ー]\s*(?<p>60|[1-5][0-9]|[1-9])(?![0-9])",
        RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 6: Compact district + numeric pair (e.g. "Mist 9-5", "LB 6/33", "Lavebeds 9-5", "Lave beds 6/33", "Shiro 16 13")
    private static readonly Regex DistrictNumericPairRegex = new(
        @"\b(?<dist>(?:the\s+)?(?:mists?|(?:lav(?:e(?:n(?:d(?:e(?:r)?)?)?)?)?|lavan(?:d(?:e(?:r)?)?)?)(?:\s*beds?)?|lbeds?|lbs?|gob(?:le(?:ts?)?|s)?|shi(?:r(?:o(?:g(?:a(?:n(?:e)?)?)?)?)?)?|emp(?:y(?:r(?:e(?:u(?:m)?|a(?:n)?)?|i(?:u(?:m)?)?)?)?)?))\b[^\p{L}\p{N}]{1,10}(?<w>\d{1,2})[^\p{L}\p{N}]{1,6}(?<p>\d{1,2})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 6b: District + bare ward + explicit Plot (e.g. "Gob 28 P5", "BalGob28 P5", "ser gob 12 p30", "FaeMist14 P9")
    private static readonly Regex DistrictBareWardPlotRegex = new(
        @"(?<wd>[A-Za-z]{2,22})[^\p{L}\p{N}]{0,4}(?<w>30|[12][0-9]|[1-9])\b[^\p{L}\p{N}]{1,8}(?:\b[pP](?:lot)?\s*[:#\-]?\s*(?<p>60|[1-5][0-9]|[1-9])\b|\b(?<a>apt|apartment)\s*[:#\-]?\s*(?<an>90|[1-8][0-9]|[1-9])\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 7: Ward-only fallback (e.g. "Gol/Gob/W16/Sub!", "Sera, Mist, Ward 6 Beach") — accepted only when a known District is adjacent
    private static readonly Regex WardOnlyRegex = new(
        @"\b(?:w(?:ard)?)\s*[:#\-]?\s*(?<w>\d{1,2})\b|\b(?<w>\d{1,2})(?:st|nd|rd|th)\s+ward\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Pattern 7b: District + bare ward number + outdoor ward landmark (e.g. "Mist 6 Beach", "Shirogane 12 Hot Springs")
    private static readonly Regex DistrictBareWardLandmarkRegex = new(
        @"\b(?<dist>(?:the\s+)?(?:mists?|(?:lav(?:e(?:n(?:d(?:e(?:r)?)?)?)?)?|lavan(?:d(?:e(?:r)?)?)?)(?:\s*beds?)?|lbeds?|lbs?|gob(?:le(?:ts?)?|s)?|shi(?:r(?:o(?:g(?:a(?:n(?:e)?)?)?)?)?)?|emp(?:y(?:r(?:e(?:u(?:m)?|a(?:n)?)?|i(?:u(?:m)?)?)?)?)?))\b[^\p{L}\p{N}]{1,8}(?:w(?:ard)?\s*[:#\-]?\s*)?(?<w>30|[12][0-9]|[1-9])\b[^\p{L}\p{N}]{1,8}(?<lm>(?:north|south|east|west|hidden|private)\s+beach|beach|shore|shoreline|docks?|pier|boardwalk|brimming\s+heart|amphitheat(?:re|er)|plaza|courtyard|hot\s+springs?|onsen|pool|waterfall|gazebo|windmill|lighthouse)\b",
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
        bool RequiresAdjacentDistrict = false,
        WorldInfo? InlineWorld = null);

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
            return TryParseOutdoorEventLocation(scrubbed, fallbackWorld, preferredRegion);

        // Search around the ward/plot anchor for District and World
        var windowStart = Math.Max(0, anchor.StartIndex - 55);
        var windowEnd = Math.Min(scrubbed.Length, anchor.StartIndex + anchor.Length + 45);
        var beforeText = scrubbed[windowStart..anchor.StartIndex];
        var afterStart = Math.Min(scrubbed.Length, anchor.StartIndex + anchor.Length);
        var afterText = scrubbed[afterStart..windowEnd];

        var windowDistrict = FindDistrict(beforeText, afterText, out var matchedDistrictToken);
        var district = anchor.InlineDistrict ?? windowDistrict;

        WorldInfo? gluedWorld = null;
        if (district == HousingDistrict.Unknown &&
            TryFindGluedWorldAndDistrict(beforeText, afterText, preferredRegion, out gluedWorld, out var gluedDistrict, out var gluedToken))
        {
            district = gluedDistrict;
            matchedDistrictToken = gluedToken;
        }

        if (anchor.RequiresAdjacentDistrict && district == HousingDistrict.Unknown)
            return null;

        // If district wasn't in the tight window, check the whole ad (ignoring URLs)
        if (district == HousingDistrict.Unknown)
            district = FindDistrict(scrubbed, string.Empty, out matchedDistrictToken);

        var worldInfo = anchor.InlineWorld ?? gluedWorld ?? FindWorld(beforeText, afterText, matchedDistrictToken, preferredRegion);
        var worldWasInferred = false;

        // If district matched via glued suffix earlier (e.g. "FaerieGoblet") and worldInfo is still null, extract the world prefix
        if (worldInfo is null && matchedDistrictToken is not null &&
            TrySplitGluedWorldAndDistrict(matchedDistrictToken, preferredRegion, out var splitWorld, out _))
        {
            worldInfo = splitWorld;
        }

        // Contextual Dynamis + "Raffle" shorthand (e.g. "DYN, RAFFLE, GOB, W1 P43" -> Rafflesia)
        if (worldInfo is null && SafeIsMatch(DynamisRaffleWorldRegex, $"{beforeText} {afterText}") &&
            WorldCatalog.TryGetExact("Rafflesia", out var rafflesia))
        {
            worldInfo = rafflesia;
        }

        // If world wasn't in the local window, check the whole ad (exact/alias only without glued-suffix noise)
        if (worldInfo is null)
            worldInfo = FindWorld(scrubbed, string.Empty, matchedDistrictToken, preferredRegion, strictWholeScan: true);

        if (worldInfo is null && !string.IsNullOrWhiteSpace(fallbackWorld) &&
            WorldCatalog.TryGetExact(fallbackWorld, out var fb) && fb is not null)
        {
            // Never infer a fallback world from a different Data Center if the ad explicitly names another DC (e.g. "DYN" while shouter is on Primal/Behemoth)
            var explicitDc = TryExtractExplicitDataCenter($"{beforeText} {afterText}") ?? TryExtractExplicitDataCenter(scrubbed);
            if (string.IsNullOrEmpty(explicitDc) || string.Equals(explicitDc, fb.DataCenter, StringComparison.OrdinalIgnoreCase))
            {
                worldInfo = fb;
                worldWasInferred = true;
            }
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

        string? wardLandmark = null;
        if (anchor.Plot is null && anchor.Apartment is null)
        {
            var anchorSlice = scrubbed.Substring(anchor.StartIndex, Math.Min(anchor.Length, scrubbed.Length - anchor.StartIndex));
            wardLandmark = OutdoorLocationCatalog.TryFindWardLandmark($"{anchorSlice} {afterText}")
                           ?? OutdoorLocationCatalog.TryFindWardLandmark(beforeText);
        }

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
            Landmark = wardLandmark,
        };
    }

    private static VenueAddress? TryParseOutdoorEventLocation(
        string scrubbed,
        string? fallbackWorld,
        string? preferredRegion)
    {
        var spot = OutdoorLocationCatalog.TryFindOutdoorSpot(scrubbed);
        if (spot is null)
            return null;

        var winStart = Math.Max(0, spot.Index - 50);
        var winEnd = Math.Min(scrubbed.Length, spot.Index + spot.Length + 45);
        var before = scrubbed[winStart..spot.Index];
        var afterStart = Math.Min(scrubbed.Length, spot.Index + spot.Length);
        var after = scrubbed[afterStart..winEnd];

        var worldInfo = FindWorld(before, after, null, preferredRegion)
                        ?? FindWorld(scrubbed, string.Empty, null, preferredRegion, strictWholeScan: true);
        var worldWasInferred = false;

        if (worldInfo is null && !string.IsNullOrWhiteSpace(fallbackWorld) &&
            WorldCatalog.TryGetExact(fallbackWorld, out var fb) && fb is not null)
        {
            // When inferring the world from the shouter, require an event/venue/schedule signal
            if (!OutdoorLocationCatalog.HasEventOrVenueSignal(scrubbed) &&
                ScheduleParser.Parse(scrubbed) is null)
            {
                return null;
            }

            worldInfo = fb;
            worldWasInferred = true;
        }

        if (worldInfo is null)
            return null;

        return new VenueAddress
        {
            World = worldInfo.Name,
            DataCenter = worldInfo.DataCenter,
            Region = worldInfo.Region,
            District = HousingDistrict.Unknown,
            Ward = 0,
            WorldWasInferred = worldWasInferred,
            OutdoorLocationName = spot.DisplayName,
            LifestreamAetheryte = spot.LifestreamAetheryte,
        };
    }

    /// <summary>
    /// Enumerates every ward/plot/apartment anchor in <paramref name="text"/> (all pattern families),
    /// de-duplicated so overlapping anchors keep the highest-priority (lowest priority number) match.
    /// Used by <see cref="HousingAddressSpanFinder"/> for multi-address chat parsing.
    /// </summary>
    internal static List<HousingAnchorInfo> FindAllAnchors(string text)
    {
        var found = new List<(int Priority, AnchorMatch Anchor)>();

        void Add(int priority, Match m, int w, int? p, int? a, bool sub, HousingDistrict? inline = null, bool requiresDistrict = false, WorldInfo? inlineWorld = null)
            => found.Add((priority, new AnchorMatch(m.Index, m.Length, w, p, a, sub, inline, requiresDistrict, inlineWorld)));

        foreach (Match m in WardPlotRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && int.TryParse(m.Groups["p"].Value, out var p) && w is >= 1 and <= 30 && p is >= 1 and <= 60)
                Add(1, m, w, p, null, m.Groups["sub"].Success);

        foreach (Match m in PlotWardRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && int.TryParse(m.Groups["p"].Value, out var p) && w is >= 1 and <= 30 && p is >= 1 and <= 60)
                Add(2, m, w, p, null, m.Groups["sub"].Success);

        foreach (Match m in WardNamedBuildingAptRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && int.TryParse(m.Groups["a"].Value, out var a) && w is >= 1 and <= 30 && a is >= 1 and <= 90)
                Add(3, m, w, null, a, m.Groups["sub"].Success || m.Groups["sub2"].Success, MapApartmentBuilding(m.Groups["bldg"].Value));

        foreach (Match m in WardAptRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && int.TryParse(m.Groups["a"].Value, out var a) && w is >= 1 and <= 30 && a is >= 1 and <= 90)
                Add(4, m, w, null, a, m.Groups["sub"].Success);

        foreach (Match m in WardSubAptRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && int.TryParse(m.Groups["a"].Value, out var a) && w is >= 1 and <= 30 && a is >= 1 and <= 90)
                Add(5, m, w, null, a, true);

        foreach (Match m in DistrictNumericPairRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && int.TryParse(m.Groups["p"].Value, out var p) && w is >= 1 and <= 30 && p is >= 1 and <= 60)
            {
                var dist = MapDistrictPhrase(m.Groups["dist"].Value);
                if (dist != HousingDistrict.Unknown)
                    Add(6, m, w, p, null, false, dist);
            }

        foreach (Match m in DistrictBareWardPlotRegex.Matches(text))
        {
            if (!int.TryParse(m.Groups["w"].Value, out var w) || w is < 1 or > 30)
                continue;
            int? p = null;
            int? a = null;
            if (m.Groups["p"].Success && int.TryParse(m.Groups["p"].Value, out var pv) && pv is >= 1 and <= 60)
                p = pv;
            else if (m.Groups["an"].Success && int.TryParse(m.Groups["an"].Value, out var av) && av is >= 1 and <= 90)
                a = av;
            if (p is null && a is null)
                continue;
            var wd = m.Groups["wd"].Value;
            WorldInfo? inlineWorld = null;
            var dist = MapSimpleDistrictToken(wd.Trim().ToLowerInvariant());
            if (dist == HousingDistrict.Unknown && TrySplitGluedWorldAndDistrict(wd, null, out inlineWorld, out var gluedDist))
                dist = gluedDist;
            if (dist != HousingDistrict.Unknown)
                Add(7, m, w, p, a, false, dist, inlineWorld: inlineWorld);
        }

        foreach (Match m in JpWardAddressRegex.Matches(text))
        {
            if (!int.TryParse(m.Groups["w"].Value, out var w) || w is < 1 or > 30)
                continue;
            int? p = null;
            int? a = null;
            if (m.Groups["p"].Success && int.TryParse(m.Groups["p"].Value, out var pv) && pv is >= 1 and <= 60)
                p = pv;
            else if (m.Groups["a"].Success && int.TryParse(m.Groups["a"].Value, out var av) && av is >= 1 and <= 90)
                a = av;
            Add(8, m, w, p, a, m.Groups["sub"].Success || m.Groups["sub2"].Success, requiresDistrict: p is null && a is null);
        }

        foreach (Match m in JpDistrictCompactPairRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && int.TryParse(m.Groups["p"].Value, out var p) && w is >= 1 and <= 30 && p is >= 1 and <= 60)
            {
                var dist = MapJpDistrictSubstring(m.Groups["dist"].Value);
                if (dist != HousingDistrict.Unknown)
                    Add(9, m, w, p, null, false, dist);
            }

        foreach (Match m in WardOnlyRegex.Matches(text))
            if (int.TryParse(m.Groups["w"].Value, out var w) && w is >= 1 and <= 30)
                Add(10, m, w, null, null, false, requiresDistrict: true);

        // Highest priority first, then earliest; drop anything overlapping an already-kept anchor.
        var kept = new List<(int Priority, AnchorMatch Anchor)>();
        foreach (var cand in found.OrderBy(f => f.Priority).ThenBy(f => f.Anchor.StartIndex))
        {
            var cs = cand.Anchor.StartIndex;
            var ce = cs + cand.Anchor.Length;
            if (kept.Any(k => cs < k.Anchor.StartIndex + k.Anchor.Length && k.Anchor.StartIndex < ce))
                continue;
            kept.Add(cand);
        }

        return kept
            .OrderBy(k => k.Anchor.StartIndex)
            .Select(k => new HousingAnchorInfo(k.Anchor.StartIndex, k.Anchor.Length, k.Anchor.InlineDistrict))
            .ToList();
    }

    internal static string ScrubUrls(string normalizedText)
    {
        try
        {
            return UrlStripRegex.Replace(normalizedText, m => new string(' ', m.Length));
        }
        catch (RegexMatchTimeoutException)
        {
            return normalizedText;
        }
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

        // 4b. Glued or separated District + bare ward + explicit Plot/Apt (e.g. "BalGob28 P5", "ser gob 12 p30", "FaeMist14 P9")
        foreach (Match m in DistrictBareWardPlotRegex.Matches(text))
        {
            if (!int.TryParse(m.Groups["w"].Value, out var w) || w is < 1 or > 30)
                continue;

            int? p = null;
            int? a = null;
            if (m.Groups["p"].Success && int.TryParse(m.Groups["p"].Value, out var pv) && pv is >= 1 and <= 60)
                p = pv;
            else if (m.Groups["an"].Success && int.TryParse(m.Groups["an"].Value, out var av) && av is >= 1 and <= 90)
                a = av;

            if (p is null && a is null)
                continue;

            var wd = m.Groups["wd"].Value;
            WorldInfo? inlineWorld = null;
            var dist = MapSimpleDistrictToken(wd.Trim().ToLowerInvariant());
            if (dist == HousingDistrict.Unknown && TrySplitGluedWorldAndDistrict(wd, null, out inlineWorld, out var gluedDist))
                dist = gluedDist;

            if (dist != HousingDistrict.Unknown)
                return new AnchorMatch(m.Index, m.Length, w, p, a, false, dist, InlineWorld: inlineWorld);
        }

        // 4c. Japanese ward+plot / ward+apt / district-compact pair (e.g. "ミスト12区30番地", "ラベ8-45", "ゴブ第5区拡張街アパルトメント2号室")
        foreach (Match m in JpWardAddressRegex.Matches(text))
        {
            if (!int.TryParse(m.Groups["w"].Value, out var w) || w is < 1 or > 30)
                continue;

            int? p = null;
            int? a = null;
            if (m.Groups["p"].Success && int.TryParse(m.Groups["p"].Value, out var pv) && pv is >= 1 and <= 60)
                p = pv;
            else if (m.Groups["a"].Success && int.TryParse(m.Groups["a"].Value, out var av) && av is >= 1 and <= 90)
                a = av;

            var isSub = m.Groups["sub"].Success || m.Groups["sub2"].Success;
            return new AnchorMatch(m.Index, m.Length, w, p, a, isSub, RequiresAdjacentDistrict: p is null && a is null);
        }

        foreach (Match m in JpDistrictCompactPairRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) &&
                int.TryParse(m.Groups["p"].Value, out var p) &&
                w is >= 1 and <= 30 &&
                p is >= 1 and <= 60)
            {
                var dist = MapJpDistrictSubstring(m.Groups["dist"].Value);
                if (dist != HousingDistrict.Unknown)
                    return new AnchorMatch(m.Index, m.Length, w, p, null, false, dist);
            }
        }

        // 5. District + bare ward + outdoor landmark (e.g. "Mist 6 Beach", "Shirogane 12 Hot Springs")
        foreach (Match m in DistrictBareWardLandmarkRegex.Matches(text))
        {
            if (int.TryParse(m.Groups["w"].Value, out var w) && w is >= 1 and <= 30)
            {
                var dist = MapDistrictPhrase(m.Groups["dist"].Value);
                if (dist != HousingDistrict.Unknown)
                    return new AnchorMatch(m.Index, m.Length, w, null, null, false, dist);
            }
        }

        // 5b. Ward-only fallback (requires adjacent District in local window)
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

        // Check Japanese district substrings directly (since JP text rarely puts spaces between district & ward)
        var jpBefore = MapJpDistrictSubstring(beforeText);
        if (jpBefore != HousingDistrict.Unknown)
            return jpBefore;

        var jpAfter = MapJpDistrictSubstring(afterText);
        if (jpAfter != HousingDistrict.Unknown)
            return jpAfter;

        return HousingDistrict.Unknown;
    }

    private static HousingDistrict MapJpDistrictSubstring(string text)
    {
        if (string.IsNullOrEmpty(text))
            return HousingDistrict.Unknown;

        if (text.Contains("ミスト", StringComparison.Ordinal) || text.Contains("トップマスト", StringComparison.Ordinal))
            return HousingDistrict.Mist;
        if (text.Contains("ラベンダー", StringComparison.Ordinal) || text.Contains("ラベ", StringComparison.Ordinal) || text.Contains("リリーヒルズ", StringComparison.Ordinal))
            return HousingDistrict.LavenderBeds;
        if (text.Contains("ゴブレット", StringComparison.Ordinal) || text.Contains("ゴブ", StringComparison.Ordinal) || text.Contains("ナナモ大風車", StringComparison.Ordinal))
            return HousingDistrict.Goblet;
        if (text.Contains("シロガネ", StringComparison.Ordinal) || text.Contains("紅梅御殿", StringComparison.Ordinal))
            return HousingDistrict.Shirogane;
        if (text.Contains("エンピレアム", StringComparison.Ordinal) || text.Contains("エンピ", StringComparison.Ordinal) || text.Contains("イングルサイド", StringComparison.Ordinal))
            return HousingDistrict.Empyreum;

        return HousingDistrict.Unknown;
    }

    private static HousingDistrict MapDistrictPhrase(string phrase)
    {
        var lower = phrase.Trim().ToLowerInvariant();
        if (lower.Contains("lav", StringComparison.Ordinal) || lower is "lb" or "lbs" or "lbed" or "lbeds")
            return HousingDistrict.LavenderBeds;
        if (lower.Contains("mist", StringComparison.Ordinal))
            return HousingDistrict.Mist;
        if (lower.Contains("gob", StringComparison.Ordinal))
            return HousingDistrict.Goblet;
        if (lower.Contains("shir", StringComparison.Ordinal) || lower == "shi")
            return HousingDistrict.Shirogane;
        if (lower.Contains("emp", StringComparison.Ordinal))
            return HousingDistrict.Empyreum;
        return HousingDistrict.Unknown;
    }

    internal static bool IsLavenderStem(string lower) =>
        lower.Length >= 3 &&
        ("lavender".StartsWith(lower, StringComparison.Ordinal) ||
         "lavander".StartsWith(lower, StringComparison.Ordinal));

    internal static bool IsLavenderSingleToken(string lower)
    {
        if (lower is "lb" or "lbs" or "lbed" or "lbeds" or "thelavenderbeds" or "lilyhills")
            return true;
        if (IsLavenderStem(lower))
            return true;
        if (lower.EndsWith("beds", StringComparison.Ordinal) && IsLavenderStem(lower[..^4]))
            return true;
        if (lower.EndsWith("bed", StringComparison.Ordinal) && IsLavenderStem(lower[..^3]))
            return true;
        if (lower.EndsWith("s", StringComparison.Ordinal) && IsLavenderStem(lower[..^1]))
            return true;
        return false;
    }

    private static bool IsShiroganeSingleToken(string lower) =>
        lower is "kugane" or "kobaigoten" or "shi" ||
        (lower.Length >= 4 && "shirogane".StartsWith(lower, StringComparison.Ordinal));

    private static bool IsEmpyreumSingleToken(string lower) =>
        lower is "ishgard" or "ingleside" ||
        (lower.Length >= 3 &&
         ("empyreum".StartsWith(lower, StringComparison.Ordinal) ||
          "empyrium".StartsWith(lower, StringComparison.Ordinal) ||
          "empyrean".StartsWith(lower, StringComparison.Ordinal)));

    private static HousingDistrict MapSimpleDistrictToken(string lower)
    {
        if (lower is "mist" or "mists" or "themist" or "topmast" or "brumee" or "brumée" or "nebeldorf")
            return HousingDistrict.Mist;
        if (IsLavenderSingleToken(lower) || lower is "lavandiere" or "lavandière" or "lavendelbeete")
            return HousingDistrict.LavenderBeds;
        // Keep "gobl" reserved for Goblin world prefix while matching gob/gobs/goble/goblet/goblets
        if (lower is "gob" or "gobs" or "goble" or "goblet" or "goblets" or "thegoblet" or "sultana" or "sultanas" or "sultanasbreath" or "coupe" or "kelchkuppe")
            return HousingDistrict.Goblet;
        if (IsShiroganeSingleToken(lower))
            return HousingDistrict.Shirogane;
        if (IsEmpyreumSingleToken(lower) || lower is "empyree" or "empyrée")
            return HousingDistrict.Empyreum;
        return HousingDistrict.Unknown;
    }

    private static HousingDistrict MapDistrictToken(string token, string? prevToken)
    {
        var t = token.Trim().ToLowerInvariant();
        var simple = MapSimpleDistrictToken(t);
        if (simple != HousingDistrict.Unknown)
            return simple;

        if (prevToken is not null)
        {
            var prev = prevToken.Trim().ToLowerInvariant();
            if (t == "hills" && prev == "lily")
                return HousingDistrict.LavenderBeds;
            if (t is "bed" or "beds" && IsLavenderStem(prev))
                return HousingDistrict.LavenderBeds;
            if (t == "breath" && prev is "sultana" or "sultanas")
                return HousingDistrict.Goblet;
            if (t == "goten" && prev == "kobai")
                return HousingDistrict.Shirogane;
            if (t == "nebels" && prev == "des")
                return HousingDistrict.Mist;
        }

        return MatchGluedDistrictSuffix(t);
    }

    private static bool TryFindGluedWorldAndDistrict(
        string beforeText,
        string afterText,
        string? preferredRegion,
        out WorldInfo? world,
        out HousingDistrict district,
        out string? matchedToken)
    {
        var beforeTokens = Tokenize(beforeText);
        for (var i = beforeTokens.Length - 1; i >= 0; i--)
        {
            if (TrySplitGluedWorldAndDistrict(beforeTokens[i], preferredRegion, out world, out district))
            {
                matchedToken = beforeTokens[i];
                return true;
            }
        }

        var afterTokens = Tokenize(afterText);
        for (var i = 0; i < afterTokens.Length; i++)
        {
            if (TrySplitGluedWorldAndDistrict(afterTokens[i], preferredRegion, out world, out district))
            {
                matchedToken = afterTokens[i];
                return true;
            }
        }

        world = null;
        district = HousingDistrict.Unknown;
        matchedToken = null;
        return false;
    }

    private static bool TrySplitGluedWorldAndDistrict(
        string token,
        string? preferredRegion,
        out WorldInfo? world,
        out HousingDistrict district)
    {
        world = null;
        district = HousingDistrict.Unknown;

        var clean = token.Trim();
        if (clean.Length < 5)
            return false;

        var lower = clean.ToLowerInvariant();

        // Don't split a token that is already a standalone district name or exact/alias world name
        if (MapSimpleDistrictToken(lower) != HousingDistrict.Unknown ||
            WorldCatalog.TryResolveToken(clean, out _, allowGluedSuffix: false, preferredRegion: preferredRegion, allowFuzzy: false))
        {
            return false;
        }

        // Try longest district suffix first (splitIdx from 3 up to clean.Length - 2)
        for (var splitIdx = 3; splitIdx <= clean.Length - 2; splitIdx++)
        {
            var rightLower = lower[splitIdx..];
            var candDistrict = MapSimpleDistrictToken(rightLower);
            if (candDistrict == HousingDistrict.Unknown)
                continue;

            var left = clean[..splitIdx];
            if (WorldCatalog.TryResolveToken(
                    left,
                    out var candWorld,
                    allowGluedSuffix: false,
                    preferredRegion: preferredRegion,
                    allowFuzzy: false) &&
                candWorld is not null)
            {
                world = candWorld;
                district = candDistrict;
                return true;
            }
        }

        return false;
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

