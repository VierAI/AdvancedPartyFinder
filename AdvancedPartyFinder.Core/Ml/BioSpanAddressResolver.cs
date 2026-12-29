using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Core.Ml;

/// <summary>
/// Converts BIO entity spans from the APF ONNX encoder into a validated, Lifestream-ready <see cref="VenueAddress"/>.
/// </summary>
public static class BioSpanAddressResolver
{
    private static readonly Regex IntRegex = new(@"\d{1,3}", RegexOptions.Compiled);
    private static readonly Regex TokenSplitRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);
    private static readonly Regex AptBuildingRegex = new(
        @"\b(?:topmast|kobai\s*goten|lily\s*hills|sultana(?:'?s)?\s*breath|ingleside)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> DataCenterTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "aether", "aeth", "primal", "prim", "pri", "crystal", "crys", "cry",
        "dynamis", "dyn", "dyna", "chaos", "light", "materia",
        "elemental", "elem", "gaia", "mana", "meteor", "oce", "na", "eu", "jp",
        "エレ", "エレメンタル", "ガイア", "マナ", "メテオ",
    };

    public static VenueAddress? Resolve(
        IReadOnlyList<DecodedSpan> spans,
        string normalizedText,
        string? fallbackWorld = null,
        string? preferredRegion = null)
    {
        if (spans.Count == 0)
            return null;

        WorldInfo? resolvedWorld = null;
        var district = HousingDistrict.Unknown;
        int? ward = null;
        int? plot = null;
        int? apt = null;
        int? room = null;
        var isSubdivision = false;
        var hasWingSub = false;

        foreach (var span in spans)
        {
            switch (span.Label)
            {
                case "WORLD":
                    if (resolvedWorld is null)
                        resolvedWorld = TryResolveWorldSpan(span.Text, preferredRegion);
                    break;

                case "DISTRICT":
                    if (district == HousingDistrict.Unknown)
                        district = ParseDistrict(span.Text);
                    break;

                case "WARD":
                    if (ward is null && TryParseInt(span.Text, 1, 30, out var w))
                        ward = w;
                    break;

                case "PLOT":
                    if (plot is null && TryParseInt(span.Text, 1, 60, out var p))
                        plot = p;
                    break;

                case "APT":
                    if (apt is null && TryParseInt(span.Text, 1, 90, out var a))
                        apt = a;
                    break;

                case "ROOM":
                    if (room is null && TryParseInt(span.Text, 1, 512, out var r))
                        room = r;
                    break;

                case "SUB":
                    isSubdivision = true;
                    if (span.Text.Contains("wing", StringComparison.OrdinalIgnoreCase))
                        hasWingSub = true;
                    break;
            }
        }

        if (district == HousingDistrict.Unknown || ward is not (>= 1 and <= 30))
            return null;

        // Apartment buildings (e.g. "Ingleside Wing 2 Room #28") use ROOM without a PLOT;
        // map Room -> Apartment when there is no plot and the number fits 1..90.
        if (plot is null && apt is null && room is >= 1 and <= 90)
        {
            if (hasWingSub || AptBuildingRegex.IsMatch(normalizedText))
            {
                apt = room;
                room = null;
            }
        }

        var worldWasInferred = false;
        var worldName = resolvedWorld?.Name ?? string.Empty;
        var dc = resolvedWorld?.DataCenter ?? string.Empty;
        var region = resolvedWorld?.Region ?? string.Empty;

        if (string.IsNullOrEmpty(worldName) && !string.IsNullOrWhiteSpace(fallbackWorld))
        {
            var explicitDc = LocationParser.TryExtractExplicitDataCenter(normalizedText);
            if (WorldCatalog.TryResolveToken(fallbackWorld.Trim(), out var fbInfo, preferredRegion: preferredRegion) && fbInfo is not null)
            {
                if (string.IsNullOrEmpty(explicitDc) || string.Equals(explicitDc, fbInfo.DataCenter, StringComparison.OrdinalIgnoreCase))
                {
                    worldWasInferred = true;
                    worldName = fbInfo.Name;
                    dc = fbInfo.DataCenter;
                    region = fbInfo.Region;
                }
            }
            else if (string.IsNullOrEmpty(explicitDc))
            {
                worldWasInferred = true;
                worldName = fallbackWorld.Trim();
            }
        }

        if (string.IsNullOrEmpty(worldName))
            return null;

        return new VenueAddress
        {
            World = worldName,
            DataCenter = dc,
            Region = region,
            District = district,
            Ward = ward.Value,
            Plot = plot,
            Apartment = plot is null ? apt : null,
            Room = plot is not null ? room : null,
            IsSubdivision = isSubdivision,
            WorldWasInferred = worldWasInferred,
        };
    }

    private static readonly Dictionary<string, string> ShortWorldSpanAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gob"] = "Goblin",
        ["mid"] = "Midgardsormr",
        ["mad"] = "Maduin",
        ["ba"] = "Balmung",
    };

    private static WorldInfo? TryResolveWorldSpan(string spanText, string? preferredRegion)
    {
        var trimmed = spanText.Trim();
        if (string.IsNullOrEmpty(trimmed) || DataCenterTokens.Contains(trimmed))
            return null;

        if (ShortWorldSpanAliases.TryGetValue(trimmed, out var aliasWorld) &&
            WorldCatalog.TryGetExact(aliasWorld, out var aliased) && aliased is not null)
            return aliased;

        if (WorldCatalog.TryGetExact(trimmed, out var exact) && exact is not null)
            return exact;

        if (WorldCatalog.TryResolveToken(trimmed, out var single, preferredRegion: preferredRegion) && single is not null)
            return single;

        // Handle occasional compound spans like "Crys-Bryn" or "Dyn, Hali"
        foreach (var part in TokenSplitRegex.Split(trimmed))
        {
            if (part.Length < 2 || DataCenterTokens.Contains(part))
                continue;

            if (ShortWorldSpanAliases.TryGetValue(part, out var subAlias) &&
                WorldCatalog.TryGetExact(subAlias, out var subAliased) && subAliased is not null)
                return subAliased;

            if (part.Length >= 3 &&
                WorldCatalog.TryResolveToken(part, out var subInfo, preferredRegion: preferredRegion) && subInfo is not null)
                return subInfo;
        }

        return null;
    }

    private static HousingDistrict ParseDistrict(string raw)
    {
        var rawTrim = raw.Trim();
        if (rawTrim.Contains("ミスト") || rawTrim.Contains("トップマスト"))
            return HousingDistrict.Mist;
        if (rawTrim.Contains("ラベ") || rawTrim.Contains("リリーヒルズ"))
            return HousingDistrict.LavenderBeds;
        if (rawTrim.Contains("ゴブ") || rawTrim.Contains("ナナモ"))
            return HousingDistrict.Goblet;
        if (rawTrim.Contains("シロガネ") || rawTrim.Contains("紅梅御殿"))
            return HousingDistrict.Shirogane;
        if (rawTrim.Contains("エンピ") || rawTrim.Contains("イングルサイド"))
            return HousingDistrict.Empyreum;

        var cleaned = Regex.Replace(rawTrim.ToLowerInvariant(), @"[^a-z\u00C0-\u017F]+", " ").Trim();
        if (string.IsNullOrEmpty(cleaned))
            return HousingDistrict.Unknown;

        if (cleaned.StartsWith("the ", StringComparison.Ordinal))
            cleaned = cleaned[4..].Trim();
        if (cleaned.StartsWith("la ", StringComparison.Ordinal))
            cleaned = cleaned[3..].Trim();

        if (cleaned is "mist" or "mists" or "the mist" or "brumee" or "brumée" or "nebeldorf" or "dorf des nebels")
            return HousingDistrict.Mist;

        if (cleaned is "lb" or "lbs" or "lbed" or "lbeds" or "lav" or "lavs" or "lavbed" or "lavbeds" or "lavebeds" or "lave beds" or "lav bed" or "lav beds" or "lavender" or "lavender bed" or "lavender beds" or "lavandiere" or "lavandière" or "lavendelbeete")
            return HousingDistrict.LavenderBeds;

        if (cleaned is "gob" or "gobs" or "gobby" or "goblet" or "goblets" or "uldah" or "ul dah" or "coupe" or "kelchkuppe")
            return HousingDistrict.Goblet;

        if (cleaned is "shiro" or "shirogane" or "shrio" or "shrioagne")
            return HousingDistrict.Shirogane;

        if (cleaned is "emp" or "empy" or "empyreum" or "emperyeum" or "empyrium" or "empyrean" or "ishgard" or "empyree" or "empyrée")
            return HousingDistrict.Empyreum;

        if (cleaned.StartsWith("lav", StringComparison.Ordinal))
            return HousingDistrict.LavenderBeds;
        if (cleaned.StartsWith("gob", StringComparison.Ordinal) || cleaned.StartsWith("kelch", StringComparison.Ordinal))
            return HousingDistrict.Goblet;
        if (cleaned.StartsWith("shir", StringComparison.Ordinal))
            return HousingDistrict.Shirogane;
        if (cleaned.StartsWith("emp", StringComparison.Ordinal))
            return HousingDistrict.Empyreum;
        if (cleaned.StartsWith("mist", StringComparison.Ordinal) || cleaned.StartsWith("brum", StringComparison.Ordinal) || cleaned.StartsWith("nebel", StringComparison.Ordinal))
            return HousingDistrict.Mist;

        return HousingDistrict.Unknown;
    }

    private static bool TryParseInt(string text, int min, int max, out int value)
    {
        value = 0;
        var m = IntRegex.Match(text);
        if (!m.Success)
            return false;

        if (!int.TryParse(m.Value, out var parsed))
            return false;

        if (parsed < min || parsed > max)
            return false;

        value = parsed;
        return true;
    }
}
