using AdvancedPartyFinder.Core.Consolidation;
using AdvancedPartyFinder.Core.Ml;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class MultiRegionAndWebDirectoryTests
{
    [Fact]
    public void ResolvesOceShortWorldAliasesAndJpKatakanaWorlds()
    {
        TestAssert.True(WorldCatalog.TryResolveToken("Seph", out var seph));
        TestAssert.Equal("Sephirot", seph!.Name);
        TestAssert.Equal("Materia", seph.DataCenter);
        TestAssert.Equal("OCE", seph.Region);

        TestAssert.True(WorldCatalog.TryResolveToken("Zurv", out var zurv));
        TestAssert.Equal("Zurvan", zurv!.Name);

        TestAssert.True(WorldCatalog.TryResolveToken("トンベリ", out var tonberry));
        TestAssert.Equal("Tonberry", tonberry!.Name);
        TestAssert.Equal("Elemental", tonberry.DataCenter);
        TestAssert.Equal("JP", tonberry.Region);

        TestAssert.True(WorldCatalog.TryResolveToken("グングニル", out var gungnir));
        TestAssert.Equal("Gungnir", gungnir!.Name);
    }

    [Fact]
    public void ParsesFrenchAndGermanHousingAddresses()
    {
        var fr = LocationParser.Parse("Moogle Brumée Secteur 12 Terrain 30 - Taverne RP!");
        TestAssert.NotNull(fr);
        TestAssert.Equal("Moogle", fr!.World);
        TestAssert.Equal(HousingDistrict.Mist, fr.District);
        TestAssert.Equal(12, fr.Ward);
        TestAssert.Equal(30, fr.Plot);

        var frApt = LocationParser.Parse("Louisoix Lavandière Secteur 4 Annexe Appartement 12");
        TestAssert.NotNull(frApt);
        TestAssert.Equal("Louisoix", frApt!.World);
        TestAssert.Equal(HousingDistrict.LavenderBeds, frApt.District);
        TestAssert.Equal(4, frApt.Ward);
        TestAssert.Equal(12, frApt.Apartment);
        TestAssert.True(frApt.IsSubdivision);

        var de = LocationParser.Parse("Shiva Kelchkuppe Bezirk 5 Grundstück 14 - Ab 18 Kneipe");
        TestAssert.NotNull(de);
        TestAssert.Equal("Shiva", de!.World);
        TestAssert.Equal(HousingDistrict.Goblet, de.District);
        TestAssert.Equal(5, de.Ward);
        TestAssert.Equal(14, de.Plot);

        var deSubApt = LocationParser.Parse("Odin Dorf des Nebels Bezirk 8 Erweiterung Wohnung 3");
        TestAssert.NotNull(deSubApt);
        TestAssert.Equal("Odin", deSubApt!.World);
        TestAssert.Equal(HousingDistrict.Mist, deSubApt.District);
        TestAssert.Equal(8, deSubApt.Ward);
        TestAssert.Equal(3, deSubApt.Apartment);
        TestAssert.True(deSubApt.IsSubdivision);
    }

    [Fact]
    public void ParsesJapaneseHousingAddressesAndCompactDistrictPairs()
    {
        var jpPlot = LocationParser.Parse("グングニル ミスト12区30番地 雑談カフェ営業中！");
        TestAssert.NotNull(jpPlot);
        TestAssert.Equal("Gungnir", jpPlot!.World);
        TestAssert.Equal(HousingDistrict.Mist, jpPlot.District);
        TestAssert.Equal(12, jpPlot.Ward);
        TestAssert.Equal(30, jpPlot.Plot);

        var jpCompact = LocationParser.Parse("トンベリ ラベ8-45 21時〜24時 RP店");
        TestAssert.NotNull(jpCompact);
        TestAssert.Equal("Tonberry", jpCompact!.World);
        TestAssert.Equal(HousingDistrict.LavenderBeds, jpCompact.District);
        TestAssert.Equal(8, jpCompact.Ward);
        TestAssert.Equal(45, jpCompact.Plot);

        var jpApt = LocationParser.Parse("ゴブ第5区拡張街アパルトメント2号室", fallbackWorld: "Chocobo");
        TestAssert.NotNull(jpApt);
        TestAssert.Equal("Chocobo", jpApt!.World);
        TestAssert.Equal(HousingDistrict.Goblet, jpApt.District);
        TestAssert.Equal(5, jpApt.Ward);
        TestAssert.Equal(2, jpApt.Apartment);
        TestAssert.True(jpApt.IsSubdivision);
    }

    [Fact]
    public void ParsesOceEuAndJpSchedules()
    {
        var refUtc = new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);

        var nz = ScheduleParser.Parse("Sephirot Club Night 8-11pm NZDT!", refUtc);
        TestAssert.NotNull(nz);
        TestAssert.True(nz!.HasTimezone);
        TestAssert.Equal("NZDT", nz.SourceTimeZoneLabel);
        TestAssert.Equal(7, nz.StartUtc!.Value.Hour);
        TestAssert.Equal(10, nz.EndUtc!.Value.Hour);

        var fr = ScheduleParser.Parse("Taverne ouverte 21h-00h ST", refUtc);
        TestAssert.NotNull(fr);
        TestAssert.True(fr!.HasTimezone);
        TestAssert.Equal("ST", fr.SourceTimeZoneLabel);
        TestAssert.Equal(21, fr.StartUtc!.Value.Hour);
        TestAssert.Equal(0, fr.EndUtc!.Value.Hour);

        var de = ScheduleParser.Parse("Badehaus 20-23 Uhr MEZ", refUtc);
        TestAssert.NotNull(de);
        TestAssert.True(de!.HasTimezone);
        TestAssert.Equal("MEZ", de.SourceTimeZoneLabel);
        TestAssert.Equal(19, de.StartUtc!.Value.Hour);
        TestAssert.Equal(22, de.EndUtc!.Value.Hour);

        var jp = ScheduleParser.Parse("カフェ営業中 21時半〜24時", refUtc);
        TestAssert.NotNull(jp);
        TestAssert.True(jp!.HasTimezone);
        TestAssert.Equal("JST", jp.SourceTimeZoneLabel);
        TestAssert.Equal(12, jp.StartUtc!.Value.Hour);
        TestAssert.Equal(30, jp.StartUtc!.Value.Minute);
        TestAssert.Equal(15, jp.EndUtc!.Value.Hour);
    }

    [Fact]
    public void TagsLocalizedFrDeJpVenues()
    {
        var deTags = KeywordTagger.ExtractTags("Ab 18 Badehaus & Kneipe mit Live DJ", "Ab 18 Badehaus & Kneipe mit Live DJ");
        TestAssert.Contains("18+", deTags);
        TestAssert.Contains("Bathhouse", deTags);
        TestAssert.Contains("Bar", deTags);
        TestAssert.Contains("DJ", deTags);

        var jpTags = KeywordTagger.ExtractTags("雑談カフェ RP店 カジノ 24時間営業", "雑談カフェ RP店 カジノ 24時間営業");
        TestAssert.Contains("Cafe", jpTags);
        TestAssert.Contains("RP", jpTags);
        TestAssert.Contains("Gamba", jpTags);
        TestAssert.Contains("24/7", jpTags);
    }

    [Fact]
    public void ParsesFfxivVenuesAndPartakeJsonAndMergesAllThreeModes()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        var ffxivVenuesJson = """
        [
          {
            "id": "ccChWXT9YdFn",
            "name": "Rapture",
            "approved": true,
            "sfw": false,
            "bannerUri": "https://cdn.ffxivvenues.com/banners/rapture.webp",
            "description": ["A sultry nightclub on Materia.", "Come dance!"],
            "location": {
              "dataCenter": "Materia",
              "world": "Zurvan",
              "district": "Goblet",
              "ward": 10,
              "plot": 30,
              "subdivision": false
            },
            "website": "https://rapture.example.com",
            "discord": "https://discord.gg/rapture",
            "mareCode": "RAPTURE-SYNC",
            "marePassword": "dance",
            "tags": ["Club", "DJ", "18+"],
            "scheduleOverrides": [],
            "resolution": {
              "start": "2026-12-28T10:00:00Z",
              "end": "2026-12-28T14:00:00Z",
              "isNow": true
            },
            "lastModified": "2026-12-20T08:00:00Z"
          },
          {
            "id": "liveOverride1",
            "name": "Starlight Cafe",
            "approved": true,
            "sfw": true,
            "description": ["Cozy RP cafe open right now!"],
            "location": {
              "dataCenter": "Aether",
              "world": "Gilgamesh",
              "district": "Mist",
              "ward": 4,
              "plot": 12
            },
            "website": "https://starlight.carrd.co",
            "tags": ["Cafe", "RP"],
            "scheduleOverrides": [
              {
                "open": true,
                "start": "2026-12-28T11:00:00Z",
                "end": "2026-12-28T15:00:00Z"
              }
            ],
            "resolution": { "isNow": true },
            "lastModified": "2026-12-28T11:05:00Z"
          },
          {
            "id": "unapprovedDraft",
            "name": "Hidden Draft",
            "approved": false,
            "location": { "world": "Balmung", "district": "Mist", "ward": 1, "plot": 1 }
          }
        ]
        """;

        var ffxivRecords = WebDirectoryParsers.ParseFfxivVenuesJson(ffxivVenuesJson, now);
        TestAssert.Equal(2, ffxivRecords.Count);

        var rapture = TestAssert.Single(ffxivRecords, r => r.SourceId == "ccChWXT9YdFn");
        // Hidden legacy mareCode/marePassword from ffxivvenues.com must be ignored
        TestAssert.Equal(0, rapture.SyncShells.Count);
        TestAssert.False(rapture.Tags.Contains("Sync", StringComparer.OrdinalIgnoreCase));
        TestAssert.Equal("https://cdn.ffxivvenues.com/banners/rapture.webp", rapture.BannerUrl);
        TestAssert.False(rapture.IsLiveConfirmedToday);
        TestAssert.True(rapture.IsScheduledOpenNow);

        var starlight = TestAssert.Single(ffxivRecords, r => r.SourceId == "liveOverride1");
        TestAssert.True(starlight.IsLiveConfirmedToday);
        TestAssert.Contains("SFW", starlight.Tags);

        var partakeJson = """
        {
          "data": {
            "activeEvents": [
              {
                "id": "9001",
                "title": "Lunar Lounge Night",
                "description": "Chill music at Mist W2 P18! PS: LUNAR-2026 (pw: moon)",
                "location": "Mist W2 P18",
                "startsAt": "2026-12-28T11:00:00Z",
                "endsAt": "2026-12-28T15:00:00Z",
                "updatedAt": "2026-12-28T10:30:00Z",
                "ageRating": "MATURE",
                "launchUrl": "https://lunar.example.com",
                "attachments": ["https://cdn.partake.gg/events/9001-banner.png"],
                "tags": ["Lounge", "Music"],
                "locationData": { "dataCenter": "Primal", "server": "Famfrit" }
              }
            ],
            "events": [
              {
                "id": "9001",
                "title": "Lunar Lounge Night",
                "description": "Duplicate should be deduped",
                "startsAt": "2026-12-28T11:00:00Z",
                "endsAt": "2026-12-28T15:00:00Z"
              },
              {
                "id": "9002",
                "title": "Expired Party",
                "description": "Already ended",
                "startsAt": "2026-12-27T08:00:00Z",
                "endsAt": "2026-12-27T12:00:00Z"
              }
            ]
          }
        }
        """;

        var partakeRecords = WebDirectoryParsers.ParsePartakeEventsJson(partakeJson, now);
        TestAssert.Equal(1, partakeRecords.Count);
        TestAssert.Equal("Lunar Lounge Night", partakeRecords[0].Name);
        TestAssert.True(partakeRecords[0].IsLiveConfirmedToday);
        TestAssert.NotNull(partakeRecords[0].Address);
        TestAssert.Equal("Famfrit", partakeRecords[0].Address!.World);
        TestAssert.Equal("https://cdn.partake.gg/events/9001-banner.png", partakeRecords[0].BannerUrl);
        TestAssert.Equal(1, partakeRecords[0].SyncShells.Count);
        TestAssert.Equal("PlayerSync", partakeRecords[0].SyncShells[0].ClientLabel);
        TestAssert.Equal("LUNAR-2026", partakeRecords[0].SyncShells[0].Code);
        TestAssert.Equal("moon", partakeRecords[0].SyncShells[0].Password);
        TestAssert.Contains("18+", partakeRecords[0].Tags);
        TestAssert.Contains("Sync", partakeRecords[0].Tags);

        // Build 1 live PF venue matching Starlight Cafe's address (Gilgamesh Mist W4 P12)
        var pfListings = new[]
        {
            new RawPfListing
            {
                ListingId = 1001,
                CreatorName = "Shouter One",
                HomeWorld = "Gilgamesh",
                CurrentWorld = "Gilgamesh",
                RawDescription = "Starlight Cafe open now! Gilgamesh Mist W4 P12",
                Category = "Other",
                IsOtherCategory = true,
                LastSeenUtc = now,
            },
        };
        var pfVenues = VenueConsolidator.Consolidate(pfListings);
        var allWeb = ffxivRecords.Concat(partakeRecords).ToList();

        // Mode 1: EnrichOnly -> 1 venue (Starlight enriched, 0 web-only added)
        var enrichedOnly = VenueConsolidator.MergeWithWebDirectory(pfVenues, allWeb, WebVenueDisplayMode.EnrichOnly, now);
        TestAssert.Equal(1, enrichedOnly.Count);
        TestAssert.False(enrichedOnly[0].IsWebOnly);
        TestAssert.Contains("FFXIV Venues", enrichedOnly[0].WebSources);
        TestAssert.Contains("https://starlight.carrd.co", enrichedOnly[0].Urls);

        // Mode 2: IncludeLiveConfirmed -> Starlight (PF) + Lunar Lounge Night (Partake live), skips Rapture (scheduled-only)
        var withLive = VenueConsolidator.MergeWithWebDirectory(pfVenues, allWeb, WebVenueDisplayMode.IncludeLiveConfirmed, now);
        TestAssert.Equal(2, withLive.Count);
        var lunar = TestAssert.Single(withLive, v => v.IsWebOnly);
        TestAssert.Equal("Lunar Lounge Night", lunar.DisplayName);
        TestAssert.True(lunar.IsWebLiveConfirmed);

        // Mode 3: IncludeScheduledOpen -> Starlight (PF) + Lunar (Web live) + Rapture (Web? scheduled)
        var withSched = VenueConsolidator.MergeWithWebDirectory(pfVenues, allWeb, WebVenueDisplayMode.IncludeScheduledOpen, now);
        TestAssert.Equal(3, withSched.Count);
        var raptureRow = TestAssert.Single(withSched, v => v.DisplayName == "Rapture");
        TestAssert.True(raptureRow.IsWebOnly);
        TestAssert.False(raptureRow.IsWebLiveConfirmed);
        TestAssert.Equal(0, raptureRow.SyncShells.Count);
        TestAssert.Equal("https://cdn.ffxivvenues.com/banners/rapture.webp", raptureRow.WebBannerUrl);
    }

    [Fact]
    public void ExtractsPlayerSyncAndLightlessFromCarrdHtmlAndLivePfAds()
    {
        var carrdHtml = """
        <html><body>
          <script>var PS = "ignored";</script>
          <section id="sync">
            <p><strong>PlayerSync</strong>: <code>The_Muses</code><br />Password: <code>velvet</code></p>
            <p><strong>Lightless:</strong> MSS-9CRHVD46TN6Z | PW: starlight</p>
          </section>
        </body></html>
        """;

        var shells = WebDirectoryParsers.ExtractSyncShellsFromHtml(carrdHtml);
        TestAssert.Equal(2, shells.Count);

        var ps = TestAssert.Single(shells, s => s.ClientLabel == "PlayerSync");
        TestAssert.Equal("The_Muses", ps.Code);
        TestAssert.Equal("velvet", ps.Password);

        var ll = TestAssert.Single(shells, s => s.ClientLabel == "Lightless");
        TestAssert.Equal("MSS-9CRHVD46TN6Z", ll.Code);
        TestAssert.Equal("starlight", ll.Password);

        // Also verify live PF ad without web match extracts SyncShells directly
        var pf = VenueConsolidator.Consolidate(new[]
        {
            new RawPfListing
            {
                ListingId = 2001,
                CreatorName = "Host One",
                HomeWorld = "Malboro",
                CurrentWorld = "Malboro",
                RawDescription = "The Bassment open now! Malboro Mist W29 P34 | PS: Bassment (pw: pizza)",
                Category = "Other",
                IsOtherCategory = true,
                LastSeenUtc = DateTimeOffset.UtcNow,
            },
        });
        TestAssert.Equal(1, pf.Count);
        TestAssert.Equal(1, pf[0].SyncShells.Count);
        TestAssert.Equal("PlayerSync", pf[0].SyncShells[0].ClientLabel);
        TestAssert.Equal("Bassment", pf[0].SyncShells[0].Code);
        TestAssert.Equal("pizza", pf[0].SyncShells[0].Password);
        TestAssert.Contains("PSync", pf[0].Tags);
        TestAssert.Contains("Sync", pf[0].Tags);
    }

    [Fact]
    public void ImportsAndNormalizesWebDirectoryTagsAndSyncClientTags()
    {
        var now = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero);
        var json = """
        [
          {
            "id": "tagTest1",
            "name": "Velvet Lounge",
            "approved": true,
            "sfw": false,
            "description": ["Chill club with tarot readings and live music."],
            "location": { "dataCenter": "Crystal", "world": "Balmung", "district": "Mist", "ward": 5, "plot": 12 },
            "tags": ["Nightclub", "Photography", "Sync DJ", "Tarot", "Triple triad", "Truth or dare", "Pillow", "Drink", "Food", "Other", "Other Games"],
            "resolution": { "isNow": true }
          }
        ]
        """;

        var recs = WebDirectoryParsers.ParseFfxivVenuesJson(json, now);
        TestAssert.Equal(1, recs.Count);
        var tags = recs[0].Tags;

        // Canonical synonym mappings
        TestAssert.Contains("Club", tags);
        TestAssert.Contains("Gpose", tags);
        TestAssert.Contains("DJ", tags);
        TestAssert.Contains("Music", tags);
        TestAssert.Contains("18+", tags);

        // "Sync DJ" must NOT falsely trigger mod-sync [Sync]
        TestAssert.False(tags.Contains("Sync", StringComparer.OrdinalIgnoreCase));

        // Distinct directory tags preserved in clean Title Case, bucket noise dropped
        TestAssert.Contains("Tarot", tags);
        TestAssert.Contains("Triple Triad", tags);
        TestAssert.Contains("Truth or Dare", tags);
        TestAssert.Contains("Pillow", tags);
        TestAssert.Contains("Drink", tags);
        TestAssert.Contains("Food", tags);
        TestAssert.False(tags.Contains("Other", StringComparer.OrdinalIgnoreCase));
        TestAssert.False(tags.Contains("Other Games", StringComparer.OrdinalIgnoreCase));

        // Priority ordering: core APF tags (18+, DJ, Club) appear before extra web tags (Drink, Food, Tarot)
        var idxClub = tags.ToList().IndexOf("Club");
        var idxDrink = tags.ToList().IndexOf("Drink");
        TestAssert.True(idxClub >= 0 && idxDrink > idxClub, $"Expected Club ({idxClub}) before Drink ({idxDrink}).");

        // Carrd HTML with Broadcast-only PlayerSync + Snowcloak mentions (no inline ID) + "P.S." false-positive guard
        var broadcastHtml = "<p>Join our PlayerSync Broadcast or Snowcloak shell in Discord!</p>";
        var (bShells, bTags) = WebDirectoryParsers.ExtractWebsiteSyncMetadataFromHtml(broadcastHtml);
        TestAssert.Equal(0, bShells.Count);
        TestAssert.Contains("PSync", bTags);
        TestAssert.Contains("Snow", bTags);
        TestAssert.Contains("Sync", bTags);

        var postscriptTags = KeywordTagger.ExtractSyncClientTags("P.S. bring your friends! Sync DJ tonight!");
        TestAssert.Equal(0, postscriptTags.Count);
    }

    [Fact]
    public void BridgesFragmentedEncoderDescSpansWithoutSwissCheeseDashes()
    {
        var text = "Come Hang!  WI-FI is on! Come talk, dance, chill or just afk. See you @ Siren Goblet W7 P17";
        DecodedSpan SpanOf(string label, string sub)
        {
            var idx = text.IndexOf(sub, StringComparison.Ordinal);
            return new DecodedSpan(label, idx, idx + sub.Length, sub);
        }

        var pred = new EncoderModelPrediction(
            IsVenue: true,
            VenueProbability: 0.99f,
            Tags: ["AFK"],
            Spans:
            [
                SpanOf("DESC", "Come Hang!"),
                SpanOf("DESC", "FI"),
                SpanOf("DESC", "on!"),
                SpanOf("DESC", "talk, dance, chill or just afk."),
                SpanOf("WORLD", "Siren"),
                SpanOf("DISTRICT", "Goblet"),
                SpanOf("WARD", "W7"),
                SpanOf("PLOT", "P17"),
            ]);

        var flavor = FlavorDescriptionExtractor.ExtractForEncoderListing(text, "Come Hang", pred, Array.Empty<string>(), null);
        TestAssert.False(flavor.Contains("—"), $"Expected no Swiss-cheese em-dashes, got: {flavor}");
        TestAssert.Equal("WI-FI is on! Come talk, dance, chill or just afk.", flavor);
    }

    [Fact]
    public void DecodesAttachedShapeLettersAndParsesPluralWeekdaysCentralTimezoneAndHiringOnly()
    {
        // SeIconChar.Triangle (U+E04D) + SeIconChar.Circle (U+E04A): △P◯CRYPH△-X -> APOCRYPHA-X
        var rawApocrypha = "\uE04DP\uE04ACRYPH\uE04D-X IS HIRING [18+] |Tuesdays 9PM-1AM EST | Like dark aesthetics and want a place to call home? †Send me a tell†";
        var norm = TextNormalizer.Normalize(rawApocrypha);
        TestAssert.True(norm.NormalizedText.StartsWith("APOCRYPHA-X IS HIRING", StringComparison.Ordinal), $"Got: {norm.NormalizedText}");
        TestAssert.Equal("APOCRYPHA-X", VenueNameExtractor.Extract(norm, [], null, "Recruiter"));

        // Standalone space-flanked shapes must remain decorative spaces, not stray letters
        var standaloneShapes = TextNormalizer.NormalizeToPlain("\uE04D Velvet Club \uE04D");
        TestAssert.Equal("Velvet Club", standaloneShapes);

        // Plural weekdays ("Tuesdays", "FRIDAYS") & spelled-out "Central" timezone
        var refMonday = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero); // Monday
        var tueSched = ScheduleParser.Parse(norm.NormalizedText, refMonday);
        TestAssert.NotNull(tueSched);
        TestAssert.True(tueSched!.ParsedFromDayOfWeek);
        TestAssert.Equal("EST", tueSched.SourceTimeZoneLabel);

        var whiteRabbit = "♥The White Rabbit IS HIRING Courts, Gamba Master, Dancers, Bartenders for FRIDAYS 8-11PM Central! Join PF for more info!";
        var friSched = ScheduleParser.Parse(whiteRabbit, refMonday);
        TestAssert.NotNull(friSched);
        TestAssert.True(friSched!.ParsedFromDayOfWeek);
        TestAssert.Equal("CT", friSched.SourceTimeZoneLabel);

        // Non-venues (walk-up RP & freelancer seeking work) and Hiring-Only PFs are all IsLikelyVenue = false even with permissive ML encoder
        var mockEncoder = new PermissiveMockEncoder();
        var listings = new[]
        {
            new RawPfListing { ListingId = 1, CreatorName = "A", HomeWorld = "Balmung", CurrentWorld = "Balmung", Category = "Other", IsOtherCategory = true, RawDescription = "[RP] A particularly gloomy xaela has been spotted collecting herbs in the Black Shroud. (/tell for info!)" },
            new RawPfListing { ListingId = 2, CreatorName = "B", HomeWorld = "Balmung", CurrentWorld = "Balmung", Category = "Other", IsOtherCategory = true, RawDescription = "♡ gamba dealer looking for steady venue work. can deal blackjack, marbles, bingo, slots, plinko, or scratchers." },
            new RawPfListing { ListingId = 3, CreatorName = "C", HomeWorld = "Balmung", CurrentWorld = "Balmung", Category = "Other", IsOtherCategory = true, RawDescription = "★LUXURIA★ HIRING SFW STAFF! Host! Concierge! Bartender! Photographer! Good Vibes! Community! /tell for more info! ♥" },
            new RawPfListing { ListingId = 4, CreatorName = "D", HomeWorld = "Balmung", CurrentWorld = "Balmung", Category = "Other", IsOtherCategory = true, RawDescription = rawApocrypha },
            new RawPfListing { ListingId = 5, CreatorName = "E", HomeWorld = "Balmung", CurrentWorld = "Balmung", Category = "Other", IsOtherCategory = true, RawDescription = whiteRabbit },
        };

        var consolidated = VenueConsolidator.Consolidate(listings, encoderProvider: mockEncoder);
        TestAssert.Equal(5, consolidated.Count);
        foreach (var v in consolidated)
            TestAssert.False(v.IsLikelyVenue, $"Expected IsLikelyVenue=false for: {v.DisplayName} ({v.PrimaryNormalizedDescription})");

        var hiringRows = consolidated.Where(v => v.IsHiringOnly).ToList();
        TestAssert.Equal(3, hiringRows.Count);
        foreach (var h in hiringRows)
            TestAssert.Contains("Hiring", h.Tags);
    }

    [Fact]
    public void SnapsMidPhraseOvershotBioNameAndParsesOutdoorLocations()
    {
        // 1. Mid-phrase BIO NAME overshoot: "ELUDED ECSTASY Best" before " Glams 2026 is OPEN" -> "ELUDED ECSTASY"
        var eludedText = "ELUDED ECSTASY Best Glams 2026 is OPEN | 150M in Prizes | Bingo | DRT | Gamba | Glam | Gpose | Dyn-Mad-LB-27-41";
        DecodedSpan EludedSpan(string label, string sub)
        {
            var idx = eludedText.IndexOf(sub, StringComparison.Ordinal);
            return new DecodedSpan(label, idx, idx + sub.Length, sub);
        }

        var overshotEncoder = new FixedPredictionEncoder(new EncoderModelPrediction(
            IsVenue: true,
            VenueProbability: 0.99f,
            Tags: ["Gamba", "Giveaways", "Gpose"],
            Spans:
            [
                EludedSpan("NAME", "ELUDED ECSTASY Best"),
                EludedSpan("DESC", "Glams 2026 is OPEN | 150M in Prizes | Bingo | DRT | Gamba | Glam | Gpose"),
                EludedSpan("WORLD", "Mad"),
                EludedSpan("DISTRICT", "LB"),
                EludedSpan("WARD", "27"),
                EludedSpan("PLOT", "41"),
            ]));

        var parsedEluded = VenueConsolidator.ParseListing(new RawPfListing
        {
            ListingId = 99,
            CreatorName = "Host",
            HomeWorld = "Maduin",
            CurrentWorld = "Maduin",
            Category = "Other",
            IsOtherCategory = true,
            RawDescription = eludedText,
        }, encoderProvider: overshotEncoder);

        TestAssert.Equal("ELUDED ECSTASY", parsedEluded.ExtractedName);
        TestAssert.True(parsedEluded.FlavorDescription.StartsWith("Best Glams 2026", StringComparison.Ordinal), $"Got: {parsedEluded.FlavorDescription}");

        // 2. Outdoor event locations: "Golem, Costa del Sol" and "Sera, Mist, Ward 6 Beach" / "Sera, Mist 6 Beach"
        var costa = LocationParser.Parse("Summer Beach Bash! Live DJs & Fireworks @ Golem, Costa del Sol 8pm-12am EST");
        TestAssert.NotNull(costa);
        TestAssert.True(costa!.IsOutdoor);
        TestAssert.True(costa.IsNavigable);
        TestAssert.Equal("Golem", costa.World);
        TestAssert.Equal("Costa del Sol", costa.LifestreamAetheryte);
        TestAssert.Equal("Golem · Costa del Sol", costa.DisplayString);

        var wardBeach1 = LocationParser.Parse("Starlight Beach Party @ Sera, Mist, Ward 6 Beach!");
        TestAssert.NotNull(wardBeach1);
        TestAssert.True(wardBeach1!.HasWardOnly);
        TestAssert.Equal("Seraph", wardBeach1.World);
        TestAssert.Equal(HousingDistrict.Mist, wardBeach1.District);
        TestAssert.Equal(6, wardBeach1.Ward);
        TestAssert.Equal("Beach", wardBeach1.Landmark);
        TestAssert.Equal("Seraph · Mist · W6 (Beach)", wardBeach1.DisplayString);
        TestAssert.Equal("Seraph Mist w6", wardBeach1.ToLifestreamArguments());

        var wardBeach2 = LocationParser.Parse("Pool & Beach Bash @ Sera, Mist 6 Beach!");
        TestAssert.NotNull(wardBeach2);
        TestAssert.Equal("Seraph · Mist · W6 (Beach)", wardBeach2!.DisplayString);
    }

    private sealed class PermissiveMockEncoder : IEncoderPredictionProvider
    {
        public bool IsEnabledAndReady => true;
        public EncoderModelPrediction? TryGetOrEnqueue(string normalizedText) =>
            new(IsVenue: true, VenueProbability: 0.85f, Tags: [], Spans: []);
    }

    private sealed class FixedPredictionEncoder(EncoderModelPrediction prediction) : IEncoderPredictionProvider
    {
        public bool IsEnabledAndReady => true;
        public EncoderModelPrediction? TryGetOrEnqueue(string normalizedText) => prediction;
    }
}
