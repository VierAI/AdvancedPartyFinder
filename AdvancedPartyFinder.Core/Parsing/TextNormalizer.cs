using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AdvancedPartyFinder.Core.Parsing;

public readonly record struct StylizedSegment(string Text, string GapBefore);

public readonly record struct NormalizationResult(
    string NormalizedText,
    bool HadStylizedOrBoxedText,
    IReadOnlyList<string> BoxedSegments,
    IReadOnlyList<StylizedSegment>? StylizedSegments = null);

/// <summary>
/// Converts FFXIV Private Use Area (SeIconChar) boxed letters/numbers and Unicode stylized alphabets
/// into clean, searchable ASCII text while extracting boxed title segments.
/// </summary>
public static class TextNormalizer
{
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

    private static bool IsStylizedMathOrFullwidth(int cp) =>
        cp is (>= 0x1D400 and <= 0x1D7FF)
            or (>= 0xFF01 and <= 0xFF5E)
            or 0x2102
            or (>= 0x210A and <= 0x210E)
            or (>= 0x2110 and <= 0x2113)
            or 0x2115
            or (>= 0x2119 and <= 0x211D)
            or 0x2124
            or 0x2128
            or 0x212C
            or 0x212D
            or (>= 0x212F and <= 0x2131)
            or 0x2133
            or 0x2134;

    private static bool IsInlineTitleConnector(char c) =>
        c is ' ' or '&' or '/' or '\'' or '-' or '+' or '.' or ',' or ':' or '~';

    private static readonly string[] RomanNumerals =
    [
        "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX",
    ];

    // Whole-word uniform-case glued address: <world_prefix><district_prefix><ward 1..30>[p<plot 1..60>]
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

    /// <summary>
    /// Splits uniform-case whole-word glued housing tokens (e.g. "sergob12" -> "ser gob 12",
    /// "bagob28" -> "ba gob 28", "SERGOB12" -> "SER GOB 12") so downstream WordPiece tokenization
    /// and regex parsers see separate WORLD, DISTRICT, and WARD tokens.
    /// Records every inserted space index (in the returned string) for reverse offset mapping.
    /// </summary>
    public static string SplitGluedAddressWords(string text, out IReadOnlyList<int> insertedSpaceIndices)
    {
        if (string.IsNullOrEmpty(text))
        {
            insertedSpaceIndices = Array.Empty<int>();
            return text;
        }

        MatchCollection matches;
        try
        {
            matches = UniformGluedAddressWordRegex.Matches(text);
        }
        catch (RegexMatchTimeoutException)
        {
            insertedSpaceIndices = Array.Empty<int>();
            return text;
        }

        if (matches.Count == 0)
        {
            insertedSpaceIndices = Array.Empty<int>();
            return text;
        }

        StringBuilder? sb = null;
        List<int>? spaces = null;
        var lastIdx = 0;

        foreach (Match m in matches)
        {
            var letters = m.Groups["letters"].Value;
            if (!TrySplitWorldAndDistrictPrefix(letters, out var splitPos))
                continue;

            sb ??= new StringBuilder(text.Length + 12);
            spaces ??= [];

            sb.Append(text, lastIdx, m.Index - lastIdx);

            // World prefix + space + District suffix + space + Ward (+ optional space + Plot)
            sb.Append(letters, 0, splitPos);
            spaces.Add(sb.Length);
            sb.Append(' ');
            sb.Append(letters, splitPos, letters.Length - splitPos);
            spaces.Add(sb.Length);
            sb.Append(' ');
            sb.Append(m.Groups["ward"].Value);

            if (m.Groups["plot"].Success)
            {
                spaces.Add(sb.Length);
                sb.Append(' ');
                sb.Append(m.Groups["plot"].Value);
            }

            lastIdx = m.Index + m.Length;
        }

        if (sb is null)
        {
            insertedSpaceIndices = Array.Empty<int>();
            return text;
        }

        sb.Append(text, lastIdx, text.Length - lastIdx);
        insertedSpaceIndices = spaces!;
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

    /// <summary>
    /// Maps a character offset in the post-split text back to the pre-split text given the
    /// sorted <paramref name="insertedSpaceIndices"/> returned by <see cref="SplitGluedAddressWords"/>.
    /// </summary>
    public static int MapPostSplitOffsetToPreSplit(int postSplitOffset, IReadOnlyList<int> insertedSpaceIndices)
    {
        if (insertedSpaceIndices.Count == 0 || postSplitOffset <= 0)
            return postSplitOffset;

        var shift = 0;
        for (var i = 0; i < insertedSpaceIndices.Count; i++)
        {
            if (insertedSpaceIndices[i] < postSplitOffset)
                shift++;
            else
                break;
        }

        return Math.Max(0, postSplitOffset - shift);
    }

    public static NormalizationResult Normalize(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return new NormalizationResult(string.Empty, false, Array.Empty<string>(), Array.Empty<StylizedSegment>());

        var runes = input.EnumerateRunes().ToArray();
        var sb = new StringBuilder(input.Length + 16);
        var boxedSegments = new List<string>();
        var stylizedSegments = new List<StylizedSegment>();
        var currentBoxed = new StringBuilder();
        var pendingConnector = new StringBuilder();
        var gapSinceLastBoxed = new StringBuilder();
        var hadStylized = false;
        var hasEmittedSegment = false;
        var currentBoxedTouchedPlainAlnum = false;

        void MarkBoxedStartBoundary()
        {
            if (currentBoxed.Length == 0 && sb.Length > 0 && char.IsAsciiLetterOrDigit(sb[^1]))
                currentBoxedTouchedPlainAlnum = true;
        }

        void AppendGapChar(char ch)
        {
            if (!hasEmittedSegment || gapSinceLastBoxed.Length >= 24)
                return;

            if (ch == ' ' && (gapSinceLastBoxed.Length == 0 || gapSinceLastBoxed[^1] == ' '))
                return;

            gapSinceLastBoxed.Append(ch);
        }

        void AppendGapText(string text)
        {
            foreach (var ch in text)
                AppendGapChar(ch);
        }

        void AppendGapRune(Rune r)
        {
            if (!hasEmittedSegment || gapSinceLastBoxed.Length >= 24)
                return;

            Span<char> buf = stackalloc char[2];
            var len = r.EncodeToUtf16(buf);
            for (var k = 0; k < len; k++)
                AppendGapChar(buf[k]);
        }

        bool TryBufferConnectorChar(char ch)
        {
            if (currentBoxed.Length == 0 || !IsInlineTitleConnector(ch))
                return false;

            if (ch == ' ' && pendingConnector.Length > 0 && pendingConnector[^1] == ' ')
                return true;

            if (pendingConnector.Length >= 6)
                return false;

            pendingConnector.Append(ch);
            return true;
        }

        void FlushPendingConnectorIntoBoxed()
        {
            if (pendingConnector.Length == 0)
                return;

            currentBoxed.Append(pendingConnector);
            pendingConnector.Clear();
        }

        void FlushBoxed(bool followedByPlainAlnum = false)
        {
            if (currentBoxed.Length > 0)
            {
                var seg = CollapseSpaces(currentBoxed.ToString());
                var touchesPlainAlnum = currentBoxedTouchedPlainAlnum ||
                    (followedByPlainAlnum && pendingConnector.Length == 0);

                if (!touchesPlainAlnum)
                {
                    if (seg.Length >= 2)
                        boxedSegments.Add(seg);

                    if (seg.Length >= 2 || (seg.Length == 1 && char.IsLetter(seg[0])))
                    {
                        stylizedSegments.Add(new StylizedSegment(
                            seg,
                            hasEmittedSegment ? gapSinceLastBoxed.ToString() : string.Empty));
                        hasEmittedSegment = true;
                        gapSinceLastBoxed.Clear();
                    }
                    else
                    {
                        AppendGapText(seg);
                    }
                }
                else
                {
                    AppendGapText(seg);
                }

                currentBoxed.Clear();
                currentBoxedTouchedPlainAlnum = false;
            }

            if (pendingConnector.Length > 0)
            {
                for (var k = 0; k < pendingConnector.Length; k++)
                    AppendGapChar(pendingConnector[k]);
                pendingConnector.Clear();
            }
        }

        bool IsStylizedGlyphRune(Rune r)
        {
            var rcp = r.Value;
            if (rcp is >= 0xE000 and <= 0xF8FF)
                return TryDecodeFfxivPua(rcp, out _, out var boxed) && boxed;
            if (TryDecodeEnclosedUnicode(rcp, out _, out var enclosedBlock) && enclosedBlock)
                return true;
            if (SmallCapsLetters.ContainsKey(rcp))
                return true;
            return IsStylizedMathOrFullwidth(rcp);
        }

        bool IsMidWordMixedStylizedRun(int startIndex)
        {
            // Preceded directly by a plain ASCII letter/digit (e.g. "al[G]ob" or "Gob[2][8]")
            if (currentBoxed.Length == 0 && sb.Length > 0 && char.IsAsciiLetterOrDigit(sb[^1]))
                return true;

            // Followed directly after this contiguous stylized run by a plain ASCII letter/digit (e.g. "[B]al", "[G]ob")
            var j = startIndex + 1;
            while (j < runes.Length && IsStylizedGlyphRune(runes[j]))
                j++;

            return j < runes.Length && runes[j].Value <= 0x7F && char.IsAsciiLetterOrDigit((char)runes[j].Value);
        }

        for (var i = 0; i < runes.Length; i++)
        {
            var rune = runes[i];
            var cp = rune.Value;

            if (IsDisallowedControlOrBidi(cp))
                continue;

            // 0. Context-sensitive geometric shape-as-letter decoding (e.g. △P◯CRYPH△-X -> APOCRYPHA-X)
            if (TryDecodeAdjacentShapeAsLetter(runes, i, out var shapeLetter))
            {
                hadStylized = true;
                if (!IsMidWordMixedStylizedRun(i))
                {
                    MarkBoxedStartBoundary();
                    sb.Append(shapeLetter);
                    FlushPendingConnectorIntoBoxed();
                    currentBoxed.Append(shapeLetter);
                }
                else
                {
                    FlushBoxed();
                    sb.Append(shapeLetter);
                    AppendGapText(shapeLetter);
                }
                continue;
            }

            // 1. FFXIV Private Use Area (SeIconChar)
            if (cp is >= 0xE000 and <= 0xF8FF)
            {
                if (TryDecodeFfxivPua(cp, out var decoded, out var isBoxedText))
                {
                    hadStylized = true;
                    if (isBoxedText && !IsMidWordMixedStylizedRun(i))
                    {
                        MarkBoxedStartBoundary();
                        sb.Append(decoded);
                        FlushPendingConnectorIntoBoxed();
                        currentBoxed.Append(decoded);
                    }
                    else
                    {
                        FlushBoxed();
                        sb.Append(decoded);
                        AppendGapText(decoded);
                    }
                }
                else
                {
                    // Unknown game icon glyph (decorative separator, arrow, job icon) -> bridge inline or emit space
                    sb.Append(' ');
                    if (!TryBufferConnectorChar(' '))
                    {
                        FlushBoxed();
                        AppendGapChar(' ');
                    }
                }

                continue;
            }

            // 2. Enclosed / Squared / Negative / Regional Indicator Latin letters
            if (TryDecodeEnclosedUnicode(cp, out var enclosed, out var isStylizedBlock))
            {
                hadStylized = true;
                if (isStylizedBlock && !IsMidWordMixedStylizedRun(i))
                {
                    MarkBoxedStartBoundary();
                    sb.Append(enclosed);
                    FlushPendingConnectorIntoBoxed();
                    currentBoxed.Append(enclosed);
                }
                else
                {
                    FlushBoxed();
                    sb.Append(enclosed);
                    AppendGapText(enclosed);
                }
                continue;
            }

            // 3a. Small caps & dotless letters (part of stylized names)
            if (SmallCapsLetters.TryGetValue(cp, out var smallCap))
            {
                hadStylized = true;
                if (!IsMidWordMixedStylizedRun(i))
                {
                    MarkBoxedStartBoundary();
                    sb.Append(smallCap);
                    FlushPendingConnectorIntoBoxed();
                    currentBoxed.Append(smallCap);
                }
                else
                {
                    FlushBoxed();
                    sb.Append(smallCap);
                    AppendGapText(smallCap);
                }
                continue;
            }

            // 3b. Typography punctuation & ignored zero-width/variation selectors
            if (TypographyPunctuation.TryGetValue(cp, out var punct))
            {
                if (punct.Length > 0)
                {
                    sb.Append(punct);
                    if (punct.Length == 1 && TryBufferConnectorChar(punct[0]))
                        continue;

                    FlushBoxed();
                    AppendGapText(punct);
                }

                continue;
            }

            // 4. All Unicode whitespace (before FormKD so thin/em/non-breaking spaces stay whitespace)
            if (Rune.IsWhiteSpace(rune))
            {
                sb.Append(' ');
                if (cp is '\r' or '\n')
                {
                    FlushBoxed();
                    AppendGapText(" | ");
                }
                else if (!TryBufferConnectorChar(' '))
                {
                    FlushBoxed();
                    AppendGapChar(' ');
                }

                continue;
            }

            // 5. Mathematical Alphanumeric Symbols, Letterlike Math holes & Fullwidth via FormKD
            var s = rune.ToString();
            var kd = s.Normalize(NormalizationForm.FormKD);
            if (!string.Equals(kd, s, StringComparison.Ordinal))
            {
                var stripped = StripCombiningMarks(kd);
                if (stripped.Length > 0)
                {
                    if (IsStylizedMathOrFullwidth(cp) && !IsMidWordMixedStylizedRun(i))
                    {
                        hadStylized = true;
                        MarkBoxedStartBoundary();
                        FlushPendingConnectorIntoBoxed();
                        currentBoxed.Append(stripped);
                    }
                    else
                    {
                        if (IsStylizedMathOrFullwidth(cp))
                            hadStylized = true;
                        FlushBoxed();
                        AppendGapText(stripped);
                    }

                    sb.Append(stripped);
                    continue;
                }
            }

            // 6. Plain ASCII possessive/contraction suffix directly after "'" (e.g. "OPHE's")
            if (currentBoxed.Length > 0 &&
                pendingConnector.Length == 1 &&
                pendingConnector[0] == '\'' &&
                cp is 's' or 'S' or 't' or 'T' or 'd' or 'D' or 'm' or 'M' &&
                (i + 1 >= runes.Length || !Rune.IsLetter(runes[i + 1])))
            {
                var suffix = (char)cp;
                FlushPendingConnectorIntoBoxed();
                currentBoxed.Append(suffix);
                sb.Append(suffix);
                continue;
            }

            // 7. Inline ASCII title connector characters between stylized tokens (e.g. "&", "/", "-", "'")
            if (cp <= 0x7F && TryBufferConnectorChar((char)cp))
            {
                sb.Append((char)cp);
                continue;
            }

            FlushBoxed(followedByPlainAlnum: cp <= 0x7F && char.IsAsciiLetterOrDigit((char)cp));
            AppendGapRune(rune);
            sb.Append(s);
        }

        FlushBoxed();

        var normalized = SplitGluedAddressWords(CollapseSpaces(sb.ToString()), out _);
        return new NormalizationResult(normalized, hadStylized, boxedSegments, stylizedSegments);
    }

    public static string NormalizeToPlain(string? input) => Normalize(input).NormalizedText;

    internal static bool TryDecodeAdjacentShapeAsLetter(ReadOnlySpan<Rune> runes, int index, out string letter)
    {
        letter = runes[index].Value switch
        {
            // SeIconChar.Triangle (0xE04D) + Unicode △ / ▲ / Δ / ∆ / Λ -> "A" when attached to a letter
            0xE04D or 0x25B3 or 0x25B2 or 0x0394 or 0x2206 or 0x039B => "A",
            // SeIconChar.Circle (0xE04A) + Unicode ◯ / ○ -> "O" when attached to a letter
            0xE04A or 0x25EF or 0x25CB => "O",
            _ => string.Empty,
        };

        if (letter.Length == 0)
            return false;

        var prevAttached = index > 0 && IsLetterOrShapeWordNeighbor(runes[index - 1]);
        var nextAttached = index + 1 < runes.Length && IsLetterOrShapeWordNeighbor(runes[index + 1]);
        return prevAttached || nextAttached;
    }

    private static bool IsLetterOrShapeWordNeighbor(Rune r)
    {
        var cp = r.Value;
        if (Rune.IsLetter(r))
            return true;
        if (cp is >= 0xE071 and <= 0xE08A)
            return true;
        if (TryDecodeEnclosedUnicode(cp, out var enc, out _) && enc.Length == 1 && char.IsLetter(enc[0]))
            return true;
        if (SmallCapsLetters.ContainsKey(cp))
            return true;
        return false;
    }

    private static bool TryDecodeFfxivPua(int cp, out string decoded, out bool isBoxedText)
    {
        // Boxed letters A-Z: U+E071 .. U+E08A (SeIconChar.BoxedLetterA .. BoxedLetterZ)
        if (cp is >= 0xE071 and <= 0xE08A)
        {
            decoded = ((char)('A' + (cp - 0xE071))).ToString();
            isBoxedText = true;
            return true;
        }

        // Boxed numbers 0-31: U+E08F .. U+E0AE (SeIconChar.BoxedNumber0 .. BoxedNumber31)
        if (cp is >= 0xE08F and <= 0xE0AE)
        {
            decoded = (cp - 0xE08F).ToString(CultureInfo.InvariantCulture);
            isBoxedText = true;
            return true;
        }

        // Boxed plus: U+E0AF
        if (cp == 0xE0AF)
        {
            decoded = "+";
            isBoxedText = true;
            return true;
        }

        // Boxed question mark: U+E0B0
        if (cp == 0xE0B0)
        {
            decoded = "?";
            isBoxedText = true;
            return true;
        }

        // Boxed Roman numerals I-IX: U+E0B1 .. U+E0B9
        if (cp is >= 0xE0B1 and <= 0xE0B9)
        {
            decoded = RomanNumerals[cp - 0xE0B1];
            isBoxedText = true;
            return true;
        }

        // Outlined numbers 0-9: U+E060 .. U+E069
        if (cp is >= 0xE060 and <= 0xE069)
        {
            decoded = (cp - 0xE060).ToString(CultureInfo.InvariantCulture);
            isBoxedText = true;
            return true;
        }

        // Auto-translate brackets U+E040 / U+E041 -> space
        if (cp is 0xE040 or 0xE041)
        {
            decoded = " ";
            isBoxedText = false;
            return true;
        }

        // HQ / Collectible / Clock / Arrow symbols -> space
        decoded = string.Empty;
        isBoxedText = false;
        return false;
    }

    private static bool TryDecodeEnclosedUnicode(int cp, out string decoded, out bool isStylizedBlock)
    {
        // Squared Latin Capital Letters 🄰..🅉
        if (cp is >= 0x1F130 and <= 0x1F149)
        {
            decoded = ((char)('A' + (cp - 0x1F130))).ToString();
            isStylizedBlock = true;
            return true;
        }

        // Negative Circled Latin Capital Letters 🅐..🅩
        if (cp is >= 0x1F150 and <= 0x1F169)
        {
            decoded = ((char)('A' + (cp - 0x1F150))).ToString();
            isStylizedBlock = true;
            return true;
        }

        // Negative Squared Latin Capital Letters 🅰..🆉
        if (cp is >= 0x1F170 and <= 0x1F189)
        {
            decoded = ((char)('A' + (cp - 0x1F170))).ToString();
            isStylizedBlock = true;
            return true;
        }

        // Regional Indicator Symbols 🇦..🇿
        if (cp is >= 0x1F1E6 and <= 0x1F1FF)
        {
            decoded = ((char)('A' + (cp - 0x1F1E6))).ToString();
            isStylizedBlock = true;
            return true;
        }

        // Circled Latin Capital Ⓐ..Ⓩ
        if (cp is >= 0x24B6 and <= 0x24CF)
        {
            decoded = ((char)('A' + (cp - 0x24B6))).ToString();
            isStylizedBlock = true;
            return true;
        }

        // Circled Latin Small ⓐ..ⓩ
        if (cp is >= 0x24D0 and <= 0x24E9)
        {
            decoded = ((char)('a' + (cp - 0x24D0))).ToString();
            isStylizedBlock = true;
            return true;
        }

        // Circled numbers ①..⑳
        if (cp is >= 0x2460 and <= 0x2473)
        {
            decoded = (cp - 0x2460 + 1).ToString(CultureInfo.InvariantCulture);
            isStylizedBlock = false;
            return true;
        }

        // Circled zero ⓪
        if (cp == 0x24EA)
        {
            decoded = "0";
            isStylizedBlock = false;
            return true;
        }

        // Negative circled numbers ❶..❿
        if (cp is >= 0x2776 and <= 0x277F)
        {
            decoded = (cp - 0x2776 + 1).ToString(CultureInfo.InvariantCulture);
            isStylizedBlock = false;
            return true;
        }

        decoded = string.Empty;
        isStylizedBlock = false;
        return false;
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

    private static string CollapseSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        var prevSpace = true;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }
}
