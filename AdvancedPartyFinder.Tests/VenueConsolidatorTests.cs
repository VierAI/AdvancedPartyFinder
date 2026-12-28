using AdvancedPartyFinder.Core.Consolidation;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Tests;

public sealed class VenueConsolidatorTests
{
    [Fact]
    public void ConsolidatesMultipleShoutersAcrossWorldsByAddressAndUrl()
    {
        var listings = new[]
        {
            new RawPfListing
            {
                ListingId = 101,
                CreatorName = "Shouter One",
                HomeWorld = "Gilgamesh",
                CurrentWorld = "Gilgamesh",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "\uE071\uE082\uE073\uE084\uE079\uE073 \uE077\uE07C\uE07F\uE087 Live DJ's★Bar•BJ•Giveaways★Diabolos.Mist.W26.P45 arcticglow.carrd.co",
                SecondsRemaining = 3000,
            },
            new RawPfListing
            {
                ListingId = 102,
                CreatorName = "Shouter Two",
                HomeWorld = "Balmung",
                CurrentWorld = "Cactuar",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Come hang out at Arctic Glow! 18+ NSFW Bar & Gamba! Diab Mist w26 p45",
                SecondsRemaining = 2500,
            },
            new RawPfListing
            {
                ListingId = 103,
                CreatorName = "Shouter Three",
                HomeWorld = "Seraph",
                CurrentWorld = "Seraph",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Arctic Glow tonight! Live DJs & 50/50! Check arcticglow.carrd.co for info!",
                SecondsRemaining = 2100,
            },
            new RawPfListing
            {
                ListingId = 201,
                CreatorName = "Other Venue",
                HomeWorld = "Hyperion",
                CurrentWorld = "Hyperion",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "(18+/RP/AFK) - Bathhouse and Lounge - 24/7! | Hype Empy w7 p38 - starmistbathlounge.carrd.co",
                SecondsRemaining = 1800,
            },
        };

        var venues = VenueConsolidator.Consolidate(listings);

        TestAssert.Equal(2, venues.Count);

        var arctic = TestAssert.Single(venues, v => v.Address?.World == "Diabolos");
        TestAssert.Equal(3, arctic.ShouterCount);
        TestAssert.Equal("Arctic Glow", arctic.DisplayName);
        TestAssert.Contains("DJ", arctic.Tags);
        TestAssert.Contains("NSFW", arctic.Tags);
        TestAssert.Contains("Gamba", arctic.Tags);
        TestAssert.Equal("/li Diabolos Mist w26 p45", arctic.Address!.ToLifestreamCommand());

        var bathhouse = TestAssert.Single(venues, v => v.Address?.World == "Hyperion");
        TestAssert.Equal(1, bathhouse.ShouterCount);
        TestAssert.Contains("Bathhouse", bathhouse.Tags);
    }

    [Fact]
    public void FiltersByTagsSearchAndExclusion()
    {
        var listings = new[]
        {
            new RawPfListing
            {
                ListingId = 1,
                CreatorName = "Host A",
                HomeWorld = "Seraph",
                CurrentWorld = "Seraph",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Neon Club 18+ NSFW Live DJ Gamba Seraph/Mist/W9/P5",
            },
            new RawPfListing
            {
                ListingId = 2,
                CreatorName = "Host B",
                HomeWorld = "Mateus",
                CurrentWorld = "Mateus",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Florette Cafe SFW RP Tea House Mat • LB • W6 • P33",
            },
        };

        var venues = VenueConsolidator.Consolidate(listings);

        var opts = new VenueFilterOptions { SearchQuery = "club -sfw" };
        opts.RequiredTags.Add("Gamba");
        opts.ExcludedTags.Add("RP");

        var filtered = VenueConsolidator.FilterAndSort(venues, opts);
        var match = TestAssert.Single(filtered);
        TestAssert.Equal("Seraph", match.PrimaryWorld);
    }

    [Fact]
    public void ConsolidatesVoidsentTwoShoutersFromScreenshot()
    {
        var listings = new[]
        {
            new RawPfListing
            {
                ListingId = 9001,
                CreatorName = "Lynn Renae",
                HomeWorld = "Diabolos",
                CurrentWorld = "Diabolos",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "\uE086\uE07F\uE079\uE074\uE083\uE075\uE07E\uE084 NOW OPEN! Naughty or Nice | 20M Glam | 15M DR | Gamba | ♪ 2.0, Keshi, Swage ♪ Crystal Diabolos/Mist/W9/P32",
                SecondsRemaining = 3200,
            },
            new RawPfListing
            {
                ListingId = 9002,
                CreatorName = "Vox Mortuis",
                HomeWorld = "Balmung",
                CurrentWorld = "Mateus",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "\uE086\uE07F\uE079\uE074\uE083\uE075\uE07E\uE084 @10pm \uE075\uE083\uE084 Naughty or Nice | 20M Glam | 15M DR | Gamba | ♪ 2.0, Keshi, Swage ♪ Diabolos/Mist/W9/P32",
                SecondsRemaining = 3100,
            },
        };

        var venues = VenueConsolidator.Consolidate(listings);
        var voidsent = TestAssert.Single(venues);
        TestAssert.Equal(2, voidsent.ShouterCount);
        TestAssert.Equal("Voidsent", voidsent.DisplayName);
        TestAssert.Equal("/li Diabolos Mist w9 p32", voidsent.Address!.ToLifestreamCommand());
    }

    [Fact]
    public void MergesOutOfOrderTransitiveShoutersViaUnionFind()
    {
        // A has Address only, B has URL only, C bridges A+B with both Address and URL
        var listings = new[]
        {
            new RawPfListing
            {
                ListingId = 1,
                CreatorName = "Shouter A",
                HomeWorld = "Diabolos",
                CurrentWorld = "Diabolos",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Live DJ Tonight! | Diabolos.Mist.W26.P45",
            },
            new RawPfListing
            {
                ListingId = 2,
                CreatorName = "Shouter B",
                HomeWorld = "Balmung",
                CurrentWorld = "Balmung",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Arctic Glow Lounge | Check arcticglow.carrd.co",
            },
            new RawPfListing
            {
                ListingId = 3,
                CreatorName = "Shouter C",
                HomeWorld = "Mateus",
                CurrentWorld = "Mateus",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Arctic Glow Lounge | arcticglow.carrd.co | Diabolos.Mist.W26.P45",
            },
        };

        var venues = VenueConsolidator.Consolidate(listings);
        var single = TestAssert.Single(venues);
        TestAssert.Equal(3, single.ShouterCount);
        TestAssert.Equal("Diabolos", single.PrimaryWorld);
        TestAssert.Equal("Crystal", single.PrimaryDataCenter);
        TestAssert.Equal("NA", single.PrimaryRegion);
    }

    [Fact]
    public void ResolvesPrimaryDataCenterAndRegionWhenNoAddressParsed()
    {
        var listings = new[]
        {
            new RawPfListing
            {
                ListingId = 50,
                CreatorName = "Oceanic Host",
                HomeWorld = "Ravana",
                CurrentWorld = "Ravana",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Come hang out at our RP bar tonight!",
            },
            new RawPfListing
            {
                ListingId = 51,
                CreatorName = "JP Host",
                HomeWorld = "Chocobo",
                CurrentWorld = "Chocobo",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Cafe open tonight!",
            },
        };

        var venues = VenueConsolidator.Consolidate(listings);
        var oce = TestAssert.Single(venues, v => v.PrimaryWorld == "Ravana");
        TestAssert.Equal("Materia", oce.PrimaryDataCenter);
        TestAssert.Equal("OCE", oce.PrimaryRegion);

        var opts = new VenueFilterOptions
        {
            OnlyOtherCategory = true,
            OnlyReachableRegions = true,
            PlayerHomeRegion = "NA",
            DataCenterFilter = "Materia",
        };
        var filtered = VenueConsolidator.FilterAndSort(venues, opts);
        TestAssert.Single(filtered, v => v.PrimaryWorld == "Ravana");

        // JP is unreachable from NA so OnlyReachableRegions hides Chocobo even without address
        opts.DataCenterFilter = string.Empty;
        var reachable = VenueConsolidator.FilterAndSort(venues, opts);
        TestAssert.Single(reachable, v => v.PrimaryWorld == "Ravana");
    }

    [Fact]
    public void CachedConsolidationAndTimeDecayMatchExpectedBehavior()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);
        var cache = new ParsedListingCache();
        var raw = new RawPfListing
        {
            ListingId = 777,
            CreatorName = "DJ Host",
            HomeWorld = "Seraph",
            CurrentWorld = "Seraph",
            Category = "Other",
            IsOtherCategory = true,
            RawDescription = "Neon Club 18+ NSFW Live DJ Seraph/Mist/W9/P5",
            SecondsRemaining = 1200,
            FirstSeenUtc = t0,
            LastSeenUtc = t0,
        };

        var first = VenueConsolidator.ConsolidateCached([raw], cache);
        var second = VenueConsolidator.ConsolidateCached([raw with { LastSeenUtc = t0.AddSeconds(300) }], cache);

        var venue = TestAssert.Single(second);
        TestAssert.Equal(first[0].DisplayName, venue.DisplayName);
        TestAssert.Equal(900, venue.GetEffectiveMaxSecondsRemaining(t0.AddSeconds(600)));
        TestAssert.Equal(0, venue.GetEffectiveMaxSecondsRemaining(t0.AddSeconds(2000)));
    }

    [Fact]
    public void ConsolidatesCuddlePuddleAndPrefersFullNameOverShortBoxedWord()
    {
        var listings = new[]
        {
            new RawPfListing
            {
                ListingId = 8001,
                CreatorName = "Shouter One",
                HomeWorld = "Golem",
                CurrentWorld = "Golem",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "☆☆☆☆ \uE073\uE085\uE074\uE074\uE07C\uE075 Live DJs! 18+ Only! Very Few Rules! Open Late! ♥ Golem Mist 26 59",
                SecondsRemaining = 3100,
            },
            new RawPfListing
            {
                ListingId = 8002,
                CreatorName = "Shouter Two",
                HomeWorld = "Mateus",
                CurrentWorld = "Mateus",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "(18+) ♥♥♥ The Cuddle Puddle - HIdeaway ♥♥♥ Nightclub & Dance Hall ♥♥♥ Golem, Mist w26p59 ♥♥♥ New Location! Come to vibe, dance, cuddle or.... ♥♥♥",
                SecondsRemaining = 2900,
            },
        };

        var venues = VenueConsolidator.Consolidate(listings);
        var venue = TestAssert.Single(venues);
        TestAssert.Equal(2, venue.ShouterCount);
        TestAssert.Equal("The Cuddle Puddle - HIdeaway", venue.DisplayName);
        TestAssert.Equal("/li Golem Mist w26 p59", venue.Address!.ToLifestreamCommand());
    }

    [Fact]
    public void DoesNotMergeBareRootPlatformHostsAndRanksMajorityUrlFirst()
    {
        var bareRootListings = new[]
        {
            new RawPfListing
            {
                ListingId = 9101,
                CreatorName = "Venue A",
                HomeWorld = "Balmung",
                CurrentWorld = "Balmung",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Moonlight Club live on twitch.tv tonight!",
            },
            new RawPfListing
            {
                ListingId = 9102,
                CreatorName = "Venue B",
                HomeWorld = "Gilgamesh",
                CurrentWorld = "Gilgamesh",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Starlight Cafe streaming on twitch.tv!",
            },
        };
        var separate = VenueConsolidator.Consolidate(bareRootListings);
        TestAssert.Equal(2, separate.Count);

        var urlRankListings = new[]
        {
            new RawPfListing
            {
                ListingId = 9201,
                CreatorName = "Rogue Shouter",
                HomeWorld = "Diabolos",
                CurrentWorld = "Diabolos",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Arctic Glow | Diabolos Mist W26 P45 | https://spoof.xyz",
            },
            new RawPfListing
            {
                ListingId = 9202,
                CreatorName = "Real Host 1",
                HomeWorld = "Diabolos",
                CurrentWorld = "Diabolos",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Arctic Glow | Diabolos Mist W26 P45 | arcticglow.carrd.co",
            },
            new RawPfListing
            {
                ListingId = 9203,
                CreatorName = "Real Host 2",
                HomeWorld = "Mateus",
                CurrentWorld = "Mateus",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Arctic Glow | Diabolos Mist W26 P45 | arcticglow.carrd.co",
            },
        };
        var merged = TestAssert.Single(VenueConsolidator.Consolidate(urlRankListings));
        TestAssert.Equal("arcticglow.carrd.co", merged.Urls[0]);
    }

    [Fact]
    public void FlagsAndFiltersLikelyNonVenuesAndDefaultsSortToAlphabetical()
    {
        var listings = new[]
        {
            new RawPfListing
            {
                ListingId = 9301,
                CreatorName = "Lala Seeker",
                HomeWorld = "Famfrit",
                CurrentWorld = "Famfrit",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Lf an active 18+ fc that does all content and a group of lala girls to hang out with",
            },
            new RawPfListing
            {
                ListingId = 9302,
                CreatorName = "Spammer 1",
                HomeWorld = "Balmung",
                CurrentWorld = "Balmung",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Zebra Lounge | Live DJ | Balmung Mist W4 P12",
            },
            new RawPfListing
            {
                ListingId = 9303,
                CreatorName = "Spammer 2",
                HomeWorld = "Mateus",
                CurrentWorld = "Mateus",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Zebra Lounge | Live DJ | Balmung Mist W4 P12",
            },
            new RawPfListing
            {
                ListingId = 9304,
                CreatorName = "Solo Host",
                HomeWorld = "Faerie",
                CurrentWorld = "Faerie",
                Category = "Other",
                IsOtherCategory = true,
                RawDescription = "Amber Tea House | Open 8pm-11pm EST | Faerie Goblet W10 P5",
            },
        };

        var consolidated = VenueConsolidator.Consolidate(listings);
        TestAssert.Equal(3, consolidated.Count);

        var nonVenue = TestAssert.Single(consolidated, v => v.PrimaryWorld == "Famfrit");
        TestAssert.False(nonVenue.IsLikelyVenue);

        var opts = new VenueFilterOptions { HideNonVenues = true };
        var filtered = VenueConsolidator.FilterAndSort(consolidated, opts);
        TestAssert.Equal(2, filtered.Count);

        // Default sort is NameAscending (Amber Tea House before Zebra Lounge, ignoring Zebra's 2x shouter spam)
        TestAssert.Equal("Amber Tea House", filtered[0].DisplayName);
        TestAssert.Equal("Zebra Lounge", filtered[1].DisplayName);
        TestAssert.Equal(2, filtered[1].ShouterCount);
    }
}
