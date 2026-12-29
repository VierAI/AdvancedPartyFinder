using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Mirrors <see cref="TextNormalizer.NormalizeToPlain"/> while recording, for every normalized UTF-16 char,
/// the UTF-16 range in the ORIGINAL input that produced it. Used to map parser matches back to chat text.
/// </summary>
internal sealed class MappedNormalizer
{
    public string Text { get; private init; } = string.Empty;
    private int[] origStart = [];
    private int[] origEnd = [];

    /// <summary>Maps a normalized [start, end) range to original [start, end) UTF-16 indices.</summary>
    public (int Start, int End) ToOriginalSpan(int start, int end)
    {
        start = Math.Clamp(start, 0, Text.Length);
        end = Math.Clamp(end, 0, Text.Length);
        while (start < end && char.IsWhiteSpace(Text[start]))
            start++;
        while (end > start && char.IsWhiteSpace(Text[end - 1]))
            end--;
        if (end <= start)
            return (-1, -1);

        var os = origStart[start];
        var oe = origEnd[end - 1];
        return (os, oe);
    }

    private static readonly Dictionary<int, string> SmallCapsLetters = new()
    {
        [0x1D00] = "A", [0x0299] = "B", [0x1D04] = "C", [0x1D05] = "D",
        [0x1D07] = "E", [0xA730] = "F", [0x0262] = "G", [0x029C] = "H",
        [0x026A] = "I", [0x1D0A] = "J", [0x1D0B] = "K", [0x029F] = "L",
        [0x1D0D] = "M", [0x0274] = "N", [0x1D0F] = "O", [0x1D18] = "P",
        [0xA7AF] = "Q", [0x0280] = "R", [0xA731] = "S", [0x1D1B] = "T",
        [0x1D1C] = "U", [0x1D20] = "V", [0x1D21] = "W", [0x028F] = "Y",
        [0x1D22] = "Z",
        [0x0131] = "i", [0x0237] = "j",
    };

    private static readonly Dictionary<int, string> TypographyPunctuation = new()
    {
        [0x2018] = "'", [0x2019] = "'", [0x201C] = "\"", [0x201D] = "\"",
        [0x2013] = "-", [0x2014] = "-", [0x2212] = "-",
        [0x301C] = "~", [0xFF5E] = "~",
        [0x200B] = "", [0xFE0F] = "", [0xFE0E] = "",
    };

    private static bool IsDisallowedControlOrBidi(int cp) =>
        cp is 0x061C
            or 0x200E or 0x200F
            or (>= 0x202A and <= 0x202E)
            or (>= 0x2066 and <= 0x2069)
            or (>= 0x00 and < 0x20 and not ('\r' or '\n' or '\t'))
            or (>= 0x7F and <= 0x9F);

    private static readonly string[] RomanNumerals = ["I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX"];

    private static readonly Regex UniformGluedAddressWordRegex = new(
        @"(?<![A-Za-z0-9])(?<letters>[a-z]{4,22}|[A-Z]{4,22})(?<ward>w?(?:30|[12][0-9]|[1-9]))(?<plot>p(?:60|[1-5][0-9]|[1-9]))?(?![A-Za-z0-9])",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly string[] GluedDistrictSuffixes =
    [
        "shirogane", "empyreum", "lavender", "lavbeds", "lavbed", "goblet",
        "lbeds", "mists", "shiro", "gobby", "empy", "mist", "gob", "emp", "lav", "lb",
    ];

    private static readonly HashSet<string> GluedShortWorldPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ba", "gob", "mid", "mad", "ser", "fae", "bal", "mat", "zal", "fam",
        "cact", "gilg", "sarg", "jen", "bryn", "dia", "mal", "behe", "excal",
        "exo", "hyp", "lam", "levi", "ult", "cuch", "hali", "krak", "mari",
        "raff", "raf", "ada", "sagi", "phx", "rav",
    };

    private static readonly HashSet<string> GluedDataCenterExclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "aether", "aeth", "primal", "prim", "pri", "crystal", "crys", "cry",
        "dynamis", "dyna", "dyn", "chaos", "light", "materia", "elem", "elemental",
        "gaia", "mana", "meteor",
    };

    public static MappedNormalizer Normalize(string input)
    {
        var chars = new List<char>(input.Length + 16);
        var starts = new List<int>(input.Length + 16);
        var ends = new List<int>(input.Length + 16);

        void Emit(string s, int os, int oe)
        {
            foreach (var c in s)
            {
                chars.Add(c);
                starts.Add(os);
                ends.Add(oe);
            }
        }

        var runes = input.EnumerateRunes().ToArray();
        var utf16 = 0;
        for (var rIdx = 0; rIdx < runes.Length; rIdx++)
        {
            var rune = runes[rIdx];
            var cp = rune.Value;
            var os = utf16;
            utf16 += rune.Utf16SequenceLength;
            var oe = utf16;

            if (IsDisallowedControlOrBidi(cp))
                continue;

            if (TextNormalizer.TryDecodeAdjacentShapeAsLetter(runes, rIdx, out var shapeLetter))
            {
                Emit(shapeLetter, os, oe);
                continue;
            }

            if (cp is >= 0xE000 and <= 0xF8FF)
            {
                if (TryDecodeFfxivPua(cp, out var decoded))
                    Emit(decoded, os, oe);
                else
                    Emit(" ", os, oe);
                continue;
            }

            if (TryDecodeEnclosedUnicode(cp, out var enclosed))
            {
                Emit(enclosed, os, oe);
                continue;
            }

            if (SmallCapsLetters.TryGetValue(cp, out var smallCap))
            {
                Emit(smallCap, os, oe);
                continue;
            }

            if (TypographyPunctuation.TryGetValue(cp, out var punct))
            {
                if (punct.Length > 0)
                    Emit(punct, os, oe);
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                Emit(" ", os, oe);
                continue;
            }

            var s = rune.ToString();
            var kd = s.Normalize(NormalizationForm.FormKD);
            if (!string.Equals(kd, s, StringComparison.Ordinal))
            {
                var stripped = StripCombiningMarks(kd);
                if (stripped.Length > 0)
                {
                    Emit(stripped, os, oe);
                    continue;
                }
            }

            Emit(s, os, oe);
        }

        // Collapse whitespace (leading trimmed, runs -> one space, trailing trimmed)
        var cChars = new List<char>(chars.Count);
        var cStarts = new List<int>(chars.Count);
        var cEnds = new List<int>(chars.Count);
        var prevSpace = true;
        for (var i = 0; i < chars.Count; i++)
        {
            if (char.IsWhiteSpace(chars[i]))
            {
                if (!prevSpace)
                {
                    cChars.Add(' ');
                    cStarts.Add(starts[i]);
                    cEnds.Add(ends[i]);
                    prevSpace = true;
                }
            }
            else
            {
                cChars.Add(chars[i]);
                cStarts.Add(starts[i]);
                cEnds.Add(ends[i]);
                prevSpace = false;
            }
        }

        if (cChars.Count > 0 && cChars[^1] == ' ')
        {
            cChars.RemoveAt(cChars.Count - 1);
            cStarts.RemoveAt(cStarts.Count - 1);
            cEnds.RemoveAt(cEnds.Count - 1);
        }

        var collapsed = new string(cChars.ToArray());
        var finalText = SplitGlued(collapsed, cStarts, cEnds, out var fStarts, out var fEnds);

        return new MappedNormalizer
        {
            Text = finalText,
            origStart = fStarts,
            origEnd = fEnds,
        };
    }

    private static string SplitGlued(string text, List<int> starts, List<int> ends, out int[] outStarts, out int[] outEnds)
    {
        outStarts = starts.ToArray();
        outEnds = ends.ToArray();
        if (string.IsNullOrEmpty(text))
            return text;

        MatchCollection matches;
        try
        {
            matches = UniformGluedAddressWordRegex.Matches(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }

        if (matches.Count == 0)
            return text;

        var sb = new StringBuilder(text.Length + 12);
        var ns = new List<int>();
        var ne = new List<int>();
        var lastIdx = 0;
        var any = false;

        void Copy(int from, int to)
        {
            for (var i = from; i < to; i++)
            {
                sb.Append(text[i]);
                ns.Add(starts[i]);
                ne.Add(ends[i]);
            }
        }

        foreach (Match m in matches)
        {
            var letters = m.Groups["letters"].Value;
            if (!TrySplitWorldAndDistrictPrefix(letters, out var splitPos))
                continue;

            any = true;
            Copy(lastIdx, m.Index);

            var lettersIdx = m.Groups["letters"].Index;
            Copy(lettersIdx, lettersIdx + splitPos);
            // inserted space: attribute to boundary between prefix and district
            sb.Append(' ');
            ns.Add(ends[lettersIdx + splitPos - 1]);
            ne.Add(starts[lettersIdx + splitPos]);

            Copy(lettersIdx + splitPos, lettersIdx + letters.Length);
            var ward = m.Groups["ward"];
            sb.Append(' ');
            ns.Add(ends[lettersIdx + letters.Length - 1]);
            ne.Add(starts[ward.Index]);
            Copy(ward.Index, ward.Index + ward.Length);

            var plot = m.Groups["plot"];
            if (plot.Success)
            {
                sb.Append(' ');
                ns.Add(ends[ward.Index + ward.Length - 1]);
                ne.Add(starts[plot.Index]);
                Copy(plot.Index, plot.Index + plot.Length);
            }

            lastIdx = m.Index + m.Length;
        }

        if (!any)
            return text;

        Copy(lastIdx, text.Length);
        outStarts = ns.ToArray();
        outEnds = ne.ToArray();
        return sb.ToString();
    }

    private static bool TrySplitWorldAndDistrictPrefix(string letters, out int splitPos)
    {
        splitPos = -1;
        foreach (var dist in GluedDistrictSuffixes)
        {
            if (letters.Length <= dist.Length + 1)
                continue;
            if (!letters.EndsWith(dist, StringComparison.OrdinalIgnoreCase))
                continue;
            var prefixLen = letters.Length - dist.Length;
            var worldPrefix = letters[..prefixLen];
            if (GluedDataCenterExclusions.Contains(worldPrefix))
                continue;
            if (GluedShortWorldPrefixes.Contains(worldPrefix) ||
                (prefixLen >= 3 && WorldCatalog.TryResolveToken(worldPrefix, out _, allowGluedSuffix: false, allowFuzzy: false)))
            {
                splitPos = prefixLen;
                return true;
            }
        }

        return false;
    }

    private static bool TryDecodeFfxivPua(int cp, out string decoded)
    {
        if (cp is >= 0xE071 and <= 0xE08A) { decoded = ((char)('A' + (cp - 0xE071))).ToString(); return true; }
        if (cp is >= 0xE08F and <= 0xE0AE) { decoded = (cp - 0xE08F).ToString(CultureInfo.InvariantCulture); return true; }
        if (cp == 0xE0AF) { decoded = "+"; return true; }
        if (cp == 0xE0B0) { decoded = "?"; return true; }
        if (cp is >= 0xE0B1 and <= 0xE0B9) { decoded = RomanNumerals[cp - 0xE0B1]; return true; }
        if (cp is >= 0xE060 and <= 0xE069) { decoded = (cp - 0xE060).ToString(CultureInfo.InvariantCulture); return true; }
        if (cp is 0xE040 or 0xE041) { decoded = " "; return true; }
        decoded = string.Empty;
        return false;
    }

    private static bool TryDecodeEnclosedUnicode(int cp, out string decoded)
    {
        decoded = string.Empty;
        if (cp is >= 0x1F130 and <= 0x1F149) decoded = ((char)('A' + (cp - 0x1F130))).ToString();
        else if (cp is >= 0x1F150 and <= 0x1F169) decoded = ((char)('A' + (cp - 0x1F150))).ToString();
        else if (cp is >= 0x1F170 and <= 0x1F189) decoded = ((char)('A' + (cp - 0x1F170))).ToString();
        else if (cp is >= 0x1F1E6 and <= 0x1F1FF) decoded = ((char)('A' + (cp - 0x1F1E6))).ToString();
        else if (cp is >= 0x24B6 and <= 0x24CF) decoded = ((char)('A' + (cp - 0x24B6))).ToString();
        else if (cp is >= 0x24D0 and <= 0x24E9) decoded = ((char)('a' + (cp - 0x24D0))).ToString();
        else if (cp is >= 0x2460 and <= 0x2473) decoded = (cp - 0x2460 + 1).ToString(CultureInfo.InvariantCulture);
        else if (cp == 0x24EA) decoded = "0";
        else if (cp is >= 0x2776 and <= 0x277F) decoded = (cp - 0x2776 + 1).ToString(CultureInfo.InvariantCulture);
        return decoded.Length > 0;
    }

    private static string StripCombiningMarks(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
                sb.Append(ch);
        }

        return sb.ToString();
    }
}

