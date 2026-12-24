using System.Text.RegularExpressions;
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
        ParsedListing Parsed);

    private readonly Dictionary<ulong, Entry> cache = new();

    public void Clear() => cache.Clear();

    public ParsedListing GetOrParse(
        RawPfListing raw,
        string customKey,
        string preferredRegion,
        Func<RawPfListing, ParsedListing> parser)
    {
        if (cache.TryGetValue(raw.ListingId, out var entry) &&
            string.Equals(entry.RawDescription, raw.RawDescription, StringComparison.Ordinal) &&
            string.Equals(entry.CurrentWorld, raw.CurrentWorld, StringComparison.Ordinal) &&
            string.Equals(entry.HomeWorld, raw.HomeWorld, StringComparison.Ordinal) &&
            string.Equals(entry.CustomKey, customKey, StringComparison.Ordinal) &&
            string.Equals(entry.PreferredRegion, preferredRegion, StringComparison.Ordinal))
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

    public static ParsedListing ParseListing(
        RawPfListing raw,
        IEnumerable<CustomTagRule>? customRules = null,
        string? preferredRegion = null)
    {
        var norm = TextNormalizer.Normalize(raw.RawDescription);
        var fallbackWorld = !string.IsNullOrWhiteSpace(raw.CurrentWorld) ? raw.CurrentWorld : raw.HomeWorld;
        var address = LocationParser.Parse(norm.NormalizedText, fallbackWorld, preferredRegion);
        var tags = KeywordTagger.ExtractTags(norm.NormalizedText, raw.RawDescription, customRules);
        var urls = KeywordTagger.ExtractUrls(norm.NormalizedText);
        var parsedSchedule = ScheduleParser.Parse(norm.NormalizedText);
        var scheduleHint = parsedSchedule?.RawText ?? KeywordTagger.ExtractScheduleHint(norm.NormalizedText);
        var name = VenueNameExtractor.Extract(norm, urls, address, raw.CreatorName);

        return new ParsedListing
        {
            Raw = raw,
            NormalizedDescription = norm.NormalizedText,
            ExtractedName = name,
            Address = address,
            Tags = tags,
            Urls = urls,
            ScheduleHint = scheduleHint,
            Schedule = parsedSchedule,
            HasBoxedText = norm.HadStylizedOrBoxedText,
        };
    }

    public static IReadOnlyList<ConsolidatedVenue> Consolidate(
        IEnumerable<RawPfListing> rawListings,
        IEnumerable<CustomTagRule>? customRules = null,
        IEnumerable<string>? blacklistTerms = null,
        string? preferredRegion = null)
    {
        var parsed = new List<ParsedListing>();
        foreach (var raw in rawListings)
        {
            var item = ParseListing(raw, customRules, preferredRegion);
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
        string? preferredRegion = null)
    {
        var customKey = BuildCustomRulesKey(customRules);
        var normRegion = preferredRegion?.Trim() ?? string.Empty;
        var activeIds = new HashSet<ulong>();
        var parsed = new List<ParsedListing>();

        foreach (var raw in rawListings)
        {
            activeIds.Add(raw.ListingId);
            var item = cache.GetOrParse(
                raw,
                customKey,
                normRegion,
                r => ParseListing(r, customRules, preferredRegion));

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

            if (options.OnlyReachableRegions &&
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

            if (options.DistrictFilter is { } dist && dist != HousingDistrict.Unknown &&
                v.Address?.District != dist)
                return false;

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
            VenueSortMode.MostShouters => filtered
                .OrderByDescending(v => v.ShouterCount)
                .ThenByDescending(v => v.LastSeenUtc)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.OpenNowFirst => filtered
                .OrderBy(v => v.Schedule?.GetSortRank(now) ?? 4)
                .ThenBy(v => v.Schedule?.StartUtc ?? DateTimeOffset.MaxValue)
                .ThenByDescending(v => v.ShouterCount)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.RecentlySeen => filtered
                .OrderByDescending(v => v.LastSeenUtc)
                .ThenByDescending(v => v.ShouterCount)
                .ToList(),
            VenueSortMode.NameAscending => filtered
                .OrderBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.WorldAscending => filtered
                .OrderBy(v => string.IsNullOrEmpty(v.PrimaryWorld) ? "zzz" : v.PrimaryWorld, StringComparer.OrdinalIgnoreCase)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            VenueSortMode.TimeRemainingDescending => filtered
                .OrderByDescending(v => v.GetEffectiveMaxSecondsRemaining(now))
                .ThenByDescending(v => v.ShouterCount)
                .ToList(),
            _ => filtered.ToList(),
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

        var searchParts = new List<string>(group.Count * 4 + 8)
        {
            bestName,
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

        return new ConsolidatedVenue
        {
            ConsolidationKey = consolidationKey,
            DisplayName = bestName,
            PrimaryNormalizedDescription = primary.NormalizedDescription,
            PrimaryRawDescription = primary.Raw.RawDescription,
            PrimaryListingId = primary.Raw.ListingId,
            Address = bestAddress,
            PrimaryWorld = primaryWorld,
            PrimaryDataCenter = primaryDc,
            PrimaryRegion = primaryRegion,
            Tags = mergedTags,
            Urls = mergedUrls,
            ScheduleHint = bestSchedule,
            Schedule = bestParsedSchedule,
            Shouters = group
                .OrderByDescending(x => x.Raw.LastSeenUtc)
                .ThenBy(x => x.Raw.CreatorName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FirstSeenUtc = group.Min(x => x.Raw.FirstSeenUtc),
            LastSeenUtc = group.Max(x => x.Raw.LastSeenUtc),
            MaxSecondsRemaining = group.Max(x => x.Raw.SecondsRemaining),
            IsOtherCategory = group.Any(x => x.Raw.IsOtherCategory),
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
