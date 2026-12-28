using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class KeywordTaggerTests
{
    [Fact]
    public void DetectsTagsAndUrlsAcrossSampleAds()
    {
        var sample1 = "is open 18+NSFW LGBQ friendly come vibe and degen open stage seraph/mist/w9/p5";
        var tags1 = KeywordTagger.ExtractTags(sample1, sample1);
        TestAssert.Contains("18+", tags1);
        TestAssert.Contains("NSFW", tags1);
        TestAssert.Contains("LGBTQ+", tags1);
        TestAssert.Contains("Open Stage", tags1);

        var sample2 = "Now Open! Gamba | 20M DR | 50/50 | Giveaways | Keshi, CTRL-Z, Aemilia | Raff Gob W27P13";
        var tags2 = KeywordTagger.ExtractTags(sample2, sample2);
        TestAssert.Contains("Gamba", tags2);
        TestAssert.Contains("Giveaways", tags2);

        var sample3 = "(18+/RP/AFK) - Bathhouse and Lounge - Open Stage! 24/7! | Hype Empy w7 p38 - starmistbathlounge.carrd.co";
        var tags3 = KeywordTagger.ExtractTags(sample3, sample3);
        var urls3 = KeywordTagger.ExtractUrls(sample3);
        TestAssert.Contains("18+", tags3);
        TestAssert.Contains("RP", tags3);
        TestAssert.Contains("AFK", tags3);
        TestAssert.Contains("Bathhouse", tags3);
        TestAssert.Contains("Lounge", tags3);
        TestAssert.Contains("24/7", tags3);
        TestAssert.Contains("starmistbathlounge.carrd.co", urls3);

        var sample4 = "Arctic Glow Live DJ's★6p-1a ET★Bar•BJ•DRT•Courts•Giveaways★Diabolos.Mist.W26.P45";
        var tags4 = KeywordTagger.ExtractTags(sample4, sample4);
        TestAssert.Contains("DJ", tags4);
        TestAssert.Contains("Music", tags4);
        TestAssert.Contains("Bar", tags4);
        TestAssert.Contains("Gamba", tags4);
        TestAssert.Contains("Courtesans", tags4);
        TestAssert.Contains("Giveaways", tags4);

        var sample5 = "♥ ♥ ☃Honkin' Holidays☃MegaQueenTh♥tPhilip♪☃Gpose☃PrizesLamia|Mist|W21|P30|7est☃";
        var tags5 = KeywordTagger.ExtractTags(sample5, sample5);
        TestAssert.Contains("Music", tags5);
        TestAssert.Contains("Gpose", tags5);
        TestAssert.Contains("Giveaways", tags5);

        var sample7 = "A Winter RP Festival 12/17-12/19 • 4-10 PM EST Mat • LB • W6 • P33 the-florette.com";
        var tags7 = KeywordTagger.ExtractTags(sample7, sample7);
        var urls7 = KeywordTagger.ExtractUrls(sample7);
        TestAssert.Contains("RP", tags7);
        TestAssert.Contains("Festival", tags7);
        TestAssert.Contains("the-florette.com", urls7);
    }

    [Fact]
    public void SupportsCustomTagRulesAndBlacklist()
    {
        var custom = new[]
        {
            new CustomTagRule { TagName = "Mare", KeywordsCsv = "mare, syncshell", Enabled = true },
        };

        var text = "Chill club with Mare syncshell active! Seraph Mist W1 P1";
        var tags = KeywordTagger.ExtractTags(text, text, custom);
        TestAssert.Contains("Mare", tags);
        TestAssert.Contains("Club", tags);

        TestAssert.True(KeywordTagger.IsBlacklisted("Cheap gil selling 100M", ["gil selling", "rmt"]));
        TestAssert.False(KeywordTagger.IsBlacklisted(text, ["gil selling", "rmt"]));
    }

    [Fact]
    public void DetectsJoinedRp18PlusTag()
    {
        var ad = "[RP18+] [11pm-2am EST] calls out to you to join us in the dark! Mateus†Goblet†Ward18†Plot 6†";
        var tags = KeywordTagger.ExtractTags(ad, ad);

        TestAssert.Contains("RP", tags);
        TestAssert.Contains("18+", tags);
    }

    [Fact]
    public void DetectsScreenshotTagVariantsAndGuardsAdjust()
    {
        var unholy = "† UNHOLY † | 9PM-1AM EST!! | ♡+18,BINGO,RAFFLE,STRIP DR,BJ|RAFF|GOB|W30|P35";
        var unholyTags = KeywordTagger.ExtractTags(unholy, unholy);
        TestAssert.Contains("18+", unholyTags);
        TestAssert.Contains("Gamba", unholyTags);
        TestAssert.Contains("Giveaways", unholyTags);

        var plus21 = "Midnight Lounge ♡+21 VIP & Bar";
        TestAssert.Contains("21+", KeywordTagger.ExtractTags(plus21, plus21));

        var nsfwBoth = "[21+ RP] 24/7 N/SFW Indigo Cove Hanging Spot!";
        var indigoTags = KeywordTagger.ExtractTags(nsfwBoth, nsfwBoth);
        TestAssert.Contains("21+", indigoTags);
        TestAssert.Contains("RP", indigoTags);
        TestAssert.Contains("24/7", indigoTags);
        TestAssert.Contains("SFW", indigoTags);
        TestAssert.Contains("NSFW", indigoTags);

        var helios = "HELIOS Home Alone 100M in DRTs + 20M Bingo + Gamba + RP Bar | Dynamis • Maduin • LB W30 P28 | 5DJS";
        var heliosTags = KeywordTagger.ExtractTags(helios, helios);
        TestAssert.Contains("DJ", heliosTags);
        TestAssert.Contains("Music", heliosTags);
        TestAssert.Contains("Gamba", heliosTags);
        TestAssert.Contains("Bar", heliosTags);
        TestAssert.Contains("RP", heliosTags);

        var adjustAd = "We adjust schedule tonight for chill RP lounge";
        var adjustTags = KeywordTagger.ExtractTags(adjustAd, adjustAd);
        TestAssert.False(adjustTags.Contains("DJ"), "Substring 'djs'/'adjust' must not trigger DJ tag.");

        var vermillion = "[21+ RP] ★ The Vermillion Star Society ★ Vampy political games. | vermillion.crd.co";
        var vermillionUrls = KeywordTagger.ExtractUrls(vermillion);
        TestAssert.Contains("vermillion.crd.co", vermillionUrls);
    }

    [Fact]
    public void MatchesScheduleHintsWithoutSingleLetterToFalsePositives()
    {
        TestAssert.Null(KeywordTagger.ExtractScheduleHint("Promo code 8o9 and item 1t2 at the bar"));
        TestAssert.Equal("8pm to 11pm EST", KeywordTagger.ExtractScheduleHint("Open 8pm to 11pm EST come vibe"));
        TestAssert.Equal("4-10 PM EST", KeywordTagger.ExtractScheduleHint("Festival 4-10 PM EST tonight"));
    }

    [Fact]
    public void ExtractsUrlsWithNonLegacyAndExplicitSchemeTlds()
    {
        var beelze = "[18+] HIRING ALL POSITIONS! Beelzebabes Den is back~ |For more info,contact on Discord: alletouxu | https://beelzebabes.gay/";
        var beelzeUrls = KeywordTagger.ExtractUrls(beelze);
        TestAssert.Contains("https://beelzebabes.gay/", beelzeUrls);

        TestAssert.Contains("beelzebabes.gay", KeywordTagger.ExtractUrls("Visit beelzebabes.gay tonight"));
        TestAssert.Contains("linktr.ee/foo", KeywordTagger.ExtractUrls("Links at linktr.ee/foo"));
        TestAssert.Contains("https://example.customtld/test", KeywordTagger.ExtractUrls("Site https://example.customtld/test now"));

        // Housing dot-separated tokens and common PF words must not produce false URL matches
        TestAssert.Equal(0, KeywordTagger.ExtractUrls("Arctic Glow | Diabolos.Mist.W26.P45").Count);
        TestAssert.Equal(0, KeywordTagger.ExtractUrls("Diabolos.Mist.W26.P45.Live DJs").Count);
        TestAssert.Equal(0, KeywordTagger.ExtractUrls("Balmung.Club Mist W9 P5").Count);
        TestAssert.Equal(0, KeywordTagger.ExtractUrls("Join.us and chill.with.me tonight").Count);
        TestAssert.Equal(0, KeywordTagger.ExtractUrls("Puku Pizza (MAT.W2.TOP.RM.77)").Count);
        TestAssert.Contains("https://example.live/stream", KeywordTagger.ExtractUrls("Watch https://example.live/stream"));
    }

    [Fact]
    public void EnforcesWordBoundariesForBlacklistCustomTagsAndScheduleGuards()
    {
        // "rmt" must not match "warmth"
        TestAssert.False(KeywordTagger.IsBlacklisted("Come feel the warmth at our cozy winter lounge!", ["rmt", "gil selling"]));
        TestAssert.True(KeywordTagger.IsBlacklisted("Cheap RMT deals here", ["rmt", "gil selling"]));

        // "mare" / "band" must not match "nightmare", "husband", "bandit", "bandage"
        var defaults = new[]
        {
            new CustomTagRule { TagName = "Mare", KeywordsCsv = "mare, syncshell", Enabled = true },
            new CustomTagRule { TagName = "Live Band", KeywordsCsv = "band, bard, concert", Enabled = true },
        };
        var falsePosText = "Nightmare theme! Bring your husband, bandit, or bandage!";
        var falsePosTags = KeywordTagger.ExtractTags(falsePosText, falsePosText, defaults);
        TestAssert.False(falsePosTags.Contains("Mare"));
        TestAssert.False(falsePosTags.Contains("Live Band"));

        var truePosText = "Live band tonight with Mare active!";
        var truePosTags = KeywordTagger.ExtractTags(truePosText, truePosText, defaults);
        TestAssert.Contains("Mare", truePosTags);
        TestAssert.Contains("Live Band", truePosTags);

        // Bare numeric housing range must not match as a schedule hint
        TestAssert.Null(KeywordTagger.ExtractScheduleHint("Golem Gob w16 p5-10 open now"));
        TestAssert.Equal("7est", KeywordTagger.ExtractScheduleHint("Party starts 7est tonight"));

        // Regex validation helper
        TestAssert.False(KeywordTagger.TryValidateCustomRegex("[18+", out _));
        TestAssert.True(KeywordTagger.TryValidateCustomRegex(@"\bcustom\b", out _));
    }

    [Fact]
    public void DetectsNonLetterBoundedSfwAndNPunctSfwWithoutOpenSfwFalsePositive()
    {
        // Words ending in 'n' before space + SFW must ONLY match SFW, never NSFW
        var openSfwTags = KeywordTagger.ExtractTags("Open SFW cozy tavern | RP n SFW | an SFW cafe", "Open SFW cozy tavern | RP n SFW | an SFW cafe");
        TestAssert.Contains("SFW", openSfwTags);
        TestAssert.False(openSfwTags.Contains("NSFW"), "'Open SFW' / 'RP n SFW' must not trigger NSFW.");

        // SFW glued to non-letters/digits (+SFW, 18+SFW, 24/7SFW) matches SFW only
        var gluedSfwTags = KeywordTagger.ExtractTags("18+SFW 24/7SFW +SFW lounge", "18+SFW 24/7SFW +SFW lounge");
        TestAssert.Contains("SFW", gluedSfwTags);
        TestAssert.False(gluedSfwTags.Contains("NSFW"));

        // Pure NSFW / 18+NSFW matches NSFW only (never SFW)
        var pureNsfwTags = KeywordTagger.ExtractTags("18+NSFW nightclub", "18+NSFW nightclub");
        TestAssert.Contains("NSFW", pureNsfwTags);
        TestAssert.False(pureNsfwTags.Contains("SFW"));

        // N/SFW, N-SFW, (N)SFW, and separate "SFW / NSFW" match both tags offered
        var slashBoth = KeywordTagger.ExtractTags("24/7 N-SFW hangout", "24/7 N-SFW hangout");
        TestAssert.Contains("NSFW", slashBoth);
        TestAssert.Contains("SFW", slashBoth);

        var parenBoth = KeywordTagger.ExtractTags("Chill (N)SFW lounge", "Chill (N)SFW lounge");
        TestAssert.Contains("NSFW", parenBoth);
        TestAssert.Contains("SFW", parenBoth);
    }

    [Fact]
    public void DetectsSyncTagWithoutFantasyMagicOrDjFalsePositives()
    {
        var wifiTags = KeywordTagger.ExtractTags(
            "Come Hang! WI-FI is on! HipHop vibes right now. See you @ Siren Goblet W7 P17",
            "Come Hang! WI-FI is on! HipHop vibes right now. See you @ Siren Goblet W7 P17");
        TestAssert.Contains("Sync", wifiTags);
        TestAssert.False(wifiTags.Contains("DJ"));

        var syncShellTags = KeywordTagger.ExtractTags("Chill lounge with Syncshell & Lightless active!", "Chill lounge with Syncshell & Lightless active!");
        TestAssert.Contains("Sync", syncShellTags);
        TestAssert.False(syncShellTags.Contains("DJ"));

        var magicOnTags = KeywordTagger.ExtractTags("Cozy bathhouse! Magic is on! Free magic code on carrd.", "Cozy bathhouse! Magic is on! Free magic code on carrd.");
        TestAssert.Contains("Sync", magicOnTags);

        // Fantasy RP phrases and band names must NOT false-positive as Sync
        var fantasyTags = KeywordTagger.ExtractTags(
            "[18+ RP/AFK] Mangiamo, a magical kitchen! BAD MAGIC is on stage! Nightmare theme!",
            "[18+ RP/AFK] Mangiamo, a magical kitchen! BAD MAGIC is on stage! Nightmare theme!");
        TestAssert.False(fantasyTags.Contains("Sync"), "Fantasy/band 'magical' / 'BAD MAGIC' / 'Nightmare' must not trigger Sync.");
    }
}
