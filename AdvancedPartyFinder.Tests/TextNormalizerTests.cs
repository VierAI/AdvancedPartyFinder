using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class TextNormalizerTests
{
    [Fact]
    public void DecodesFfxivPuaBoxedAlphabetAndExtractsTitle()
    {
        // "CLUB NEON" encoded as FFXIV SeIconChar.BoxedLetter* (U+E071 = A .. U+E08A = Z)
        var raw = "\uE073\uE07C\uE085\uE072 \uE07E\uE075\uE07F\uE07E is open 18+ NSFW seraph/mist/w9/p5";
        var result = TextNormalizer.Normalize(raw);

        TestAssert.True(result.HadStylizedOrBoxedText);
        TestAssert.Equal("CLUB NEON is open 18+ NSFW seraph/mist/w9/p5", result.NormalizedText);
        TestAssert.Contains("CLUB NEON", result.BoxedSegments);
    }

    [Fact]
    public void DecodesFfxivBoxedNumbersAndPlus()
    {
        // BoxedNumber18 = 0xE08F + 18 = 0xE0A1, BoxedPlus = 0xE0AF
        var raw = "\uE0A1\uE0AF \uE07E\uE083\uE076\uE087 Lounge";
        var result = TextNormalizer.Normalize(raw);

        TestAssert.Equal("18+ NSFW Lounge", result.NormalizedText);
    }

    [Fact]
    public void DecodesUnicodeEnclosedMathAndSmallCaps()
    {
        var raw = "🅰🆁🅲🆃🅸🅲 𝐆𝐥𝐨𝐰 ʟᴏᴜɴɢᴇ Ｗ２６ Ｐ４５";
        var result = TextNormalizer.Normalize(raw);

        TestAssert.True(result.HadStylizedOrBoxedText);
        TestAssert.Equal("ARCTIC Glow LOUNGE W26 P45", result.NormalizedText);
    }

    [Fact]
    public void ReplacesUnknownFfxivPuaIconsWithSpaces()
    {
        var raw = "★\uE03C Arctic Glow \uE03D Mist W1 P2";
        var result = TextNormalizer.Normalize(raw);

        TestAssert.Equal("★ Arctic Glow Mist W1 P2", result.NormalizedText);
    }

    [Fact]
    public void StripsUnicodeBidiAndControlCharacters()
    {
        var raw = "Arctic\u202E Glow\u202C \u2066club\u2069\u0007\u009F\u061C\u200E test";
        var normalized = TextNormalizer.NormalizeToPlain(raw);

        TestAssert.False(normalized.Contains('\u202E'));
        TestAssert.False(normalized.Contains('\u202C'));
        TestAssert.False(normalized.Contains('\u2066'));
        TestAssert.False(normalized.Contains('\u0007'));
        TestAssert.False(normalized.Contains('\u009F'));
        TestAssert.False(normalized.Contains('\u061C'));
        TestAssert.False(normalized.Contains('\u200E'));
        TestAssert.Equal("Arctic Glow club test", normalized);
    }

    [Fact]
    public void ExtractsNameWithoutCatastrophicBacktrackingOnUnclosedPrefix()
    {
        var hostile = "[" + new string('-', 120) + " / + + + Shadow Lounge";
        var norm = TextNormalizer.Normalize(hostile);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var name = VenueNameExtractor.Extract(norm, [], null, "Tester");
        sw.Stop();

        TestAssert.True(sw.ElapsedMilliseconds < 250, $"Name extraction took {sw.ElapsedMilliseconds}ms (ReDoS guard failed).");
        TestAssert.False(string.IsNullOrWhiteSpace(name));
    }

    private static string Boxed(string text)
    {
        var chars = new char[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            chars[i] = c switch
            {
                >= 'A' and <= 'Z' => (char)(0xE071 + (c - 'A')),
                >= '0' and <= '9' => (char)(0xE08F + (c - '0')),
                '+' => '\uE0AF',
                '?' => '\uE0B0',
                _ => c,
            };
        }

        return new string(chars);
    }

    [Fact]
    public void BridgesInlineConnectorsAndDecorativeSeparatorsInStylizedTitles()
    {
        var velvet = TextNormalizer.Normalize($"{Boxed("VELVET")} & {Boxed("VICES")} is open 18+ NSFW");
        TestAssert.Equal("Velvet & Vices", VenueNameExtractor.Extract(velvet, [], null, "Host"));

        var rud = TextNormalizer.Normalize($"☆ {Boxed("NOW")} ☆ // ☆ {Boxed("RUD3/NAME2/NAME3")} ☆ 8p-3a EST ☆ Dynamis | Marilith | LB W27 P28");
        TestAssert.Equal("Rud3/Name2/Name3", VenueNameExtractor.Extract(rud, [], null, "Host"));

        var ophePossessive = TextNormalizer.Normalize($"{Boxed("OPHE")}'s - {Boxed("CLUB")}! | 8:00pm EST");
        TestAssert.Equal("Ophe's - Club", VenueNameExtractor.Extract(ophePossessive, [], null, "Host"));

        var opheFull = TextNormalizer.Normalize($"{Boxed("OPHE")}'{Boxed("LIA")} - {Boxed("LOUNGE")} | Kraken-Goblet-W29-P19");
        TestAssert.Equal("Ophe'lia - Lounge", VenueNameExtractor.Extract(opheFull, [], null, "Host"));

        var mathScriptMixed = TextNormalizer.Normalize("\U0001D4AA\U0001D4C5\U0001D4BD\u212F\U0001D4C1\U0001D4BE\U0001D4B6's Lounge");
        TestAssert.Equal("Ophelia's", VenueNameExtractor.Extract(mathScriptMixed, [], null, "Host"));

        var mathScriptFull = TextNormalizer.Normalize("\U0001D4AA\U0001D4C5\U0001D4BD\u212F\U0001D4C1\U0001D4BE\U0001D4B6's \u2112\u2134\U0001D4CA\U0001D4C3\u210A\u212F");
        TestAssert.Equal("Ophelia's Lounge", VenueNameExtractor.Extract(mathScriptFull, [], null, "Host"));

        var cuddleStars = TextNormalizer.Normalize($"☆{Boxed("CUDDLE")}☆{Boxed("PUDDLE")}☆{Boxed("HIDEAWAY")}☆ Live DJs!");
        TestAssert.Equal("Cuddle Puddle Hideaway", VenueNameExtractor.Extract(cuddleStars, [], null, "Host"));

        var moonlightGamba = TextNormalizer.Normalize($"☆{Boxed("MOONLIGHT")}☆{Boxed("GAMBA")}☆{Boxed("DRT")}☆");
        TestAssert.Equal("Moonlight", VenueNameExtractor.Extract(moonlightGamba, [], null, "Host"));

        var puaSep = TextNormalizer.Normalize($"\uE0C0{Boxed("CLUB")}\uE0C0{Boxed("PULSE")}\uE0C0");
        TestAssert.Equal("Club Pulse", VenueNameExtractor.Extract(puaSep, [], null, "Host"));

        var trailingRating = TextNormalizer.Normalize($"{Boxed("NEON")} - {Boxed("18+")}");
        TestAssert.Equal("Neon", VenueNameExtractor.Extract(trailingRating, [], null, "Host"));
    }

    [Fact]
    public void RatingStatusRegexAvoidsReDoSOnPathologicalInput()
    {
        var hostile1 = string.Concat(Enumerable.Repeat("+18", 40)) + "X";
        var hostile2 = string.Concat(Enumerable.Repeat("lgbt+", 40)) + "X";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        _ = VenueNameExtractor.Extract(TextNormalizer.Normalize(hostile1), [], null, "Host");
        _ = VenueNameExtractor.Extract(TextNormalizer.Normalize(hostile2), [], null, "Host");
        sw.Stop();

        TestAssert.True(sw.ElapsedMilliseconds < 100, $"RatingStatusOnlyRegex took {sw.ElapsedMilliseconds}ms (ReDoS regression).");
    }

    [Fact]
    public void ExtractsCleanVenueNamesFromCurlyTagsMidAdBracketsAndReferenceMarks()
    {
        var siren = TextNormalizer.Normalize("♥ {Aether}[18+] The Siren's Hideout - Come, bring your woes and let them wash away in the waters. Cact - Gob - W28 - P54 ♥");
        TestAssert.Equal("The Siren's Hideout", VenueNameExtractor.Extract(siren, [], null, "Host"));

        var nest = TextNormalizer.Normalize("[AFK, lala friendly] The Nest. A cosy Library and Garden with many\nplaces to Sit, Relax and enjoy yourself. Prim-Fam-Gob-W14-P35");
        TestAssert.Equal("The Nest", VenueNameExtractor.Extract(nest, [], null, "Host"));

        var deadOfNight = TextNormalizer.Normalize("[18+ | AFK | Lala-friendly] Bathhouse Open 24/7 ♥ | [The Dead Of Night] | Bathhouse/Lounge | Aether- Fae - Gob - W12, P38~");
        TestAssert.Equal("The Dead Of Night", VenueNameExtractor.Extract(deadOfNight, [], null, "Host"));

        var bunjour = TextNormalizer.Normalize("[NOW OPEN]※★BUNJOUR CAFE★ ※Stop by for a cup or Chill & AFK https://bunjourcafe.carrd.co/ Primal | Lamia | Mist | W24 | P14");
        TestAssert.Equal("BUNJOUR CAFE", VenueNameExtractor.Extract(bunjour, ["https://bunjourcafe.carrd.co/"], null, "Host"));
    }
}
