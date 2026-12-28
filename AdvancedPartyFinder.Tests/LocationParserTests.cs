using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class LocationParserTests
{
    [Theory]
    [InlineData(
        "   is open 18+NSFW LGBQ friendly come vibe and degen open stage seraph/mist/w9/p5",
        "Seraph", "Dynamis", HousingDistrict.Mist, 9, 5, "/li Seraph Mist w9 p5")]
    [InlineData(
        " Now Open! Gamba | 20M DR | 50/50 | Giveaways | Keshi, CTRL-Z, Aemilia | Raff Gob W27P13",
        "Rafflesia", "Dynamis", HousingDistrict.Goblet, 27, 13, "/li Rafflesia Goblet w27 p13")]
    [InlineData(
        "(18+/RP/AFK)  - Bathhouse and Lounge - Open Stage! 24/7!  | Hype Empy w7 p38 - starmistbathlounge.carrd.co",
        "Hyperion", "Primal", HousingDistrict.Empyreum, 7, 38, "/li Hyperion Empyreum w7 p38")]
    [InlineData(
        "Arctic Glow  Live DJ's★6p-1a ET★Bar•BJ•DRT•Courts•Giveaways★Diabolos.Mist.W26.P45",
        "Diabolos", "Crystal", HousingDistrict.Mist, 26, 45, "/li Diabolos Mist w26 p45")]
    [InlineData(
        "♥  ♥ ☃Honkin' Holidays☃MegaQueenTh♥tPhilip♪☃Gpose☃PrizesLamia|Mist|W21|P30|7est☃",
        "Lamia", "Primal", HousingDistrict.Mist, 21, 30, "/li Lamia Mist w21 p30")]
    [InlineData(
        "    (18+ NSFW) for Dj'S, Strippers,VIP chuculainn 16th ward p13 shiro",
        "Cuchulainn", "Dynamis", HousingDistrict.Shirogane, 16, 13, "/li Cuchulainn Shirogane w16 p13")]
    [InlineData(
        "   A Winter RP Festival  12/17-12/19 • 4-10 PM EST  Mat • LB • W6 • P33  the-florette.com",
        "Mateus", "Crystal", HousingDistrict.LavenderBeds, 6, 33, "/li Mateus Lavender w6 p33")]
    public void ParsesAllSevenRealSampleVenueAds(
        string ad,
        string expectedWorld,
        string expectedDc,
        HousingDistrict expectedDistrict,
        int expectedWard,
        int expectedPlot,
        string expectedLifestream)
    {
        var normalized = TextNormalizer.NormalizeToPlain(ad);
        var address = LocationParser.Parse(normalized, fallbackWorld: "Gilgamesh");

        TestAssert.NotNull(address);
        TestAssert.Equal(expectedWorld, address!.World);
        TestAssert.Equal(expectedDc, address.DataCenter);
        TestAssert.Equal(expectedDistrict, address.District);
        TestAssert.Equal(expectedWard, address.Ward);
        TestAssert.Equal((int?)expectedPlot, address.Plot);
        TestAssert.False(address.WorldWasInferred);
        TestAssert.Equal(expectedLifestream, address.ToLifestreamCommand());
    }

    [Fact]
    public void DisambiguatesGoblinWorldFromGobletDistrict()
    {
        var addr = LocationParser.Parse("Nightclub Open! Goblin Gob W12 P44");
        TestAssert.NotNull(addr);
        TestAssert.Equal("Goblin", addr!.World);
        TestAssert.Equal(HousingDistrict.Goblet, addr.District);
        TestAssert.Equal(12, addr.Ward);
        TestAssert.Equal((int?)44, addr.Plot);
    }

    [Fact]
    public void ParsesSubdivisionApartmentAddress()
    {
        var addr = LocationParser.Parse("Cozy Cafe open now! Balmung LB W14 Sub Apt 22");
        TestAssert.NotNull(addr);
        TestAssert.Equal("Balmung", addr!.World);
        TestAssert.Equal(HousingDistrict.LavenderBeds, addr.District);
        TestAssert.Equal(14, addr.Ward);
        TestAssert.Null(addr.Plot);
        TestAssert.Equal((int?)22, addr.Apartment);
        TestAssert.True(addr.IsSubdivision);
        TestAssert.Equal("/li Balmung Lavender w14 s a22", addr.ToLifestreamCommand());
    }

    [Fact]
    public void FallsBackToListingWorldWhenAdOmitsWorld()
    {
        var addr = LocationParser.Parse("Chill Lounge! Mist W4 P19", fallbackWorld: "Faerie");
        TestAssert.NotNull(addr);
        TestAssert.Equal("Faerie", addr!.World);
        TestAssert.True(addr.WorldWasInferred);
        TestAssert.Equal(HousingDistrict.Mist, addr.District);
        TestAssert.Equal(4, addr.Ward);
        TestAssert.Equal((int?)19, addr.Plot);
    }

    [Fact]
    public void ParsesDaggerSeparatedWardPlotAndRp18()
    {
        var ad = "[RP18+] [11pm-2am EST]  calls out to you to join us in the dark! Mateus†Goblet†Ward18†Plot 6†";
        var addr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(ad));

        TestAssert.NotNull(addr);
        TestAssert.Equal("Mateus", addr!.World);
        TestAssert.Equal(HousingDistrict.Goblet, addr.District);
        TestAssert.Equal(18, addr.Ward);
        TestAssert.Equal((int?)6, addr.Plot);
        TestAssert.Equal("/li Mateus Goblet w18 p6", addr.ToLifestreamCommand());
    }

    [Fact]
    public void ParsesWardOnlySubdivisionWithShortWorldAlias()
    {
        var ad = "★★! 12/19 @ 7P EST! XMAS VILLAGE! AUCTION! 1B+ IN PRIZES! Gol/Gob/W16/Sub! https://discord.gg/zgCk24ma9";
        var addr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(ad));

        TestAssert.NotNull(addr);
        TestAssert.Equal("Golem", addr!.World);
        TestAssert.Equal("Dynamis", addr.DataCenter);
        TestAssert.Equal(HousingDistrict.Goblet, addr.District);
        TestAssert.Equal(16, addr.Ward);
        TestAssert.Null(addr.Plot);
        TestAssert.Null(addr.Apartment);
        TestAssert.True(addr.IsSubdivision);
        TestAssert.True(addr.IsNavigable);
        TestAssert.Equal("Golem · Goblet · W16 (Sub)", addr.DisplayString);
        TestAssert.Equal("/li Golem Goblet w16", addr.ToLifestreamCommand());
    }

    [Fact]
    public void ParsesNamedApartmentBuildingWithArrowsAndTrailingStrayChar()
    {
        var ad = "★ SUPERNOVA CAFE ★ │Winter/Holiday Glam│ SFW, OOC/AFK ★ OPEN NOW - 12pm EST Levi→LB→W16→Lily Hills Rm43Z";
        var addr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(ad));

        TestAssert.NotNull(addr);
        TestAssert.Equal("Leviathan", addr!.World);
        TestAssert.Equal("Primal", addr.DataCenter);
        TestAssert.Equal(HousingDistrict.LavenderBeds, addr.District);
        TestAssert.Equal(16, addr.Ward);
        TestAssert.Null(addr.Plot);
        TestAssert.Equal((int?)43, addr.Apartment);
        TestAssert.Equal("/li Leviathan Lavender w16 a43", addr.ToLifestreamCommand());
    }

    [Fact]
    public void ParsesTopmastAbbreviationAndPeriodAfterRm()
    {
        var ad = "[RP] Welcome to Puku Pizza! Come visit our parlour or order delivery from afar! (MAT · W2 · TOP · RM. 77) (pukupizza.carrd.co)";
        var addr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(ad));

        TestAssert.NotNull(addr);
        TestAssert.Equal("Mateus", addr!.World);
        TestAssert.Equal(HousingDistrict.Mist, addr.District);
        TestAssert.Equal(2, addr.Ward);
        TestAssert.Null(addr.Plot);
        TestAssert.Equal((int?)77, addr.Apartment);
        TestAssert.Equal("/li Mateus Mist w2 a77", addr.ToLifestreamCommand());
    }

    [Theory]
    [InlineData("Gilgamesh W5 Topmast Rm 12", "Gilgamesh", HousingDistrict.Mist, 5, 12)]
    [InlineData("Balmung W8 Lily Hills Apt 34", "Balmung", HousingDistrict.LavenderBeds, 8, 34)]
    [InlineData("Mateus W11 Sultana's Breath Room 9", "Mateus", HousingDistrict.Goblet, 11, 9)]
    [InlineData("Cuchulainn W19 Kobai Goten Rm 21", "Cuchulainn", HousingDistrict.Shirogane, 19, 21)]
    [InlineData("Seraph W3 Ingleside Apt 15", "Seraph", HousingDistrict.Empyreum, 3, 15)]
    public void ParsesAllFiveNamedApartmentBuildings(
        string ad,
        string expectedWorld,
        HousingDistrict expectedDistrict,
        int expectedWard,
        int expectedApt)
    {
        var addr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(ad));
        TestAssert.NotNull(addr);
        TestAssert.Equal(expectedWorld, addr!.World);
        TestAssert.Equal(expectedDistrict, addr.District);
        TestAssert.Equal(expectedWard, addr.Ward);
        TestAssert.Equal((int?)expectedApt, addr.Apartment);
    }

    [Theory]
    [InlineData("Balmung Mist W14 s22", "Balmung", HousingDistrict.Mist, 14, 22, "/li Balmung Mist w14 s a22")]
    [InlineData("Seraph LB Ward 6 sub12", "Seraph", HousingDistrict.LavenderBeds, 6, 12, "/li Seraph Lavender w6 s a12")]
    [InlineData("Mateus Gob W9 sub 4", "Mateus", HousingDistrict.Goblet, 9, 4, "/li Mateus Goblet w9 s a4")]
    [InlineData("Raff Shiro W16S30", "Rafflesia", HousingDistrict.Shirogane, 16, 30, "/li Rafflesia Shirogane w16 s a30")]
    [InlineData("Hype Empy Ward 7 sub#18", "Hyperion", HousingDistrict.Empyreum, 7, 18, "/li Hyperion Empyreum w7 s a18")]
    public void ParsesSubdivisionShorthandApartments(
        string ad,
        string expectedWorld,
        HousingDistrict expectedDistrict,
        int expectedWard,
        int expectedApt,
        string expectedLifestream)
    {
        var addr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(ad));
        TestAssert.NotNull(addr);
        TestAssert.Equal(expectedWorld, addr!.World);
        TestAssert.Equal(expectedDistrict, addr.District);
        TestAssert.Equal(expectedWard, addr.Ward);
        TestAssert.Null(addr.Plot);
        TestAssert.Equal((int?)expectedApt, addr.Apartment);
        TestAssert.True(addr.IsSubdivision);
        TestAssert.Equal(expectedLifestream, addr.ToLifestreamCommand());
    }

    [Fact]
    public void GuardsTimeTokensAfterSubAndPreservesSubPlot()
    {
        var timeAd = "Gol/Gob/W16/Sub 7pm EST";
        var timeAddr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(timeAd));
        TestAssert.NotNull(timeAddr);
        TestAssert.Equal("Golem", timeAddr!.World);
        TestAssert.Equal(HousingDistrict.Goblet, timeAddr.District);
        TestAssert.Equal(16, timeAddr.Ward);
        TestAssert.Null(timeAddr.Apartment);
        TestAssert.True(timeAddr.IsSubdivision);
        TestAssert.Equal("/li Golem Goblet w16", timeAddr.ToLifestreamCommand());

        var plotAd = "Diabolos Mist W26 Sub P45";
        var plotAddr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(plotAd));
        TestAssert.NotNull(plotAddr);
        TestAssert.Equal("Diabolos", plotAddr!.World);
        TestAssert.Equal(HousingDistrict.Mist, plotAddr.District);
        TestAssert.Equal(26, plotAddr.Ward);
        TestAssert.Equal((int?)45, plotAddr.Plot);
        TestAssert.Null(plotAddr.Apartment);
        TestAssert.True(plotAddr.IsSubdivision);
        TestAssert.Equal("/li Diabolos Mist w26 p45", plotAddr.ToLifestreamCommand());
    }

    [Theory]
    [InlineData(
        "VOIDSENT NOW OPEN! Naughty or Nice | 20M Glam | 15M DR | Gamba | ♪ 2.0, Keshi, Swage ♪ Crystal Diabolos/Mist/W9/P32",
        "Diabolos", "Crystal", HousingDistrict.Mist, 9, 32, "/li Diabolos Mist w9 p32")]
    [InlineData(
        "TWIN SINS is open. Music, courts and bingo. Can we tempt you? Come indulge in sin. Golem goblet W27 P13",
        "Golem", "Dynamis", HousingDistrict.Goblet, 27, 13, "/li Golem Goblet w27 p13")]
    [InlineData(
        "† UNHOLY † | Twisted Winter Wonderland | 9PM-1AM EST!! | ♡+18,BINGO,RAFFLE,STRIP DR,BJ|RAFF|GOB|W30|P35",
        "Rafflesia", "Dynamis", HousingDistrict.Goblet, 30, 35, "/li Rafflesia Goblet w30 p35")]
    [InlineData(
        "[21+ RP] 24/7 N/SFW Indigo Cove Hanging Spot! Relax, mingle, make friends & enjoy yourself! ♦ Primal-Behemoth-Mist-W2-P20 ♦",
        "Behemoth", "Primal", HousingDistrict.Mist, 2, 20, "/li Behemoth Mist w2 p20")]
    [InlineData(
        "HELIOS Home Alone 100M in DRTs + 20M Bingo + Gamba + RP Bar | Dynamis • Maduin • LB W30 P28 | 8PM EST | 5DJS",
        "Maduin", "Dynamis", HousingDistrict.LavenderBeds, 30, 28, "/li Maduin Lavender w30 p28")]
    public void ParsesLiveScreenshotVenueAds(
        string ad,
        string expectedWorld,
        string expectedDc,
        HousingDistrict expectedDistrict,
        int expectedWard,
        int expectedPlot,
        string expectedLifestream)
    {
        var addr = LocationParser.Parse(TextNormalizer.NormalizeToPlain(ad));
        TestAssert.NotNull(addr);
        TestAssert.Equal(expectedWorld, addr!.World);
        TestAssert.Equal(expectedDc, addr.DataCenter);
        TestAssert.Equal(expectedDistrict, addr.District);
        TestAssert.Equal(expectedWard, addr.Ward);
        TestAssert.Equal((int?)expectedPlot, addr.Plot);
        TestAssert.Equal(expectedLifestream, addr.ToLifestreamCommand());
    }

    [Fact]
    public void ParsesReversedPlotWithSubdivisionAndWard()
    {
        var addr = LocationParser.Parse("Midnight Club | Mate P13 Sub W16 Gob");
        TestAssert.NotNull(addr);
        TestAssert.Equal("Mateus", addr!.World);
        TestAssert.Equal(HousingDistrict.Goblet, addr.District);
        TestAssert.Equal(16, addr.Ward);
        TestAssert.Equal((int?)13, addr.Plot);
        TestAssert.True(addr.IsSubdivision);
        TestAssert.Equal("/li Mateus Goblet w16 p13", addr.ToLifestreamCommand());
    }

    [Fact]
    public void ParsesLavBedSingularAndDistrictVariants()
    {
        var bdayAd = " (18+) Open 2-6am EST | Bold's Bday! | Gamba | Slots | 50M DRT | 40M Bingo |  W/Swayywave | Raff LavBed W8 P5";
        var norm = TextNormalizer.Normalize(bdayAd);
        var bdayAddr = LocationParser.Parse(norm.NormalizedText);
        TestAssert.NotNull(bdayAddr);
        TestAssert.Equal("Rafflesia", bdayAddr!.World);
        TestAssert.Equal("Dynamis", bdayAddr.DataCenter);
        TestAssert.Equal(HousingDistrict.LavenderBeds, bdayAddr.District);
        TestAssert.Equal(8, bdayAddr.Ward);
        TestAssert.Equal((int?)5, bdayAddr.Plot);
        TestAssert.Equal("/li Rafflesia Lavender w8 p5", bdayAddr.ToLifestreamCommand());
        TestAssert.Equal("Bold's Bday", VenueNameExtractor.Extract(norm, [], bdayAddr, "Host"));

        var compactMist = LocationParser.Parse("☆☆☆☆ Live DJs! 18+ Only! Very Few Rules! Open Late! ♥ Golem Mist 26 59");
        TestAssert.NotNull(compactMist);
        TestAssert.Equal("Golem", compactMist!.World);
        TestAssert.Equal(HousingDistrict.Mist, compactMist.District);
        TestAssert.Equal(26, compactMist.Ward);
        TestAssert.Equal((int?)59, compactMist.Plot);
        TestAssert.Equal("/li Golem Mist w26 p59", compactMist.ToLifestreamCommand());

        var empyrium = LocationParser.Parse("Balmung Empyrium W12 P4");
        TestAssert.NotNull(empyrium);
        TestAssert.Equal(HousingDistrict.Empyreum, empyrium!.District);
        TestAssert.Equal(12, empyrium.Ward);
        TestAssert.Equal((int?)4, empyrium.Plot);

        var lbed = LocationParser.Parse("Seraph lbed W3 P9");
        TestAssert.NotNull(lbed);
        TestAssert.Equal(HousingDistrict.LavenderBeds, lbed!.District);
        TestAssert.Equal(3, lbed.Ward);
        TestAssert.Equal((int?)9, lbed.Plot);

        // Dot-separated address followed by .Live must not be scrubbed as a URL
        var dotLive = LocationParser.Parse("Diabolos.Mist.W26.P45.Live DJs!");
        TestAssert.NotNull(dotLive);
        TestAssert.Equal("Diabolos", dotLive!.World);
        TestAssert.Equal(HousingDistrict.Mist, dotLive.District);
        TestAssert.Equal(26, dotLive.Ward);
        TestAssert.Equal((int?)45, dotLive.Plot);

        // Unknown fallbackWorld strings must not be trusted into VenueAddress.World
        var unknownFallback = LocationParser.Parse("Cozy Lounge Mist W4 P12", fallbackWorld: "NotARealWorld");
        TestAssert.NotNull(unknownFallback);
        TestAssert.Equal(string.Empty, unknownFallback!.World);
        TestAssert.False(unknownFallback.IsNavigable);
    }

    [Fact]
    public void ParsesGluedWorldDistrictAndFlexibleLavenderBedsShortenings()
    {
        // Glued FaeGob w28 p4
        const string cantinaAd = "[Immersive RP] Just a lazy afternoon at Drybone's taco saloon. Swing by for some 'shine! cactuarcantina.carrd.co FaeGob w28 p4";
        var norm = TextNormalizer.Normalize(cantinaAd);
        var urls = KeywordTagger.ExtractUrls(norm.NormalizedText);
        var cantinaAddr = LocationParser.Parse(norm.NormalizedText);
        TestAssert.NotNull(cantinaAddr);
        TestAssert.Equal("Faerie", cantinaAddr!.World);
        TestAssert.Equal("Aether", cantinaAddr.DataCenter);
        TestAssert.Equal(HousingDistrict.Goblet, cantinaAddr.District);
        TestAssert.Equal(28, cantinaAddr.Ward);
        TestAssert.Equal((int?)4, cantinaAddr.Plot);
        TestAssert.Equal("/li Faerie Goblet w28 p4", cantinaAddr.ToLifestreamCommand());
        TestAssert.Equal("Drybone's taco saloon", VenueNameExtractor.Extract(norm, urls, cantinaAddr, "Host"));

        // Flexible Lavender Beds variants: lavebeds, lave beds, lavenbeds, lavander beds, glued MatLavebeds, bare pair Lavebeds 9-5
        string[] lavAds =
        [
            "Mateus lavebeds W6 P33",
            "Mateus lave beds W6 P33",
            "Mateus lavenbeds W6 P33",
            "Mateus lavander beds W6 P33",
            "MatLavebeds W6 P33",
            "Mateus Lavebeds 6-33",
            "Mateus.Lavebeds.W6.P33",
        ];

        foreach (var ad in lavAds)
        {
            var addr = LocationParser.Parse(ad);
            TestAssert.NotNull(addr, $"Failed to parse Lavender Beds variant: {ad}");
            TestAssert.Equal("Mateus", addr!.World);
            TestAssert.Equal(HousingDistrict.LavenderBeds, addr.District);
            TestAssert.Equal(6, addr.Ward);
            TestAssert.Equal((int?)33, addr.Plot);
            TestAssert.Equal("/li Mateus Lavender w6 p33", addr.ToLifestreamCommand());
        }

        // Ensure "Gobl" remains Goblin world prefix and does not collide with Goblet
        var goblinAddr = LocationParser.Parse("Gobl Lavbeds W7 P6");
        TestAssert.NotNull(goblinAddr);
        TestAssert.Equal("Goblin", goblinAddr!.World);
        TestAssert.Equal(HousingDistrict.LavenderBeds, goblinAddr.District);
    }
}
