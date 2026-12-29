namespace AdvancedPartyFinder.Core.Parsing;

public sealed record WorldInfo(string Name, string DataCenter, string Region);

/// <summary>
/// Catalog of all FFXIV public worlds with shortest unambiguous (>=3-char) prefix aliases,
/// typo-tolerant matching, and cross-region travel reachability rules.
/// </summary>
public static class WorldCatalog
{
    private static readonly WorldInfo[] AllWorlds =
    [
        // North America - Aether
        new("Adamantoise", "Aether", "NA"),
        new("Cactuar", "Aether", "NA"),
        new("Faerie", "Aether", "NA"),
        new("Gilgamesh", "Aether", "NA"),
        new("Jenova", "Aether", "NA"),
        new("Midgardsormr", "Aether", "NA"),
        new("Sargatanas", "Aether", "NA"),
        new("Siren", "Aether", "NA"),

        // North America - Crystal
        new("Balmung", "Crystal", "NA"),
        new("Brynhildr", "Crystal", "NA"),
        new("Coeurl", "Crystal", "NA"),
        new("Diabolos", "Crystal", "NA"),
        new("Goblin", "Crystal", "NA"),
        new("Malboro", "Crystal", "NA"),
        new("Mateus", "Crystal", "NA"),
        new("Zalera", "Crystal", "NA"),

        // North America - Primal
        new("Behemoth", "Primal", "NA"),
        new("Excalibur", "Primal", "NA"),
        new("Exodus", "Primal", "NA"),
        new("Famfrit", "Primal", "NA"),
        new("Hyperion", "Primal", "NA"),
        new("Lamia", "Primal", "NA"),
        new("Leviathan", "Primal", "NA"),
        new("Ultros", "Primal", "NA"),

        // North America - Dynamis
        new("Cuchulainn", "Dynamis", "NA"),
        new("Golem", "Dynamis", "NA"),
        new("Halicarnassus", "Dynamis", "NA"),
        new("Kraken", "Dynamis", "NA"),
        new("Maduin", "Dynamis", "NA"),
        new("Marilith", "Dynamis", "NA"),
        new("Rafflesia", "Dynamis", "NA"),
        new("Seraph", "Dynamis", "NA"),

        // Europe - Chaos
        new("Cerberus", "Chaos", "EU"),
        new("Louisoix", "Chaos", "EU"),
        new("Moogle", "Chaos", "EU"),
        new("Omega", "Chaos", "EU"),
        new("Phantom", "Chaos", "EU"),
        new("Ragnarok", "Chaos", "EU"),
        new("Sagittarius", "Chaos", "EU"),
        new("Spriggan", "Chaos", "EU"),

        // Europe - Light
        new("Alpha", "Light", "EU"),
        new("Lich", "Light", "EU"),
        new("Odin", "Light", "EU"),
        new("Phoenix", "Light", "EU"),
        new("Raiden", "Light", "EU"),
        new("Shiva", "Light", "EU"),
        new("Twintania", "Light", "EU"),
        new("Zodiark", "Light", "EU"),

        // Oceania - Materia
        new("Bismarck", "Materia", "OCE"),
        new("Ravana", "Materia", "OCE"),
        new("Sephirot", "Materia", "OCE"),
        new("Sophia", "Materia", "OCE"),
        new("Zurvan", "Materia", "OCE"),

        // Japan - Elemental
        new("Aegis", "Elemental", "JP"),
        new("Atomos", "Elemental", "JP"),
        new("Carbuncle", "Elemental", "JP"),
        new("Garuda", "Elemental", "JP"),
        new("Gungnir", "Elemental", "JP"),
        new("Kujata", "Elemental", "JP"),
        new("Tonberry", "Elemental", "JP"),
        new("Typhon", "Elemental", "JP"),

        // Japan - Gaia
        new("Alexander", "Gaia", "JP"),
        new("Bahamut", "Gaia", "JP"),
        new("Durandal", "Gaia", "JP"),
        new("Fenrir", "Gaia", "JP"),
        new("Ifrit", "Gaia", "JP"),
        new("Ridill", "Gaia", "JP"),
        new("Tiamat", "Gaia", "JP"),
        new("Ultima", "Gaia", "JP"),

        // Japan - Mana
        new("Anima", "Mana", "JP"),
        new("Asura", "Mana", "JP"),
        new("Chocobo", "Mana", "JP"),
        new("Hades", "Mana", "JP"),
        new("Ixion", "Mana", "JP"),
        new("Masamune", "Mana", "JP"),
        new("Pandaemonium", "Mana", "JP"),
        new("Titan", "Mana", "JP"),

        // Japan - Meteor
        new("Belias", "Meteor", "JP"),
        new("Mandragora", "Meteor", "JP"),
        new("Ramuh", "Meteor", "JP"),
        new("Shinryu", "Meteor", "JP"),
        new("Unicorn", "Meteor", "JP"),
        new("Valefor", "Meteor", "JP"),
        new("Yojimbo", "Meteor", "JP"),
        new("Zeromus", "Meteor", "JP"),
    ];

    private static readonly Dictionary<string, WorldInfo> ExactByLower;
    private static readonly Dictionary<string, WorldInfo> AliasByLower;
    private static readonly Dictionary<string, List<WorldInfo>> CollidingPrefixes;

    // Common English words, PF terms, districts, and month/day abbreviations that must NOT match as 3-4 letter prefixes
    private static readonly HashSet<string> CommonWordExclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ale", "all", "and", "apt", "apr", "art", "aug", "bar", "bis", "car", "cst", "day", "dec",
        "end", "est", "feb", "for", "fri", "fun", "gil", "gmt", "gob", "gun", "had", "jan", "jul",
        "jun", "mad", "man", "mar", "may", "mid", "mon", "mst", "new", "nov", "now", "oct", "one",
        "pan", "pst", "pub", "raid", "sat", "sep", "sfw", "shi", "sir", "six", "sub", "sun", "ten",
        "the", "thu", "tit", "ton", "top", "tue", "two", "utc", "vip", "wed", "win", "zero",
        // Districts & common housing/PF words
        "goblet", "mist", "shiro", "shirogane", "empy", "empyreum", "emp", "lb", "lav", "lavender",
        "ward", "plot", "room", "open", "live", "club", "lounge", "cafe", "gamba", "music", "party",
        "venue", "event", "stage", "free", "give", "prize", "prizes", "night", "house", "home",
        "come", "vibe", "degen", "strip", "court", "courts", "rp", "erp", "nsfw", "afk", "edt",
        "pdt", "here", "with", "from", "into", "more", "best", "good", "time", "games", "game",
        "dj", "djs", "alpha", "raffle", "raffles",
    };

    static WorldCatalog()
    {
        ExactByLower = new Dictionary<string, WorldInfo>(StringComparer.OrdinalIgnoreCase);
        AliasByLower = new Dictionary<string, WorldInfo>(StringComparer.OrdinalIgnoreCase);
        CollidingPrefixes = new Dictionary<string, List<WorldInfo>>(StringComparer.OrdinalIgnoreCase);

        var prefixBuckets = new Dictionary<string, List<WorldInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var w in AllWorlds)
        {
            ExactByLower[w.Name] = w;
            AliasByLower[w.Name] = w;

            for (var len = 3; len < w.Name.Length; len++)
            {
                var prefix = w.Name[..len].ToLowerInvariant();
                if (CommonWordExclusions.Contains(prefix))
                    continue;

                if (!prefixBuckets.TryGetValue(prefix, out var list))
                {
                    list = [];
                    prefixBuckets[prefix] = list;
                }

                list.Add(w);
            }
        }

        // Register every unambiguous >=3-letter prefix; save colliding prefixes for region-aware disambiguation
        foreach (var (prefix, matches) in prefixBuckets)
        {
            if (matches.Count == 1)
                AliasByLower[prefix] = matches[0];
            else
                CollidingPrefixes[prefix] = matches;
        }

        // Player slang, shortened forms, & frequent typos not covered by simple prefixes
        // NOTE: "gob" is intentionally NOT aliased to Goblin because players use "Gob" for Goblet!
        AddAliases("Adamantoise", "turtle");
        AddAliases("Brynhildr", "brynhild");
        AddAliases("Coeurl", "coerul", "couerl");
        AddAliases("Diabolos", "diablos");
        AddAliases("Gilgamesh", "gilga");
        AddAliases("Louisoix", "loup");
        AddAliases("Malboro", "marlboro");
        AddAliases("Midgardsormr", "mids");
        AddAliases("Phoenix", "phx");
        AddAliases("Rafflesia", "raflesia");
        AddAliases("Cuchulainn", "chucu", "chuculainn", "cuchulain", "chuchulainn");

        // OCE short aliases
        AddAliases("Bismarck", "bism");
        AddAliases("Ravana", "rav");
        AddAliases("Sephirot", "seph");
        AddAliases("Sophia", "soph");
        AddAliases("Zurvan", "zurv");

        // JP Katakana world names (Elemental, Gaia, Mana, Meteor) for JP ads & JP-language clients
        AddAliases("Aegis", "イージス");
        AddAliases("Atomos", "アトモス");
        AddAliases("Carbuncle", "カーバンクル");
        AddAliases("Garuda", "ガルーダ");
        AddAliases("Gungnir", "グングニル");
        AddAliases("Kujata", "クジャタ");
        AddAliases("Tonberry", "トンベリ");
        AddAliases("Typhon", "テュポーン");
        AddAliases("Alexander", "アレキサンダー");
        AddAliases("Bahamut", "バハムート");
        AddAliases("Durandal", "デュランダル");
        AddAliases("Fenrir", "フェンリル");
        AddAliases("Ifrit", "イフリート");
        AddAliases("Ridill", "リディル");
        AddAliases("Tiamat", "ティアマット");
        AddAliases("Ultima", "アルテマ");
        AddAliases("Anima", "アニマ");
        AddAliases("Asura", "アスラ");
        AddAliases("Chocobo", "チョコボ");
        AddAliases("Hades", "ハデス");
        AddAliases("Ixion", "イクシオン");
        AddAliases("Masamune", "マサムネ");
        AddAliases("Pandaemonium", "パンデモニウム");
        AddAliases("Titan", "タイタン");
        AddAliases("Belias", "ベリアス");
        AddAliases("Mandragora", "マンドラゴラ");
        AddAliases("Ramuh", "ラムウ");
        AddAliases("Shinryu", "シンリュウ");
        AddAliases("Unicorn", "ユニコーン");
        AddAliases("Valefor", "ヴァルファーレ");
        AddAliases("Yojimbo", "ヨウジンボウ");
        AddAliases("Zeromus", "ゼロムス");
    }

    private static void AddAliases(string canonicalName, params string[] aliases)
    {
        if (!ExactByLower.TryGetValue(canonicalName, out var info))
            return;

        foreach (var alias in aliases)
            AliasByLower[alias] = info;
    }

    public static IReadOnlyList<WorldInfo> Worlds => AllWorlds;

    public static string GetRegionForWorld(string? worldName)
        => TryGetExact(worldName, out var info) && info is not null ? info.Region : string.Empty;

    /// <summary>
    /// Enforces FFXIV 2026 cross-region travel rules:
    /// OCE is isolated (OCE only); NA &amp; EU can reach NA/EU/OCE; JP can reach JP/OCE.
    /// </summary>
    public static bool CanTravelBetweenRegions(string? homeRegion, string? targetRegion)
    {
        if (string.IsNullOrWhiteSpace(homeRegion) || string.IsNullOrWhiteSpace(targetRegion))
            return true;

        var home = homeRegion.Trim().ToUpperInvariant();
        var target = targetRegion.Trim().ToUpperInvariant();

        return home switch
        {
            "OCE" => target == "OCE",
            "NA" => target is "NA" or "EU" or "OCE",
            "EU" => target is "EU" or "NA" or "OCE",
            "JP" => target is "JP" or "OCE",
            _ => true,
        };
    }

    public static bool TryGetExact(string? name, out WorldInfo? info)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            info = null;
            return false;
        }

        return ExactByLower.TryGetValue(name.Trim(), out info);
    }

    /// <summary>
    /// Resolves a token to a WorldInfo using exact name, unambiguous >=3-char prefix / known alias,
    /// region-disambiguated colliding prefix (e.g. "ult" -> Ultros vs Ultima), glued-suffix match,
    /// or conservative Levenshtein fuzzy match.
    /// </summary>
    public static bool TryResolveToken(
        string token,
        out WorldInfo? info,
        bool allowGluedSuffix = true,
        string? preferredRegion = null,
        bool allowFuzzy = true)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var clean = token.Trim();
        if (clean.Length < 3 && !(clean.Length >= 2 && clean[0] > 0x7F))
            return false;

        // 1. Exact world name (always wins, even for short names like "Alpha" or "Goblin")
        if (ExactByLower.TryGetValue(clean, out info))
            return true;

        // 2. Unambiguous prefix or custom alias (skip excluded common words)
        if (!CommonWordExclusions.Contains(clean) && AliasByLower.TryGetValue(clean, out info))
            return true;

        // 3. Colliding prefix (e.g. "ult" -> Ultros [NA] vs Ultima [JP]): disambiguate via preferredRegion
        if (!CommonWordExclusions.Contains(clean) && CollidingPrefixes.TryGetValue(clean, out var candidates))
        {
            if (!string.IsNullOrWhiteSpace(preferredRegion))
            {
                info = candidates.FirstOrDefault(w => string.Equals(w.Region, preferredRegion, StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(w => CanTravelBetweenRegions(preferredRegion, w.Region))
                    ?? candidates[0];
            }
            else
            {
                info = candidates.FirstOrDefault(w => w.Region == "NA") ?? candidates[0];
            }

            return true;
        }

        // 4. Glued suffix match: e.g. "PrizesLamia" -> ends with exact world name "Lamia" (length >= 5)
        if (allowGluedSuffix && clean.Length >= 6)
        {
            WorldInfo? bestSuffix = null;
            foreach (var w in AllWorlds)
            {
                if (w.Name.Length < 5 || clean.Length <= w.Name.Length)
                    continue;

                if (clean.EndsWith(w.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (bestSuffix is null || w.Name.Length > bestSuffix.Name.Length)
                        bestSuffix = w;
                }
            }

            if (bestSuffix is not null)
            {
                info = bestSuffix;
                return true;
            }
        }

        // 5. Conservative fuzzy match for misspelled longer world names (e.g. "chuculainn" -> "Cuchulainn")
        if (allowFuzzy && clean.Length >= 6 && !CommonWordExclusions.Contains(clean))
        {
            WorldInfo? best = null;
            var bestDist = int.MaxValue;
            var maxAllowed = clean.Length >= 9 ? 2 : 1;

            foreach (var w in AllWorlds)
            {
                if (w.Name.Length < 6)
                    continue;

                if (Math.Abs(w.Name.Length - clean.Length) > maxAllowed)
                    continue;

                var dist = Levenshtein(clean.ToLowerInvariant(), w.Name.ToLowerInvariant());
                if (dist <= maxAllowed && dist < bestDist)
                {
                    bestDist = dist;
                    best = w;
                }
            }

            if (best is not null)
            {
                info = best;
                return true;
            }
        }

        return false;
    }

    private static int Levenshtein(string a, string b)
    {
        var n = a.Length;
        var m = b.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (var j = 0; j <= m; j++)
            prev[j] = j;

        for (var i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }
}
