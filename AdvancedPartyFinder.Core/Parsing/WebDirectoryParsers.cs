using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Tolerant JSON parsers for public external FFXIV venue directories:
/// - ffxivvenues.com REST API (https://api.ffxivvenues.com/venue)
/// - Partake.gg GraphQL API (https://api.partake.gg/)
/// </summary>
public static class WebDirectoryParsers
{
    public static IReadOnlyList<WebVenueRecord> ParseFfxivVenuesJson(string json, DateTimeOffset utcNow)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<WebVenueRecord>();

        var results = new List<WebVenueRecord>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                if (TryParseFfxivVenueElement(item, utcNow) is { } rec)
                    results.Add(rec);
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryParseFfxivVenueElement(root, utcNow) is { } rec)
                results.Add(rec);
        }

        return results;
    }

    private static WebVenueRecord? TryParseFfxivVenueElement(JsonElement el, DateTimeOffset utcNow)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;

        // Skip unapproved drafts
        if (el.TryGetProperty("approved", out var approvedProp) &&
            approvedProp.ValueKind == JsonValueKind.False)
        {
            return null;
        }

        var id = GetString(el, "id");
        var name = GetString(el, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            return null;

        var description = ReadDescription(el);
        var address = ParseFfxivVenueLocation(el);

        var urls = new List<string>(3);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddUrlIfValid(urls, seenUrls, GetString(el, "website"));
        AddUrlIfValid(urls, seenUrls, GetString(el, "discord"));
        AddUrlIfValid(urls, seenUrls, $"https://ffxivvenues.com/venue/{id}");

        // Deliberately ignore ffxivvenues.com's hidden legacy mareCode/marePassword columns
        // (removed from ffxivvenues.com's own UI after Mare Synchronos shut down). Only extract
        // explicit PlayerSync / Lightless / Snowcloak shells written in the venue description.
        var syncShells = ExtractSyncShellsFromText(description);
        var bannerUrl = SanitizeHttpsImageUrl(GetString(el, "bannerUri"));

        var rawTags = new List<string>();
        if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tagsEl.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                    rawTags.Add(t.GetString()!.Trim());
            }
        }

        var isSfw = el.TryGetProperty("sfw", out var sfwProp) && sfwProp.ValueKind == JsonValueKind.True;
        var isNotSfw = el.TryGetProperty("sfw", out var sfwProp2) && sfwProp2.ValueKind == JsonValueKind.False;
        var isHiring = el.TryGetProperty("hiring", out var hiringProp) && hiringProp.ValueKind == JsonValueKind.True;
        if (isHiring)
            rawTags.Add("Hiring");

        var mappedTags = MapWebTags(rawTags, description, isSfw, isNotSfw, syncShells);
        var is24x7 = mappedTags.Contains("24/7", StringComparer.OrdinalIgnoreCase) ||
                     rawTags.Any(t => t.Contains("24/7", StringComparison.OrdinalIgnoreCase));

        // 1. Check explicit live override (Veni Ki "Open Now" / scheduleOverrides covering utcNow or today)
        var isLiveConfirmed = false;
        var isScheduledOpen = false;
        DateTimeOffset? activeStart = null;
        DateTimeOffset? activeEnd = null;

        if (el.TryGetProperty("scheduleOverrides", out var overridesEl) && overridesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var ov in overridesEl.EnumerateArray())
            {
                if (ov.ValueKind != JsonValueKind.Object)
                    continue;

                var isOpenOverride = ov.TryGetProperty("open", out var ovOpen) && ovOpen.ValueKind == JsonValueKind.True;
                if (!isOpenOverride)
                    continue;

                var ovStart = GetDateTimeOffset(ov, "start");
                var ovEnd = GetDateTimeOffset(ov, "end");
                if (ovStart.HasValue && ovEnd.HasValue && ovEnd.Value >= utcNow && ovStart.Value <= utcNow.AddHours(8))
                {
                    isLiveConfirmed = true;
                    activeStart = ovStart;
                    activeEnd = ovEnd;
                    break;
                }
            }
        }

        // 2. Check top-level resolution (current recurring or override window computed by ffxivvenues)
        if (el.TryGetProperty("resolution", out var resEl) && resEl.ValueKind == JsonValueKind.Object)
        {
            var isNow = resEl.TryGetProperty("isNow", out var isNowEl) && isNowEl.ValueKind == JsonValueKind.True;
            if (isNow)
            {
                isScheduledOpen = true;
                activeStart ??= GetDateTimeOffset(resEl, "start");
                activeEnd ??= GetDateTimeOffset(resEl, "end");
            }
        }

        if (is24x7)
            isScheduledOpen = true;

        var lastModified = GetDateTimeOffset(el, "lastModified") ?? GetDateTimeOffset(el, "added");
        var firstParagraph = ExtractFirstCleanLine(description);

        return new WebVenueRecord
        {
            Source = "FFXIV Venues",
            SourceId = id,
            Name = name,
            Description = description,
            FlavorDescription = firstParagraph,
            Address = address,
            Urls = urls,
            Tags = mappedTags,
            BannerUrl = bannerUrl,
            SyncShells = syncShells,
            IsLiveConfirmedToday = isLiveConfirmed,
            IsScheduledOpenNow = isScheduledOpen,
            Is24x7 = is24x7,
            ActiveWindowStartUtc = activeStart,
            ActiveWindowEndUtc = activeEnd,
            LastModifiedUtc = lastModified,
        };
    }

    public static IReadOnlyList<WebVenueRecord> ParsePartakeEventsJson(string json, DateTimeOffset utcNow)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<WebVenueRecord>();

        var results = new List<WebVenueRecord>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Object)
            return results;

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fieldName in new[] { "activeEvents", "events" })
        {
            if (!dataEl.TryGetProperty(fieldName, out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var ev in arr.EnumerateArray())
            {
                if (TryParsePartakeEventElement(ev, utcNow) is { } rec && seenIds.Add(rec.SourceId))
                    results.Add(rec);
            }
        }

        return results;
    }

    private static WebVenueRecord? TryParsePartakeEventElement(JsonElement ev, DateTimeOffset utcNow)
    {
        if (ev.ValueKind != JsonValueKind.Object)
            return null;

        var id = ev.TryGetProperty("id", out var idEl)
            ? (idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64().ToString(CultureInfo.InvariantCulture) : idEl.GetString() ?? string.Empty)
            : string.Empty;
        var title = GetString(ev, "title");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
            return null;

        var startsAt = GetDateTimeOffset(ev, "startsAt");
        var endsAt = GetDateTimeOffset(ev, "endsAt");
        if (endsAt.HasValue && endsAt.Value < utcNow)
            return null;

        var isLiveWindowToday = (!endsAt.HasValue || endsAt.Value >= utcNow) &&
                                (!startsAt.HasValue || startsAt.Value <= utcNow.AddHours(8));

        var description = GetString(ev, "description");
        var locationText = GetString(ev, "location");
        string? serverHint = null;
        if (ev.TryGetProperty("locationData", out var locData) && locData.ValueKind == JsonValueKind.Object)
            serverHint = GetString(locData, "server");

        var combinedForAddr = string.IsNullOrWhiteSpace(serverHint)
            ? $"{locationText} {description}"
            : $"{serverHint} {locationText} {description}";
        var address = LocationParser.Parse(TextNormalizer.NormalizeToPlain(combinedForAddr), fallbackWorld: serverHint);

        var urls = new List<string>(4);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddUrlIfValid(urls, seenUrls, GetString(ev, "launchUrl"));
        foreach (var extracted in KeywordTagger.ExtractUrls(description))
            AddUrlIfValid(urls, seenUrls, extracted);
        AddUrlIfValid(urls, seenUrls, $"https://partake.gg/events/{id}");

        var rawTags = new List<string>();
        if (ev.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tagsEl.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                    rawTags.Add(t.GetString()!.Trim());
            }
        }

        var ageRating = GetString(ev, "ageRating");
        if (ageRating.Contains("18", StringComparison.OrdinalIgnoreCase) ||
            ageRating.Equals("MATURE", StringComparison.OrdinalIgnoreCase) ||
            ageRating.Equals("ADULT", StringComparison.OrdinalIgnoreCase))
        {
            rawTags.Add("18+");
        }
        else if (ageRating.Contains("21", StringComparison.OrdinalIgnoreCase))
        {
            rawTags.Add("21+");
        }

        var syncShells = ExtractSyncShellsFromText(description);
        var mappedTags = MapWebTags(rawTags, $"{title} {description}", isSfw: false, isNotSfw: false, syncShells);
        var lastModified = GetDateTimeOffset(ev, "updatedAt");

        string? bannerUrl = null;
        if (ev.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in attEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    SanitizeHttpsImageUrl(item.GetString()) is { } validBanner)
                {
                    bannerUrl = validBanner;
                    break;
                }
            }
        }

        return new WebVenueRecord
        {
            Source = "Partake.gg",
            SourceId = id,
            Name = title,
            Description = description,
            FlavorDescription = ExtractFirstCleanLine(description),
            Address = address,
            Urls = urls,
            Tags = mappedTags,
            BannerUrl = bannerUrl,
            SyncShells = syncShells,
            IsLiveConfirmedToday = isLiveWindowToday,
            IsScheduledOpenNow = isLiveWindowToday,
            ActiveWindowStartUtc = startsAt,
            ActiveWindowEndUtc = endsAt,
            LastModifiedUtc = lastModified,
        };
    }

    private static VenueAddress? ParseFfxivVenueLocation(JsonElement el)
    {
        if (!el.TryGetProperty("location", out var loc) || loc.ValueKind != JsonValueKind.Object)
            return null;

        var worldRaw = GetString(loc, "world");
        var districtRaw = GetString(loc, "district");
        var ward = GetInt(loc, "ward");
        var plot = GetInt(loc, "plot");
        var apt = GetInt(loc, "apartment");
        var room = GetInt(loc, "room");
        var sub = loc.TryGetProperty("subdivision", out var subEl) && subEl.ValueKind == JsonValueKind.True;

        if (string.IsNullOrWhiteSpace(worldRaw) || ward is < 1 or > 30)
            return null;

        var district = MapDistrictName(districtRaw);
        if (district == HousingDistrict.Unknown)
            return null;

        WorldCatalog.TryResolveToken(worldRaw, out var worldInfo, allowGluedSuffix: false);
        var worldName = worldInfo?.Name ?? worldRaw;

        return new VenueAddress
        {
            World = worldName,
            DataCenter = worldInfo?.DataCenter ?? GetString(loc, "dataCenter"),
            Region = worldInfo?.Region ?? string.Empty,
            District = district,
            Ward = ward,
            Plot = plot is >= 1 and <= 60 ? plot : null,
            Apartment = plot is < 1 or > 60 && apt is >= 1 and <= 90 ? apt : null,
            Room = plot is >= 1 and <= 60 && room is >= 1 and <= 512 ? room : null,
            IsSubdivision = sub,
            WorldWasInferred = false,
        };
    }

    private static HousingDistrict MapDistrictName(string raw)
    {
        var lower = raw.Trim().ToLowerInvariant();
        if (lower.Contains("mist")) return HousingDistrict.Mist;
        if (lower.Contains("lavender") || lower == "lb") return HousingDistrict.LavenderBeds;
        if (lower.Contains("goblet") || lower == "gob") return HousingDistrict.Goblet;
        if (lower.Contains("shiro")) return HousingDistrict.Shirogane;
        if (lower.Contains("empy")) return HousingDistrict.Empyreum;
        return HousingDistrict.Unknown;
    }

    private static readonly HashSet<string> SkippedWebMetaTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "other", "other games", "ffxiv", "ff14", "final fantasy xiv", "final fantasy 14",
        "venue", "venues", "event", "events", "party finder", "pf", "none", "misc",
    };

    private static IReadOnlyList<string> MapWebTags(
        IReadOnlyList<string> rawTags,
        string description,
        bool isSfw,
        bool isNotSfw,
        IReadOnlyList<VenueSyncShell> syncShells)
    {
        // Extract built-in tags from description first (avoid running raw "Sync DJ" through Sync regex)
        var tags = KeywordTagger.ExtractTags(description, description).ToList();
        var seen = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);

        void AddTag(string tag)
        {
            if (!string.IsNullOrWhiteSpace(tag) && seen.Add(tag))
                tags.Add(tag);
        }

        foreach (var rawTag in rawTags)
        {
            var cleaned = rawTag.Trim().TrimStart('#').Trim();
            if (cleaned.Length < 2 || cleaned.Length > 28 || SkippedWebMetaTags.Contains(cleaned))
                continue;

            var lower = cleaned.ToLowerInvariant();
            switch (lower)
            {
                case "nightclub" or "club":
                    AddTag("Club");
                    break;
                case "bar" or "tavern" or "pub":
                    AddTag("Bar");
                    break;
                case "bath house" or "bathhouse" or "onsen" or "spa":
                    AddTag("Bathhouse");
                    break;
                case "lounge":
                    AddTag("Lounge");
                    break;
                case "cafe" or "café":
                    AddTag("Cafe");
                    break;
                case "restaurant":
                    AddTag("Cafe");
                    AddTag("Restaurant");
                    break;
                case "maid cafe":
                    AddTag("Cafe");
                    AddTag("Maid Cafe");
                    break;
                case "gambling" or "gamba":
                    AddTag("Gamba");
                    break;
                case "casino":
                    AddTag("Casino");
                    AddTag("Gamba");
                    break;
                case "deathroll" or "blackjack" or "bingo" or "roulette":
                    AddTag("Gamba");
                    AddTag(FormatDisplayTag(cleaned));
                    break;
                case "texas holdem" or "texas hold'em":
                    AddTag("Gamba");
                    AddTag("Texas Hold'em");
                    break;
                case "twitch dj" or "sync dj" or "dj" or "live dj":
                    AddTag("DJ");
                    AddTag("Music");
                    break;
                case "bards" or "bard" or "music" or "concert":
                    AddTag("Music");
                    break;
                case "open stage" or "performances" or "shows and performances":
                    AddTag("Open Stage");
                    break;
                case "dancers":
                    AddTag("Open Stage");
                    AddTag("Dancers");
                    break;
                case "photography" or "gpose":
                    AddTag("Gpose");
                    break;
                case "lgbtqia+" or "lgbtq+" or "lgbt":
                    AddTag("LGBTQ+");
                    break;
                case "24/7 open house" or "24/7":
                    AddTag("24/7");
                    break;
                case "giveaways" or "giveaway":
                    AddTag("Giveaways");
                    break;
                case "courtesans" or "vip":
                    AddTag("Courtesans");
                    break;
                case "syncshell available" or "syncshell" or "sync":
                    AddTag("Sync");
                    break;
                case "playersync" or "psync":
                    AddTag("PSync");
                    AddTag("Sync");
                    break;
                case "lightless" or "lightless sync" or "ll":
                    AddTag("LL");
                    AddTag("Sync");
                    break;
                case "snowcloak" or "snow":
                    AddTag("Snow");
                    AddTag("Sync");
                    break;
                case "rp heavy":
                    AddTag("RP");
                    AddTag("RP Heavy");
                    break;
                case "ic rp only" or "ic rp":
                    AddTag("RP");
                    AddTag("IC RP");
                    break;
                case "rp" or "roleplay":
                    AddTag("RP");
                    break;
                case "erp":
                    AddTag("ERP");
                    break;
                case "18+" or "21+" or "nsfw" or "sfw" or "afk":
                    AddTag(cleaned.ToUpperInvariant());
                    break;
                default:
                    AddTag(FormatDisplayTag(cleaned));
                    break;
            }
        }

        if (isSfw)
            AddTag("SFW");
        if (isNotSfw && !seen.Contains("18+") && !seen.Contains("21+"))
            AddTag("18+");

        foreach (var clientTag in GetTagsForSyncShells(syncShells))
            AddTag(clientTag);

        return KeywordTagger.OrderTagsByPriority(tags);
    }

    public static IReadOnlyList<string> GetTagsForSyncShells(IEnumerable<VenueSyncShell> shells)
    {
        var tags = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var shell in shells)
        {
            if (string.IsNullOrWhiteSpace(shell.Code))
                continue;

            var clientTag = shell.ClientLabel switch
            {
                "PlayerSync" => "PSync",
                "Lightless" => "LL",
                "Snowcloak" => "Snow",
                _ => null,
            };
            if (clientTag is not null && seen.Add(clientTag))
                tags.Add(clientTag);
            if (seen.Add("Sync"))
                tags.Add("Sync");
        }

        return tags;
    }

    private static string FormatDisplayTag(string raw)
    {
        var words = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w.Equals("or", StringComparison.OrdinalIgnoreCase) && i > 0)
            {
                words[i] = "or";
                continue;
            }

            if (w.Length >= 2 && w.All(c => !char.IsLetter(c) || char.IsUpper(c)))
                continue;

            words[i] = char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..].ToLowerInvariant() : string.Empty);
        }

        return string.Join(' ', words);
    }

    private static string ReadDescription(JsonElement el)
    {
        if (!el.TryGetProperty("description", out var descEl))
            return string.Empty;

        if (descEl.ValueKind == JsonValueKind.String)
            return descEl.GetString()?.Trim() ?? string.Empty;

        if (descEl.ValueKind == JsonValueKind.Array)
        {
            var lines = new List<string>();
            foreach (var p in descEl.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                    lines.Add(p.GetString()!.Trim());
            }

            return string.Join("\n", lines);
        }

        return string.Empty;
    }

    private static string ExtractFirstCleanLine(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return string.Empty;

        var firstLine = description.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;
        return firstLine.Length > 180 ? firstLine[..180].TrimEnd() + "..." : firstLine;
    }

    private static void AddUrlIfValid(List<string> urls, HashSet<string> seen, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return;

        var trimmed = rawUrl.Trim();
        if (trimmed.Length < 5)
            return;

        if (seen.Add(trimmed))
            urls.Add(trimmed);
    }

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex StripScriptStyleRegex = new(
        @"(?is)<(script|style|noscript|svg)\b[^>]*>.*?</\1>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex BlockBreakTagRegex = new(
        @"(?i)</?(?:br|p|div|li|tr|td|th|h[1-6]|hr|section|article)\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex InlineTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex ExplicitSyncShellRegex = new(
        @"(?i)\b(?<svc>playersync|lightless|snowcloak|syncshell|ps|ll|sc)\s*(?:sync\s*shell|syncshell|shell|id|code)?\s*(?:[:=]|is\s+)?(?:\r?\n\s*(?:id|code|shell)\s*[:=]\s*)?\s*(?<code>[A-Za-z0-9][A-Za-z0-9._-]{2,39})(?:(?:\s*[\(\[/,|•\-]\s*|\s+|\r?\n\s*)(?:password|pass|pw)\b\s*[:=]?\s*(?<pw>[^\s\)\],|<]{1,32})\)?)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex StandaloneLightlessMssRegex = new(
        @"(?<![A-Za-z0-9_-])(?<code>MSS-[A-Za-z0-9]{6,20})(?![A-Za-z0-9_-])(?:(?:\s*[\(\[/,|•\-]\s*|\s+|\r?\n\s*)(?:password|pass|pw)\b\s*[:=]?\s*(?<pw>[^\s\)\],|<]{1,32})\)?)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly HashSet<string> NonSyncCodeStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "on", "off", "yes", "no", "here", "open", "free", "available", "friendly", "required",
        "optional", "code", "info", "discord", "carrd", "website", "link", "links", "ask",
        "staff", "none", "tbd", "wip", "soon", "public", "private", "enabled", "disabled",
        "id", "pass", "password", "pw", "sync", "syncshell", "shell", "join", "use", "only",
        "please", "click", "check", "welcome", "rules", "menu", "server", "client", "plugin",
        "broadcast", "broadcasts", "zonesync", "group", "groups", "active", "supported", "live",
        "and", "the", "for", "with", "our", "via", "now", "all", "in", "at", "to", "from", "by", "is", "are",
    };

    private const int MaxWebsiteLinesToScan = 120;

    private static readonly Regex OgTitleMetaRegex = new(
        @"(?is)<meta\b[^>]{0,240}?(?:\b(?:property|name)\s*=\s*[""'](?:og:title|twitter:title)[""'][^>]{0,200}?\bcontent\s*=\s*[""'](?<title>[^""']{2,80})[""']|\bcontent\s*=\s*[""'](?<title>[^""']{2,80})[""'][^>]{0,200}?\b(?:property|name)\s*=\s*[""'](?:og:title|twitter:title)[""'])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex HtmlTitleTagRegex = new(
        @"(?is)<title\b[^>]{0,120}>(?<title>[^<]{2,80})</title>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly HashSet<string> GenericWebsiteTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "carrd", "home", "index", "untitled", "welcome", "info", "links", "menu", "about",
    };

    public sealed record WebsiteScrapedMetadata(
        IReadOnlyList<VenueSyncShell> Shells,
        IReadOnlyList<string> ClientTags,
        VenueAddress? Address = null,
        string? PageTitle = null);

    public static WebsiteScrapedMetadata ExtractWebsiteMetadataFromHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new WebsiteScrapedMetadata(Array.Empty<VenueSyncShell>(), Array.Empty<string>());

        try
        {
            string? pageTitle = null;
            var ogMatch = OgTitleMetaRegex.Match(html);
            var rawTitle = ogMatch.Success ? ogMatch.Groups["title"].Value : null;
            if (string.IsNullOrWhiteSpace(rawTitle))
            {
                var titleMatch = HtmlTitleTagRegex.Match(html);
                if (titleMatch.Success)
                    rawTitle = titleMatch.Groups["title"].Value;
            }

            if (!string.IsNullOrWhiteSpace(rawTitle))
            {
                var decodedTitle = WebUtility.HtmlDecode(rawTitle).Replace('\u00A0', ' ').Trim();
                if (decodedTitle.Length is >= 2 and <= 64 && !GenericWebsiteTitles.Contains(decodedTitle))
                    pageTitle = decodedTitle;
            }

            var cleaned = StripScriptStyleRegex.Replace(html, "\n");
            cleaned = BlockBreakTagRegex.Replace(cleaned, "\n");
            cleaned = InlineTagRegex.Replace(cleaned, string.Empty);
            cleaned = WebUtility.HtmlDecode(cleaned).Replace('\u00A0', ' ');

            var shells = ExtractSyncShellsFromText(cleaned);
            var clientTags = KeywordTagger.ExtractSyncClientTags(cleaned)
                .Concat(GetTagsForSyncShells(shells))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var address = ExtractExplicitHousingAddressFromWebsiteText(cleaned);
            return new WebsiteScrapedMetadata(shells, clientTags, address, pageTitle);
        }
        catch (RegexMatchTimeoutException)
        {
            return new WebsiteScrapedMetadata(Array.Empty<VenueSyncShell>(), Array.Empty<string>());
        }
    }

    private static VenueAddress? ExtractExplicitHousingAddressFromWebsiteText(string cleanedText)
    {
        if (string.IsNullOrWhiteSpace(cleanedText))
            return null;

        var lines = cleanedText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scanCount = Math.Min(lines.Length, MaxWebsiteLinesToScan);

        static bool IsExplicitWebsiteAddress(VenueAddress? addr) =>
            addr is { IsNavigable: true, WorldWasInferred: false } &&
            !string.IsNullOrWhiteSpace(addr.World) &&
            (addr.IsOutdoor || (addr.District != HousingDistrict.Unknown && addr.Ward is >= 1 and <= 30));

        // Pass 1: Single-line explicit World + Location (e.g. "Come visit on Ultros - LB W2 P10")
        for (var i = 0; i < scanCount; i++)
        {
            var line = lines[i];
            if (line.Length < 8 || line.Length > 260)
                continue;

            var parsed = LocationParser.Parse(TextNormalizer.NormalizeToPlain(line), fallbackWorld: null, preferredRegion: null);
            if (IsExplicitWebsiteAddress(parsed))
                return parsed;
        }

        // Pass 2: Adjacent 2-line Carrd address block (e.g. "Crystal - Balmung\nThe Goblet, Ward 14, Plot 30")
        for (var i = 0; i + 1 < scanCount; i++)
        {
            var l1 = lines[i];
            var l2 = lines[i + 1];
            if (l1.Length is < 3 or > 100 || l2.Length is < 5 or > 160)
                continue;

            var combined = TextNormalizer.NormalizeToPlain($"{l1} {l2}");
            var parsed = LocationParser.Parse(combined, fallbackWorld: null, preferredRegion: null);
            if (IsExplicitWebsiteAddress(parsed))
                return parsed;
        }

        return null;
    }

    public static (IReadOnlyList<VenueSyncShell> Shells, IReadOnlyList<string> ClientTags) ExtractWebsiteSyncMetadataFromHtml(string? html)
    {
        var meta = ExtractWebsiteMetadataFromHtml(html);
        return (meta.Shells, meta.ClientTags);
    }

    public static IReadOnlyList<VenueSyncShell> ExtractSyncShellsFromHtml(string? html) =>
        ExtractWebsiteSyncMetadataFromHtml(html).Shells;

    public static IReadOnlyList<VenueSyncShell> ExtractSyncShellsFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<VenueSyncShell>();

        var shells = new List<VenueSyncShell>(4);
        var byKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void AddOrUpgrade(string clientLabel, string code, string? pw)
        {
            var key = $"{clientLabel}|{code}";
            if (byKey.TryGetValue(key, out var existingIdx))
            {
                if (string.IsNullOrWhiteSpace(shells[existingIdx].Password) && !string.IsNullOrWhiteSpace(pw))
                    shells[existingIdx] = shells[existingIdx] with { Password = pw };
                return;
            }

            byKey[key] = shells.Count;
            shells.Add(new VenueSyncShell(clientLabel, code, pw));
        }

        try
        {
            foreach (Match m in ExplicitSyncShellRegex.Matches(text))
            {
                // Require explicit separator (':', '=', 'id', 'code', 'shell', or 'is') for short 2-letter tokens (PS/LL/SC)
                var svcRaw = m.Groups["svc"].Value.ToLowerInvariant();
                if (svcRaw.Length == 2 && !m.Value.Contains(':') && !m.Value.Contains('=') &&
                    !m.Value.Contains("id", StringComparison.OrdinalIgnoreCase) &&
                    !m.Value.Contains("code", StringComparison.OrdinalIgnoreCase) &&
                    !m.Value.Contains("shell", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rawCode = m.Groups["code"].Value.Trim('.', ',', ';', ':', '!', '?', ')');
                if (rawCode.Length < 3 || NonSyncCodeStopWords.Contains(rawCode))
                    continue;

                var clientLabel = svcRaw switch
                {
                    "ps" or "playersync" => "PlayerSync",
                    "ll" or "lightless" => "Lightless",
                    "sc" or "snowcloak" => "Snowcloak",
                    _ => rawCode.StartsWith("MSS-", StringComparison.OrdinalIgnoreCase) ? "Lightless" : "Sync",
                };

                var pw = m.Groups["pw"].Success ? m.Groups["pw"].Value.Trim('.', ',', ';', ')') : null;
                if (string.IsNullOrWhiteSpace(pw) || NonSyncCodeStopWords.Contains(pw))
                    pw = null;

                AddOrUpgrade(clientLabel, rawCode, pw);
            }

            foreach (Match m in StandaloneLightlessMssRegex.Matches(text))
            {
                var rawCode = m.Groups["code"].Value.Trim();
                var pw = m.Groups["pw"].Success ? m.Groups["pw"].Value.Trim('.', ',', ';', ')') : null;
                if (string.IsNullOrWhiteSpace(pw) || NonSyncCodeStopWords.Contains(pw))
                    pw = null;

                AddOrUpgrade("Lightless", rawCode, pw);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Return whatever shells were safely extracted prior to timeout
        }

        return shells;
    }

    public static IReadOnlyList<VenueSyncShell> MergeSyncShells(
        params IEnumerable<VenueSyncShell>[] lists)
    {
        var merged = new List<VenueSyncShell>(4);
        var byKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var list in lists)
        {
            foreach (var shell in list)
            {
                if (string.IsNullOrWhiteSpace(shell.Code))
                    continue;

                var key = $"{shell.ClientLabel}|{shell.Code}";
                if (byKey.TryGetValue(key, out var idx))
                {
                    if (string.IsNullOrWhiteSpace(merged[idx].Password) && !string.IsNullOrWhiteSpace(shell.Password))
                        merged[idx] = merged[idx] with { Password = shell.Password };
                    continue;
                }

                byKey[key] = merged.Count;
                merged.Add(shell);
            }
        }

        return merged;
    }

    private static string? SanitizeHttpsImageUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return null;
        if (uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) || uri.IsLoopback || uri.IsUnc || !string.IsNullOrEmpty(uri.UserInfo))
            return null;

        return uri.AbsoluteUri;
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n)
            ? n
            : 0;

    private static DateTimeOffset? GetDateTimeOffset(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val) || val.ValueKind != JsonValueKind.String)
            return null;

        return DateTimeOffset.TryParse(val.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.ToUniversalTime()
            : null;
    }
}
