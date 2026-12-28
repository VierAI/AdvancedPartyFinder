using System.Text.Json;
using AdvancedPartyFinder.Core.Consolidation;
using AdvancedPartyFinder.Core.Ml;
using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class ApfEncoderParityTests
{
    private sealed class SyncEncoderProvider(ApfOnnxEncoder encoder) : IEncoderPredictionProvider
    {
        public bool IsEnabledAndReady => true;
        public EncoderModelPrediction? TryGetOrEnqueue(string normalizedDescription) =>
            encoder.PredictSingle(normalizedDescription);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "AdvancedPartyFinder", "Assets", "Encoder")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing AdvancedPartyFinder/Assets/Encoder.");
    }

    [Fact]
    public void MatchesPythonParityVectorsOnAll105Cases()
    {
        var root = FindRepoRoot();
        var modelDir = Path.Combine(root, "AdvancedPartyFinder", "Assets", "Encoder");
        var parityPath = Path.Combine(root, "AdvancedPartyFinder.Tests", "TestData", "Encoder", "parity_vectors.jsonl");

        using var encoder = new ApfOnnxEncoder(modelDir, intraOpThreads: 2, interOpThreads: 1);

        int total = 0, tokExact = 0, offExact = 0, venueExact = 0, tagExact = 0, bioExact = 0, spanExact = 0;
        float maxVenueDiff = 0f, maxTagDiff = 0f;

        foreach (var line in File.ReadLines(parityPath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            total++;
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            var text = r.GetProperty("text").GetString()!;
            var pyIds = r.GetProperty("input_ids").EnumerateArray().Select(e => e.GetInt64()).ToArray();
            var pyOffs = r.GetProperty("utf16_offsets").EnumerateArray()
                .Select(e => new TokenOffset(e[0].GetInt32(), e[1].GetInt32())).ToArray();
            var pyVenueLogit = r.GetProperty("is_venue_logit").GetSingle();
            var pyVenuePred = r.GetProperty("is_venue_pred").GetBoolean();
            var pyTagLogits = r.GetProperty("tag_logits").EnumerateArray().Select(e => e.GetSingle()).ToArray();
            var pyTags = r.GetProperty("tags_pred").EnumerateArray().Select(e => e.GetString()!).ToArray();
            var pyBioIds = r.GetProperty("bio_label_ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            var pySpans = r.GetProperty("spans_pred").EnumerateArray()
                .Select(e => $"{e.GetProperty("label").GetString()}:{e.GetProperty("text").GetString()}").ToArray();

            var raw = encoder.PredictRaw(text);
            if (raw.Encoded.InputIds.SequenceEqual(pyIds)) tokExact++;
            if (raw.Encoded.Offsets.SequenceEqual(pyOffs)) offExact++;

            maxVenueDiff = Math.Max(maxVenueDiff, Math.Abs(raw.VenueLogit - pyVenueLogit));
            if (raw.Prediction.IsVenue == pyVenuePred) venueExact++;

            for (var j = 0; j < pyTagLogits.Length; j++)
                maxTagDiff = Math.Max(maxTagDiff, Math.Abs(raw.TagLogits[j] - pyTagLogits[j]));

            if (raw.Prediction.Tags.SequenceEqual(pyTags)) tagExact++;
            if (raw.BioLabelIds.SequenceEqual(pyBioIds)) bioExact++;

            var csSpans = raw.Prediction.Spans.Select(sp => $"{sp.Label}:{sp.Text}").ToArray();
            if (csSpans.SequenceEqual(pySpans)) spanExact++;
        }

        Console.WriteLine(
            $"  [PARITY] total={total} tok={tokExact}/{total} off={offExact}/{total} venue={venueExact}/{total} tags={tagExact}/{total} bio={bioExact}/{total} spans={spanExact}/{total} maxDiff(v={maxVenueDiff:F4},t={maxTagDiff:F4})");

        TestAssert.Equal("apf-encoder-v2", encoder.SchemaVersion);
        TestAssert.Equal(105, total);
        TestAssert.Equal(total, tokExact);
        TestAssert.Equal(total, offExact);
        TestAssert.Equal(total, venueExact);
        TestAssert.Equal(total, tagExact);
        TestAssert.True(bioExact >= 100, $"Expected raw BIO exact >= 100/105, got {bioExact}/{total}");
        TestAssert.True(spanExact >= 100, $"Expected decoded span exact >= 100/105, got {spanExact}/{total}");
        TestAssert.True(maxVenueDiff < 0.40f, $"Expected maxVenueDiff < 0.40, got {maxVenueDiff}");
        TestAssert.True(maxTagDiff < 0.55f, $"Expected maxTagDiff < 0.55, got {maxTagDiff}");
    }

    [Fact]
    public void ResolvesAll23StressTestLocationsAndDescriptions()
    {
        var root = FindRepoRoot();
        var modelDir = Path.Combine(root, "AdvancedPartyFinder", "Assets", "Encoder");
        var stressPath = Path.Combine(root, "AdvancedPartyFinder.Tests", "TestData", "Encoder", "stress.jsonl");

        using var encoder = new ApfOnnxEncoder(modelDir, intraOpThreads: 2, interOpThreads: 1);
        var provider = new SyncEncoderProvider(encoder);

        var rows = File.ReadLines(stressPath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l =>
            {
                using var doc = JsonDocument.Parse(l);
                return (
                    Id: doc.RootElement.GetProperty("id").GetString()!,
                    Text: doc.RootElement.GetProperty("text").GetString()!
                );
            })
            .ToList();

        TestAssert.Equal(23, rows.Count);

        var byId = new Dictionary<string, ConsolidatedVenue>();
        ulong nextId = 9000;
        foreach (var (id, text) in rows)
        {
            var raw = new RawPfListing
            {
                ListingId = nextId++,
                CreatorName = "Test Host",
                HomeWorld = "Famfrit",
                CurrentWorld = "Famfrit",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = text,
                SecondsRemaining = 1800,
            };

            var venue = TestAssert.Single(VenueConsolidator.Consolidate([raw], preferredRegion: "NA", encoderProvider: provider));
            TestAssert.NotNull(venue.Address, $"Expected navigable address for {id}");
            TestAssert.True(venue.Address!.IsNavigable, $"Expected IsNavigable for {id}, got {venue.Address.DisplayString}");
            byId[id] = venue;
        }

        // s01: FC Mansion showcase -> is_venue=false, Midgard Goblet W5 P30
        var s01 = byId["s01_mansion"];
        TestAssert.False(s01.IsLikelyVenue, "Expected FC Mansion showcase to have IsLikelyVenue=false");
        TestAssert.Equal("Midgardsormr", s01.Address!.World);
        TestAssert.Equal(HousingDistrict.Goblet, s01.Address.District);
        TestAssert.Equal(5, s01.Address.Ward);
        TestAssert.Equal((int?)30, s01.Address.Plot);

        // s02: The Robin's Egg
        var s02 = byId["s02_robins_egg"];
        TestAssert.True(s02.IsLikelyVenue);
        TestAssert.Equal("The Robin's Egg", s02.DisplayName);
        TestAssert.Equal("Faerie", s02.Address!.World);
        TestAssert.Equal(HousingDistrict.Shirogane, s02.Address.District);
        TestAssert.Equal(7, s02.Address.Ward);
        TestAssert.Equal((int?)25, s02.Address.Plot);
        TestAssert.True(s02.FlavorDescription.Contains("casual dining", StringComparison.OrdinalIgnoreCase), $"Expected flavor desc on s02, got '{s02.FlavorDescription}'");

        // s03: The Wildwood Club (Fae bathhouse -> NOT Faerie, Goblin Mist W9 P45)
        var s03 = byId["s03_wildwood"];
        TestAssert.True(s03.IsLikelyVenue);
        TestAssert.Equal("The Wildwood Club", s03.DisplayName);
        TestAssert.Equal("Goblin", s03.Address!.World);
        TestAssert.Equal(HousingDistrict.Mist, s03.Address.District);
        TestAssert.Equal(9, s03.Address.Ward);
        TestAssert.Equal((int?)45, s03.Address.Plot);

        // s10: W10S P35 subdivision
        var s10 = byId["s10_w10s"];
        TestAssert.Equal("Balmung", s10.Address!.World);
        TestAssert.Equal(HousingDistrict.LavenderBeds, s10.Address.District);
        TestAssert.Equal(10, s10.Address.Ward);
        TestAssert.Equal((int?)35, s10.Address.Plot);
        TestAssert.True(s10.Address.IsSubdivision);

        // s11: FC Room 14, Plot 30, 12th Ward, Goblet, Gilg
        var s11 = byId["s11_fcroom"];
        TestAssert.Equal("Gilgamesh", s11.Address!.World);
        TestAssert.Equal(HousingDistrict.Goblet, s11.Address.District);
        TestAssert.Equal(12, s11.Address.Ward);
        TestAssert.Equal((int?)30, s11.Address.Plot);
        TestAssert.Equal((int?)14, s11.Address.Room);

        // s12: Ingleside Wing 2 Room #28, 1st Ward, Emperyeum
        var s12 = byId["s12_ingleside"];
        TestAssert.False(s12.IsLikelyVenue);
        TestAssert.Equal(HousingDistrict.Empyreum, s12.Address!.District);
        TestAssert.Equal(1, s12.Address.Ward);
        TestAssert.Equal((int?)28, s12.Address.Apartment);
        TestAssert.True(s12.Address.IsSubdivision);

        // s13: Dotted P.35, W.22 Excali
        var s13 = byId["s13_dotted"];
        TestAssert.Equal("Excalibur", s13.Address!.World);
        TestAssert.Equal(HousingDistrict.Goblet, s13.Address.District);
        TestAssert.Equal(22, s13.Address.Ward);
        TestAssert.Equal((int?)35, s13.Address.Plot);

        // s15: Sub Apt 9, 3rd Ward, Mist, Faerie
        var s15 = byId["s15_subapt_rev"];
        TestAssert.Equal("Faerie", s15.Address!.World);
        TestAssert.Equal(HousingDistrict.Mist, s15.Address.District);
        TestAssert.Equal(3, s15.Address.Ward);
        TestAssert.Equal((int?)9, s15.Address.Apartment);
        TestAssert.True(s15.Address.IsSubdivision);

        // s17: AFK CLUB BalGob28 P5 + multi-span DESC
        var s17 = byId["s17_afk_club"];
        TestAssert.True(s17.IsLikelyVenue);
        TestAssert.Equal("AFK CLUB", s17.DisplayName);
        TestAssert.Equal("Balmung", s17.Address!.World);
        TestAssert.Equal(HousingDistrict.Goblet, s17.Address.District);
        TestAssert.Equal(28, s17.Address.Ward);
        TestAssert.Equal((int?)5, s17.Address.Plot);
        TestAssert.True(s17.FlavorDescription.Contains("simple visit away", StringComparison.OrdinalIgnoreCase), $"s17 desc: '{s17.FlavorDescription}'");
        TestAssert.True(s17.FlavorDescription.Contains("jump puzzle", StringComparison.OrdinalIgnoreCase), $"s17 desc: '{s17.FlavorDescription}'");

        // s18: The Nest + Prim-Fam-Gob-W14-P35 (Prim DC token ignored -> Famfrit)
        var s18 = byId["s18_the_nest"];
        TestAssert.True(s18.IsLikelyVenue);
        TestAssert.Equal("The Nest", s18.DisplayName);
        TestAssert.Equal("Famfrit", s18.Address!.World);
        TestAssert.Equal(HousingDistrict.Goblet, s18.Address.District);
        TestAssert.Equal(14, s18.Address.Ward);
        TestAssert.Equal((int?)35, s18.Address.Plot);
        TestAssert.True(s18.FlavorDescription.Contains("Library and Garden", StringComparison.OrdinalIgnoreCase), $"s18 desc: '{s18.FlavorDescription}'");

        // s19: Mangiamo + prose time inside DESC
        var s19 = byId["s19_mangiamo"];
        TestAssert.True(s19.IsLikelyVenue);
        TestAssert.Equal("Mangiamo", s19.DisplayName);
        TestAssert.Equal("Halicarnassus", s19.Address!.World);
        TestAssert.Equal(HousingDistrict.Shirogane, s19.Address.District);
        TestAssert.Equal(2, s19.Address.Ward);
        TestAssert.Equal((int?)7, s19.Address.Plot);
        TestAssert.True(s19.FlavorDescription.Contains("magical kitchen", StringComparison.OrdinalIgnoreCase), $"s19 desc: '{s19.FlavorDescription}'");

        // s22: sergob12 p30 pre-split by TextNormalizer -> Seraph Goblet W12 P30
        var s22 = byId["s22_sergob"];
        TestAssert.True(s22.IsLikelyVenue);
        TestAssert.Equal("Seraph", s22.Address!.World);
        TestAssert.Equal(HousingDistrict.Goblet, s22.Address.District);
        TestAssert.Equal(12, s22.Address.Ward);
        TestAssert.Equal((int?)30, s22.Address.Plot);
        TestAssert.True(s22.FlavorDescription.Contains("cozy drinks", StringComparison.OrdinalIgnoreCase), $"s22 desc: '{s22.FlavorDescription}'");
    }

    [Fact]
    public void NormalizesBoxedInitialsAndLowercaseGluedAddressesWithoutNameBleed()
    {
        // Boxed [AFK CLUB] followed by boxed-initial [B]al[G]ob[2][8] P5 must NOT bleed "B" into VenueNameExtractor
        var boxedAfkClub = "\uE071\uE076\uE07B \uE073\uE07C\uE085\uE072"; // AFK CLUB
        var boxedBalGob28 = "\uE072al\uE077ob\uE091\uE097"; // BalGob28
        var rawDesc = $"Being impressed is a simple visit away. {boxedAfkClub} {boxedBalGob28} P5 (MORE BATHS! Updated jump puzzle, theatre)";

        var norm = TextNormalizer.Normalize(rawDesc);
        TestAssert.True(norm.NormalizedText.Contains("AFK CLUB BalGob28 P5", StringComparison.Ordinal), $"Got '{norm.NormalizedText}'");
        TestAssert.Equal(1, norm.StylizedSegments!.Count);
        TestAssert.Equal("AFK CLUB", norm.StylizedSegments[0].Text);

        var name = VenueNameExtractor.Extract(norm, [], null, "Host");
        TestAssert.Equal("AFK Club", name);

        // Lowercase glued address pre-split & reverse offset mapping
        var split = TextNormalizer.SplitGluedAddressWords("Cal's afk club -bagob28 P5", out var spaces);
        TestAssert.Equal("Cal's afk club -ba gob 28 P5", split);
        TestAssert.Equal(2, spaces.Count);
        var idxP5Post = split.IndexOf("P5", StringComparison.Ordinal);
        var idxP5Pre = "Cal's afk club -bagob28 P5".IndexOf("P5", StringComparison.Ordinal);
        TestAssert.Equal(idxP5Pre, TextNormalizer.MapPostSplitOffsetToPreSplit(idxP5Post, spaces));

        // Regex LocationParser fallback on BalGob28 P5
        var fallbackAddr = LocationParser.Parse(norm.NormalizedText, "Famfrit", "NA");
        TestAssert.NotNull(fallbackAddr);
        TestAssert.Equal("Balmung", fallbackAddr!.World);
        TestAssert.Equal(HousingDistrict.Goblet, fallbackAddr.District);
        TestAssert.Equal(28, fallbackAddr.Ward);
        TestAssert.Equal((int?)5, fallbackAddr.Plot);
    }

    [Fact]
    public void PreservesFullMarqueeTitleForDivIdeAndTagsWifiAsSync()
    {
        var root = FindRepoRoot();
        var modelDir = Path.Combine(root, "AdvancedPartyFinder", "Assets", "Encoder");
        using var encoder = new ApfOnnxEncoder(modelDir, intraOpThreads: 2, interOpThreads: 1);
        var provider = new SyncEncoderProvider(encoder);

        var divIdeRaw = new RawPfListing
        {
            ListingId = 9501,
            CreatorName = "Host",
            HomeWorld = "Leviathan",
            CurrentWorld = "Leviathan",
            Category = "Other",
            IsOtherCategory = true,
            RawDescription = "[AFK/Vibe] ★DIV IDE★ Come take a break! Feel free to come relax and chill! Open Now! Levi Emp W1 P17",
            SecondsRemaining = 1800,
        };

        var divIde = TestAssert.Single(VenueConsolidator.Consolidate([divIdeRaw], preferredRegion: "NA", encoderProvider: provider));
        TestAssert.Equal("DIV IDE", divIde.DisplayName);
        TestAssert.False(divIde.FlavorDescription.StartsWith("IDE", StringComparison.OrdinalIgnoreCase), $"Unexpected sliced desc: '{divIde.FlavorDescription}'");
        TestAssert.True(divIde.FlavorDescription.Contains("Come take a break", StringComparison.OrdinalIgnoreCase), $"Expected flavor desc, got '{divIde.FlavorDescription}'");
        TestAssert.NotNull(divIde.Address);
        TestAssert.Equal("Leviathan", divIde.Address!.World);
        TestAssert.Equal(HousingDistrict.Empyreum, divIde.Address.District);
        TestAssert.Equal(1, divIde.Address.Ward);
        TestAssert.Equal((int?)17, divIde.Address.Plot);

        var wifiRaw = new RawPfListing
        {
            ListingId = 9502,
            CreatorName = "Host2",
            HomeWorld = "Siren",
            CurrentWorld = "Siren",
            Category = "Other",
            IsOtherCategory = true,
            RawDescription = "Come Hang! WI-FI is on! HipHop vibes right now. Come talk, dance, chill or just afk. See you @ Siren Goblet W7 P17",
            SecondsRemaining = 1800,
        };

        var wifiVenue = TestAssert.Single(VenueConsolidator.Consolidate([wifiRaw], preferredRegion: "NA", encoderProvider: provider));
        TestAssert.Contains("Sync", wifiVenue.Tags);
        TestAssert.False(wifiVenue.Tags.Contains("DJ"), "WI-FI/Sync should not falsely trigger DJ tag.");
    }

    [Fact]
    public void PredictBatchMatchesPredictSingle()
    {
        var root = FindRepoRoot();
        var modelDir = Path.Combine(root, "AdvancedPartyFinder", "Assets", "Encoder");
        using var encoder = new ApfOnnxEncoder(modelDir, intraOpThreads: 2, interOpThreads: 1);

        string[] samples =
        [
            "[RP 18+ The Wildwood Club] 3am-6am ET | Fae bathhouse and social club for all. Goblin-Mist-w9-p45 https://twwc.crd.co/",
            "FC Open House! Come meet us & tour our house! Exodus Mist W19 P34",
            "p2 prog | NAUR | FMBG | need OT",
            "[SFW] The Robin's Egg, casual dining, open stage, afk/bard friendly Aeth/Fae/Shiro/W7/P25 https://therobinsegg.carrd.co/",
        ];

        var batched = encoder.PredictBatch(samples);
        TestAssert.Equal(samples.Length, batched.Length);
        for (var i = 0; i < samples.Length; i++)
        {
            var single = encoder.PredictSingle(samples[i]);
            TestAssert.Equal(single.IsVenue, batched[i].IsVenue);
            TestAssert.True(single.Tags.SequenceEqual(batched[i].Tags), $"Batch tags mismatch on sample {i}");
        }
    }
}
