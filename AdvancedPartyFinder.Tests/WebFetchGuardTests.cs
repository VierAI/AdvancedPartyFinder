using System.Buffers.Binary;
using System.Net;
using AdvancedPartyFinder.Core.Security;

namespace AdvancedPartyFinder.Tests;

public sealed class WebFetchGuardTests
{
    [Fact]
    public void AllowsOnlyHttpsSubdomainsOfCarrdCoAndCrdCo()
    {
        TestAssert.True(WebFetchGuard.TryNormalizeAutoFetchUrl("https://nightclub.carrd.co/", out var u1));
        TestAssert.Equal("https://nightclub.carrd.co/", u1!.AbsoluteUri);

        TestAssert.True(WebFetchGuard.TryNormalizeAutoFetchUrl("nightclub.carrd.co/info", out var u2));
        TestAssert.Equal("https://nightclub.carrd.co/info", u2!.AbsoluteUri);

        TestAssert.True(WebFetchGuard.TryNormalizeAutoFetchUrl("https://velvet.crd.co", out var u3));
        TestAssert.Equal("https://velvet.crd.co/", u3!.AbsoluteUri);

        TestAssert.True(WebFetchGuard.TryNormalizeAutoFetchUrl("https://sub.velvet.carrd.co/#sync", out var u4));
        TestAssert.NotNull(u4);
    }

    [Fact]
    public void RejectsLookalikeHostsGeneralHostsAndNonHttpsAutoFetchUrls()
    {
        var rejected = new[]
        {
            "https://carrd.co/",
            "https://crd.co/",
            "https://.carrd.co/",
            "https://foo..carrd.co/",
            "https://evilcarrd.co/",
            "https://evilcrd.co/",
            "https://myvenue.carrd.co.evil.com/",
            "https://myvenue.crd.co.attacker.net/",
            "https://evil.com/.carrd.co",
            "https://evil.com/?ref=foo.carrd.co",
            "https://evil.com/#.crd.co",
            "https://myvenue.carrd.io/",
            "https://myvenue.vercel.app/",
            "https://myvenue.netlify.app/",
            "https://customvenue.com/",
            "http://nightclub.carrd.co/",
            "http://velvet.crd.co/",
            "https://user:pass@nightclub.carrd.co/",
            "https://nightclub.carrd.co:8443/",
            "https://127.0.0.1/",
        };

        foreach (var raw in rejected)
            TestAssert.False(WebFetchGuard.TryNormalizeAutoFetchUrl(raw, out _), $"Expected auto-fetch allowlist to reject '{raw}'");
    }

    [Fact]
    public void RejectsOffAllowlistRedirectsAndSchemeDowngrades()
    {
        var start = new Uri("https://velvet.carrd.co/");

        // Relative and on-allowlist HTTPS redirects succeed
        TestAssert.True(WebFetchGuard.TryValidateRedirectUri(start, new Uri("/sync", UriKind.Relative), requireAutoFetchAllowlist: true, out var relNext));
        TestAssert.Equal("https://velvet.carrd.co/sync", relNext!.AbsoluteUri);

        TestAssert.True(WebFetchGuard.TryValidateRedirectUri(start, new Uri("https://velvet2.crd.co/page"), requireAutoFetchAllowlist: true, out var crossNext));
        TestAssert.Equal("https://velvet2.crd.co/page", crossNext!.AbsoluteUri);

        // Off-allowlist redirects, lookalikes, general hosts, and HTTP downgrades are rejected
        var blockedRedirects = new[]
        {
            "https://evil.com/ip-logger",
            "https://velvet.carrd.co.evil.com/",
            "https://velvet.carrd.io/",
            "https://velvet.vercel.app/",
            "https://velvet.netlify.app/",
            "https://carrd.co/",
            "http://velvet.carrd.co/",
            "https://127.0.0.1/",
            "https://user@velvet.carrd.co/",
            "https://velvet.carrd.co:8443/",
        };

        foreach (var loc in blockedRedirects)
            TestAssert.False(WebFetchGuard.TryValidateRedirectUri(start, new Uri(loc), requireAutoFetchAllowlist: true, out _), $"Expected redirect to '{loc}' to be blocked");
    }

    [Fact]
    public void BlocksNonPublicIpsIncluding224Slash3MulticastAndReserved()
    {
        // Public IPs pass
        TestAssert.True(WebFetchGuard.IsPublicIp(IPAddress.Parse("1.1.1.1")));
        TestAssert.True(WebFetchGuard.IsPublicIp(IPAddress.Parse("8.8.8.8")));
        TestAssert.True(WebFetchGuard.IsPublicIp(IPAddress.Parse("104.21.45.12")));
        TestAssert.True(WebFetchGuard.IsPublicIp(IPAddress.Parse("2606:4700:4700::1111")));

        // Private, loopback, link-local, CGNAT, 224.0.0.0/3 multicast+reserved+broadcast, and IPv4-mapped blocked
        var blockedIps = new[]
        {
            "0.0.0.0",
            "10.0.0.1",
            "100.64.0.1",
            "127.0.0.1",
            "169.254.169.254",
            "172.16.0.1",
            "192.168.1.1",
            "224.0.0.1",
            "239.255.255.250",
            "240.0.0.1",
            "255.255.255.255",
            "::1",
            "::",
            "fc00::1",
            "fd12:3456:789a::1",
            "fe80::1",
            "ff02::1",
            "::ffff:127.0.0.1",
            "::ffff:10.0.0.5",
            "::ffff:224.0.0.1",
            "::ffff:255.255.255.255",
        };

        foreach (var ipStr in blockedIps)
            TestAssert.False(WebFetchGuard.IsPublicIp(IPAddress.Parse(ipStr)), $"Expected IsPublicIp to block {ipStr}");
    }

    [Fact]
    public void ValidatesImagePixelDimensionsBeforeDecoding()
    {
        // Valid 1200x600 PNG header
        var okPng = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(okPng, 0);
        new byte[] { (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(okPng, 12);
        BinaryPrimitives.WriteInt32BigEndian(okPng.AsSpan(16, 4), 1200);
        BinaryPrimitives.WriteInt32BigEndian(okPng.AsSpan(20, 4), 600);
        TestAssert.True(WebFetchGuard.TryValidateImageDimensions(okPng, out var w, out var h));
        TestAssert.Equal(1200, w);
        TestAssert.Equal(600, h);

        // Oversized 10000x10000 PNG bomb rejected
        var bombPng = (byte[])okPng.Clone();
        BinaryPrimitives.WriteInt32BigEndian(bombPng.AsSpan(16, 4), 10000);
        BinaryPrimitives.WriteInt32BigEndian(bombPng.AsSpan(20, 4), 10000);
        TestAssert.False(WebFetchGuard.TryValidateImageDimensions(bombPng, out _, out _));

        // Valid 800x400 GIF header
        var okGif = new byte[10];
        new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }.CopyTo(okGif, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(okGif.AsSpan(6, 2), 800);
        BinaryPrimitives.WriteUInt16LittleEndian(okGif.AsSpan(8, 2), 400);
        TestAssert.True(WebFetchGuard.TryValidateImageDimensions(okGif, out var gw, out var gh));
        TestAssert.Equal(800, gw);
        TestAssert.Equal(400, gh);

        // BMP with int.MinValue height is safely rejected without OverflowException
        var badBmp = new byte[26];
        badBmp[0] = (byte)'B';
        badBmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(badBmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(badBmp.AsSpan(18, 4), 100);
        BinaryPrimitives.WriteInt32LittleEndian(badBmp.AsSpan(22, 4), int.MinValue);
        TestAssert.False(WebFetchGuard.TryValidateImageDimensions(badBmp, out _, out _));

        // Garbage / truncated rejected
        TestAssert.False(WebFetchGuard.TryValidateImageDimensions(new byte[] { 1, 2, 3, 4 }, out _, out _));
    }

    [Fact]
    public void ParsesParseAuditFixes_EulmoreBeehive_DynRaffle_CrossDcGuard_AndCleanDescriptions()
    {
        // 1. Eulmore (The Beehive) outdoor spot
        var beehive = AdvancedPartyFinder.Core.Parsing.LocationParser.Parse(
            "DEC 31 NYE BASH | 10p-4a ET | Glam Contest | Crystal•Malboro•Eulmore•Beehive | 600M+ in raffles",
            fallbackWorld: "Golem",
            preferredRegion: "NA");
        TestAssert.NotNull(beehive);
        TestAssert.True(beehive!.IsOutdoor);
        TestAssert.Equal("Malboro", beehive.World);
        TestAssert.Equal("Eulmore (The Beehive)", beehive.OutdoorLocationName);
        TestAssert.Equal("Eulmore", beehive.LifestreamAetheryte);

        // 2. DYN, RAFFLE, GOB, W1 P43 -> Rafflesia (NOT shouter's Primal/Behemoth*)
        var dynRaffle = AdvancedPartyFinder.Core.Parsing.LocationParser.Parse(
            "PRISTINE MOONLIGHT @7PM EST | LADY RIN, BUNNY, VALKIA, DEYA | DYN, RAFFLE, GOB, W1 P43",
            fallbackWorld: "Behemoth",
            preferredRegion: "NA");
        TestAssert.NotNull(dynRaffle);
        TestAssert.Equal("Rafflesia", dynRaffle!.World);
        TestAssert.False(dynRaffle.WorldWasInferred);
        TestAssert.Equal("Rafflesia · Goblet · W1 P43", dynRaffle.DisplayString);

        // 3. Cross-DC fallback guard: explicit DYN without world does NOT infer Primal/Behemoth*
        var crossDc = AdvancedPartyFinder.Core.Parsing.LocationParser.Parse(
            "OPEN TONIGHT | DYN, GOB, W1 P43",
            fallbackWorld: "Behemoth",
            preferredRegion: "NA");
        TestAssert.NotNull(crossDc);
        TestAssert.Equal(string.Empty, crossDc!.World);

        // 4. Standalone "raffles" does NOT resolve as Rafflesia
        TestAssert.False(AdvancedPartyFinder.Core.Parsing.WorldCatalog.TryResolveToken("raffles", out _));
        TestAssert.False(AdvancedPartyFinder.Core.Parsing.WorldCatalog.TryResolveToken("raffle", out _));

        // 5. Multi-bracket & short-prose FlavorDescription trimming (C2, C6, #2)
        var c2 = AdvancedPartyFinder.Core.Parsing.FlavorDescriptionExtractor.ExtractGenerousResidual(
            "{Aether}[18+] The Siren's Hideout - Come, bring your woes and let them wash away in the waters. Cact - Gob - W28 - P54",
            "The Siren's Hideout",
            bioSpans: null,
            urls: Array.Empty<string>(),
            scheduleHint: null);
        TestAssert.True(c2.StartsWith("Come, bring your woes", StringComparison.Ordinal), $"Unexpected C2 desc: '{c2}'");

        var c6 = AdvancedPartyFinder.Core.Parsing.FlavorDescriptionExtractor.ExtractGenerousResidual(
            "THE SIGIL Latin Night|4 DJ/ bar/gamba|Primal/Famfrit/Goblet/W26/P60|8pm-12am est",
            "THE SIGIL Latin Night",
            bioSpans: null,
            urls: Array.Empty<string>(),
            scheduleHint: "8pm-12am est");
        TestAssert.Equal("4 DJ/ bar/gamba", c6);
    }

    [Fact]
    public void ExtractsCarrdFallbackLocationAndTitleAndMarksAddressFromWebsite()
    {
        const string carrdHtml = """
            <!DOCTYPE html>
            <html><head>
            <title>Book Wyrms of Eorzea</title>
            <meta property="og:title" content="Book Wyrms of Eorzea" />
            </head><body>
            <p>We have a new library/headquarters!! Come visit on Ultros - LB W2 P10</p>
            </body></html>
            """;

        var meta = AdvancedPartyFinder.Core.Parsing.WebDirectoryParsers.ExtractWebsiteMetadataFromHtml(carrdHtml);
        TestAssert.Equal("Book Wyrms of Eorzea", meta.PageTitle);
        TestAssert.NotNull(meta.Address);
        TestAssert.Equal("Ultros", meta.Address!.World);
        TestAssert.Equal(AdvancedPartyFinder.Core.Models.HousingDistrict.LavenderBeds, meta.Address.District);
        TestAssert.Equal(2, meta.Address.Ward);
        TestAssert.Equal(10, meta.Address.Plot);

        var raw = new AdvancedPartyFinder.Core.Models.RawPfListing
        {
            ListingId = 9001,
            Category = "None",
            IsOtherCategory = true,
            CreatorName = "Book Reader",
            HomeWorld = "Ultros",
            CurrentWorld = "Ultros",
            RawDescription = "[BOOK CLUB!] Love to read? Book Wyrms of Eorzea is looking to expand its flight! bookwyrms.carrd.co",
            SecondsRemaining = 3000,
        };

        var pfVenues = AdvancedPartyFinder.Core.Consolidation.VenueConsolidator.Consolidate([raw], preferredRegion: "NA");
        var enriched = AdvancedPartyFinder.Core.Consolidation.VenueConsolidator.ApplyWebsiteSyncEnrichment(
            pfVenues,
            _ => meta);

        TestAssert.Equal(1, enriched.Count);
        TestAssert.True(enriched[0].AddressFromWebsite);
        TestAssert.NotNull(enriched[0].Address);
        TestAssert.Equal("Ultros · Lavender Beds · W2 P10", enriched[0].Address!.DisplayString);

        // Two-line Carrd address block + content-first og:title attribute order
        const string twoLineCarrdHtml = """
            <html><head><meta content="The Velvet Lounge" property="og:title" /></head>
            <body>
            <div>Crystal - Balmung</div>
            <div>The Goblet, Ward 14, Plot 30</div>
            </body></html>
            """;
        var twoLineMeta = AdvancedPartyFinder.Core.Parsing.WebDirectoryParsers.ExtractWebsiteMetadataFromHtml(twoLineCarrdHtml);
        TestAssert.Equal("The Velvet Lounge", twoLineMeta.PageTitle);
        TestAssert.NotNull(twoLineMeta.Address);
        TestAssert.Equal("Balmung · Goblet · W14 P30", twoLineMeta.Address!.DisplayString);

        // World-less prose numbers on a Carrd never hallucinate an address
        const string proseHtml = "<html><body><p>Chapter 4, Page 12 — Ward 6 discussion notes</p></body></html>";
        var proseMeta = AdvancedPartyFinder.Core.Parsing.WebDirectoryParsers.ExtractWebsiteMetadataFromHtml(proseHtml);
        TestAssert.True(proseMeta.Address is null);
    }
}
