using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class HousingAddressSpanFinderTests
{
    private static string Boxed(string t) => new string(t.Select(c => c switch
    {
        >= 'A' and <= 'Z' => (char)(0xE071 + (c - 'A')),
        >= '0' and <= '9' => (char)(0xE08F + (c - '0')),
        _ => c,
    }).ToArray());

    private static List<HousingAddressSpan> Find(string text, string? fb = null) => HousingAddressSpanFinder.Find(text, fb);

    private static HousingAddressSpan Single(string text, string? fb, string expectedSpan, string label, string args)
    {
        var r = Find(text, fb);
        TestAssert.Equal(1, r.Count);
        var s = r[0];
        TestAssert.True(s.Start >= 0 && s.Length > 0 && s.Start + s.Length <= text.Length, "span out of range");
        TestAssert.Equal(expectedSpan, text.Substring(s.Start, s.Length));
        TestAssert.Equal(label, s.DisplayLabel);
        TestAssert.Equal(args, s.LifestreamArgs);
        return s;
    }

    private static void None(string text, string? fb = null)
    {
        TestAssert.Equal(0, Find(text, fb).Count);
    }

    [Theory]
    [InlineData("shi w4 p12")]
    [InlineData("shi 4/12")]
    [InlineData("shi 4-12")]
    [InlineData("ShI W4 P12")]
    public void ShiAliasResolvesToShiroganeWithFallbackWorld(string text)
    {
        Single(text, "Balmung", text, "Balmung · Shirogane W4 P12", "Balmung Shirogane w4 p12");
    }

    [Fact]
    public void ShiAliasResolvesWithExplicitWorld()
    {
        Single("balmung shi w4 p12", null, "balmung shi w4 p12", "Balmung · Shirogane W4 P12", "Balmung Shirogane w4 p12");
        Single("come to balmung shi 4/12 tonight", null, "balmung shi 4/12", "Balmung · Shirogane W4 P12", "Balmung Shirogane w4 p12");
    }

    [Theory]
    [InlineData("nice shirt 4")]
    [InlineData("ship 12")]
    [InlineData("shift 4 p12")]
    [InlineData("shit 4/12")]
    [InlineData("shine 4-12")]
    [InlineData("nice shirt w4 p12")]
    public void ShiDoesNotMatchInsideOtherWords(string text)
    {
        None(text, "Balmung");
    }

    [Fact]
    public void FindsMultipleAddressesInOrder()
    {
        const string text = "party at mist w4 p12 then afterparty at balmung shi w16 p5";
        var r = Find(text);
        TestAssert.Equal(2, r.Count);
        TestAssert.Equal("mist w4 p12", text.Substring(r[0].Start, r[0].Length));
        TestAssert.Equal("Balmung · Mist W4 P12", r[0].DisplayLabel);
        TestAssert.Equal("Balmung Mist w4 p12", r[0].LifestreamArgs);
        TestAssert.Equal("balmung shi w16 p5", text.Substring(r[1].Start, r[1].Length));
        TestAssert.Equal("Balmung Shirogane w16 p5", r[1].LifestreamArgs);
        TestAssert.True(r[0].Start + r[0].Length <= r[1].Start, "spans must not overlap");
    }

    [Fact]
    public void MultipleAddressesShareFallbackWorld()
    {
        const string text = "mist w4 p12 or goblet w2 p9";
        var r = Find(text, "Jenova");
        TestAssert.Equal(2, r.Count);
        TestAssert.Equal("mist w4 p12", text.Substring(r[0].Start, r[0].Length));
        TestAssert.Equal("goblet w2 p9", text.Substring(r[1].Start, r[1].Length));
        TestAssert.Equal("Jenova Goblet w2 p9", r[1].LifestreamArgs);
    }

    [Fact]
    public void BoxedGlyphsMapBackToOriginalSpan()
    {
        var boxed = Boxed("MIST W4 P12");
        Single(boxed, "Balmung", boxed, "Balmung · Mist W4 P12", "Balmung Mist w4 p12");

        var text = "go to " + Boxed("SHI") + " " + Boxed("W4") + " " + Boxed("P12") + " tonight";
        Single(text, "Balmung", Boxed("SHI") + " " + Boxed("W4") + " " + Boxed("P12"), "Balmung · Shirogane W4 P12", "Balmung Shirogane w4 p12");
    }

    [Fact]
    public void StylizedUnicodeGlyphsMapBackToOriginalSpan()
    {
        // Mathematical bold "Mist W4 P12" (surrogate pairs).
        var styled = "hey \U0001D40C\U0001D422\U0001D42C\U0001D42D \U0001D416\U0001D7D2 \U0001D40F\U0001D7CF\U0001D7D0 !!";
        TestAssert.Equal("hey Mist W4 P12 !!", TextNormalizer.NormalizeToPlain(styled));
        TestAssert.True(styled.Length > "hey Mist W4 P12 !!".Length, "styled text should use surrogate pairs");
        Single(styled, "Balmung", styled.Substring(4, styled.Length - 4 - 3), "Balmung · Mist W4 P12", "Balmung Mist w4 p12");

        const string full = "\uFF4D\uFF49\uFF53\uFF54 \uFF57\uFF14 \uFF50\uFF11\uFF12";
        Single(full, "Balmung", full, "Balmung · Mist W4 P12", "Balmung Mist w4 p12");

        const string circled = "\u24C2\u24BE\u24C8\u24C9 \u24CC\u2463 \u24C5\u2460\u2461";
        Single(circled, "Balmung", circled, "Balmung · Mist W4 P12", "Balmung Mist w4 p12");
    }

    [Fact]
    public void GluedAddressKeepsWholeOriginalToken()
    {
        Single("sergob12 p5", null, "sergob12 p5", "Seraph · Goblet W12 P5", "Seraph Goblet w12 p5");
        Single("come sergob12 p5 ok", null, "sergob12 p5", "Seraph · Goblet W12 P5", "Seraph Goblet w12 p5");
    }

    [Fact]
    public void SubdivisionApartment()
    {
        Single("famfrit shiro W16S30", null, "famfrit shiro W16S30", "Famfrit · Shirogane W16 Sub (Apt 30)", "Famfrit Shirogane w16 s a30");
    }

    [Fact]
    public void ApartmentLabel()
    {
        Single("Famfrit Shirogane W4 Apt 5", null, "Famfrit Shirogane W4 Apt 5", "Famfrit · Shirogane W4 (Apt 5)", "Famfrit Shirogane w4 a5");
    }

    [Theory]
    [InlineData("meet 4/12")]
    [InlineData("birthday 4-12 party")]
    [InlineData("on Balmung 2")]
    [InlineData("Balmung")]
    [InlineData("w4 p12")]
    [InlineData("see you at w4 p12!")]
    public void RejectsNonAddressesAndDistrictlessAddresses(string text)
    {
        None(text, "Balmung");
    }

    [Fact]
    public void RejectsAddressWithoutAnyWorld()
    {
        None("mist w4 p12");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no digits here mist")]
    public void EmptyOrNoDigitFastPath(string text)
    {
        None(text, "Balmung");
        TestAssert.False(HousingAddressSpanFinder.HasDigit(text));
    }

    [Fact]
    public void NullTextReturnsEmptyList()
    {
        var r = HousingAddressSpanFinder.Find(null, "Balmung");
        TestAssert.NotNull(r);
        TestAssert.Equal(0, r.Count);
    }

    [Fact]
    public void CrossRegionAddressesAreFiltered()
    {
        // Tonberry is JP; a player on Balmung (NA) cannot travel to JP.
        None("tonberry mist w4 p12", "Balmung");
        Single("tonberry mist w4 p12", "Kujata", "tonberry mist w4 p12", "Tonberry · Mist W4 P12", "Tonberry Mist w4 p12");
        Single("tonberry mist w4 p12", null, "tonberry mist w4 p12", "Tonberry · Mist W4 P12", "Tonberry Mist w4 p12");
    }

    [Fact]
    public void MappedNormalizerMatchesTextNormalizer()
    {
        string[] samples =
        [
            "abc", "  a   b ", "sergob12 p5", Boxed("MIST W4 P12"), "café \u2460", "a\u200bb", "line1\nline2",
            "\U0001F170 x", "\uFF4D\uFF49\uFF53\uFF54 \uFF57\uFF14 \uFF50\uFF11\uFF12", "BalGob28 P5", "SERGOB12P5",
            "\U0001D374\U0001D392\U0001D39C\U0001D39D \U0001D57F\U0001D7D2 \U0001D577\U0001D7CF\U0001D7D0",
            "\uE0C0" + Boxed("CLUB") + "\uE0C0 Mist W1 P2", "Diabolos.Mist.W26.P45",
        ];
        foreach (var t in samples)
            TestAssert.Equal(TextNormalizer.NormalizeToPlain(t), MappedNormalizer.Normalize(t).Text);
    }
}

