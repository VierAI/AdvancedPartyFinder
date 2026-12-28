using System.Globalization;
using System.Text;

namespace AdvancedPartyFinder.Core.Ml;

public readonly record struct TokenOffset(int Start, int End);

public sealed record EncodedInput(
    long[] InputIds,
    long[] AttentionMask,
    string[] Tokens,
    TokenOffset[] Offsets);

public sealed record DecodedSpan(
    string Label,
    int Start,
    int End,
    string Text);

/// <summary>
/// Zero-dependency pure C# WordPiece tokenizer + BIO span decoder matching apf-wp-v1
/// (nreimers/MiniLM-L6-H384-uncased, trial-v3c).
/// </summary>
public sealed class ApfWordPieceTokenizer
{
    private readonly Dictionary<string, int> vocab;
    private readonly int clsId;
    private readonly int sepId;
    private readonly int unkId;

    public int MaxSeqLen { get; }

    public ApfWordPieceTokenizer(string vocabPath, int maxSeqLen = 128)
    {
        MaxSeqLen = maxSeqLen;
        vocab = new Dictionary<string, int>(32768, StringComparer.Ordinal);
        var idx = 0;
        foreach (var rawLine in File.ReadLines(vocabPath, Encoding.UTF8))
        {
            var tok = rawLine.TrimEnd('\r', '\n');
            vocab[tok] = idx++;
        }

        clsId = vocab["[CLS]"];
        sepId = vocab["[SEP]"];
        unkId = vocab["[UNK]"];
    }

    private static bool IsControl(Rune r)
    {
        var cp = r.Value;
        if (cp == '\t' || cp == '\n' || cp == '\r')
            return false;

        var cat = Rune.GetUnicodeCategory(r);
        return cat is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse
            or UnicodeCategory.OtherNotAssigned;
    }

    private static bool IsWhitespace(Rune r)
    {
        var cp = r.Value;
        if (cp == ' ' || cp == '\t' || cp == '\n' || cp == '\r')
            return true;

        return Rune.GetUnicodeCategory(r) == UnicodeCategory.SpaceSeparator;
    }

    private static bool IsPunctOrSymbol(Rune r)
    {
        var cp = r.Value;
        if ((cp >= 33 && cp <= 47) ||
            (cp >= 58 && cp <= 64) ||
            (cp >= 91 && cp <= 96) ||
            (cp >= 123 && cp <= 126))
        {
            return true;
        }

        var cat = Rune.GetUnicodeCategory(r);
        return cat is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation
            or UnicodeCategory.MathSymbol
            or UnicodeCategory.CurrencySymbol
            or UnicodeCategory.ModifierSymbol
            or UnicodeCategory.OtherSymbol;
    }

    private static bool IsCjk(int cp) =>
        (cp >= 0x4E00 && cp <= 0x9FFF) ||
        (cp >= 0x3400 && cp <= 0x4DBF) ||
        (cp >= 0x20000 && cp <= 0x2A6DF) ||
        (cp >= 0x2A700 && cp <= 0x2B73F) ||
        (cp >= 0x2B740 && cp <= 0x2B81F) ||
        (cp >= 0x2B820 && cp <= 0x2CEAF) ||
        (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0x2F800 && cp <= 0x2FA1F);

    private static string StripAccentsAndLower(string s)
    {
        var lowered = s.ToLowerInvariant();
        var decomp = lowered.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomp.Length);
        foreach (var c in decomp)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }

        return sb.ToString();
    }

    public static List<(string Piece, int Start, int End)> PreTokenize(string text)
    {
        var pieces = new List<(string, int, int)>();
        var n = text.Length;
        var i = 0;
        while (i < n)
        {
            if (!Rune.TryGetRuneAt(text, i, out var r))
            {
                i++;
                continue;
            }

            var cp = r.Value;
            var step = r.Utf16SequenceLength;
            if (cp == 0 || cp == 0xFFFD || IsControl(r) || IsWhitespace(r))
            {
                i += step;
                continue;
            }

            if (IsPunctOrSymbol(r) || IsCjk(cp))
            {
                pieces.Add((text.Substring(i, step), i, i + step));
                i += step;
                continue;
            }

            var start = i;
            var prev = r;
            i += step;
            while (i < n)
            {
                if (!Rune.TryGetRuneAt(text, i, out var cur))
                    break;

                var cp2 = cur.Value;
                if (cp2 == 0 || cp2 == 0xFFFD || IsControl(cur) || IsWhitespace(cur) || IsPunctOrSymbol(cur) || IsCjk(cp2))
                    break;

                if (Rune.IsDigit(prev) != Rune.IsDigit(cur))
                    break;

                if (Rune.IsLower(prev) && Rune.IsUpper(cur))
                    break;

                prev = cur;
                i += cur.Utf16SequenceLength;
            }

            pieces.Add((text.Substring(start, i - start), start, i));
        }

        return pieces;
    }

    private List<string> WordPiece(string normPiece)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(normPiece))
            return result;

        if (normPiece.Length > 100)
        {
            result.Add("[UNK]");
            return result;
        }

        var start = 0;
        var n = normPiece.Length;
        while (start < n)
        {
            var end = n;
            string? matched = null;
            while (start < end)
            {
                var sub = normPiece.Substring(start, end - start);
                if (start > 0)
                    sub = "##" + sub;

                if (vocab.ContainsKey(sub))
                {
                    matched = sub;
                    break;
                }

                end--;
            }

            if (matched is null)
            {
                result.Clear();
                result.Add("[UNK]");
                return result;
            }

            result.Add(matched);
            start = end;
        }

        return result;
    }

    public EncodedInput Encode(string text)
    {
        var maxBody = MaxSeqLen - 2;
        var ids = new List<long>(MaxSeqLen) { clsId };
        var tokens = new List<string>(MaxSeqLen) { "[CLS]" };
        var offsets = new List<TokenOffset>(MaxSeqLen) { new(0, 0) };

        foreach (var (rawPiece, cStart, cEnd) in PreTokenize(text))
        {
            var norm = StripAccentsAndLower(rawPiece);
            if (norm.Length == 0)
                continue;

            foreach (var wp in WordPiece(norm))
            {
                if (ids.Count - 1 >= maxBody)
                    break;

                ids.Add(vocab.TryGetValue(wp, out var id) ? id : unkId);
                tokens.Add(wp);
                offsets.Add(new TokenOffset(cStart, cEnd));
            }

            if (ids.Count - 1 >= maxBody)
                break;
        }

        ids.Add(sepId);
        tokens.Add("[SEP]");
        offsets.Add(new TokenOffset(0, 0));

        var mask = new long[ids.Count];
        Array.Fill(mask, 1L);
        return new EncodedInput(ids.ToArray(), mask, tokens.ToArray(), offsets.ToArray());
    }

    public static List<DecodedSpan> DecodeBioSpans(
        string text,
        int[] bioLabelIds,
        TokenOffset[] offsets,
        string[] bioLabels)
    {
        var spans = new List<DecodedSpan>();
        string? curType = null;
        var curStart = -1;
        var curEnd = -1;

        void Flush()
        {
            if (curType is not null && curStart >= 0 && curEnd > curStart && curEnd <= text.Length)
                spans.Add(new DecodedSpan(curType, curStart, curEnd, text.Substring(curStart, curEnd - curStart)));
            curType = null;
            curStart = -1;
            curEnd = -1;
        }

        var len = Math.Min(bioLabelIds.Length, offsets.Length);
        for (var i = 0; i < len; i++)
        {
            var off = offsets[i];
            if (off.Start == 0 && off.End == 0)
            {
                Flush();
                continue;
            }

            var lbl = bioLabels[bioLabelIds[i]];
            if (lbl == "O")
            {
                Flush();
                continue;
            }

            var dash = lbl.IndexOf('-');
            var pfx = lbl.Substring(0, dash);
            var ent = lbl.Substring(dash + 1);
            if (pfx == "B")
            {
                Flush();
                curType = ent;
                curStart = off.Start;
                curEnd = off.End;
            }
            else if (pfx == "I")
            {
                if (curType == ent)
                {
                    curEnd = Math.Max(curEnd, off.End);
                }
                else
                {
                    Flush();
                    curType = ent;
                    curStart = off.Start;
                    curEnd = off.End;
                }
            }
        }

        Flush();
        return spans;
    }
}
