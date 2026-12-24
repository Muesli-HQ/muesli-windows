using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services.Text;

public static partial class TraditionalChineseOutput
{
    public const string LanguageCode = "zh-TW";
    private const string ToSimplified = "Hant-Hans";
    private const string ToTraditional = "Hans-Hant";
    private static readonly Rune SharedGlyph = new('了');

    public static bool IsSelected(string? language) =>
        LanguageCode.Equals(language?.Trim(), StringComparison.OrdinalIgnoreCase);

    public static string Apply(string text, string? language) =>
        IsSelected(language) && text.Length > 0
            ? EastAsianRun().Replace(text, run => KanaOrHangul().IsMatch(run.Value) ? run.Value : ConvertRun(run.Value))
            : text;

    public static bool JoinsHanBoundary(string previous, string next) =>
        Rune.DecodeLastFromUtf16(previous, out var last, out _) == System.Buffers.OperationStatus.Done &&
        Rune.DecodeFromUtf16(next, out var first, out _) == System.Buffers.OperationStatus.Done &&
        SingleHan().IsMatch(last.ToString()) && SingleHan().IsMatch(first.ToString());

    private static string ConvertRun(string text)
    {
        var source = text.EnumerateRunes().ToArray();
        var simplified = IcuTransliterator.Transform(ToSimplified, text);
        var simplifiedGlyphs = simplified.EnumerateRunes().ToArray();
        var traditionalGlyphs = IcuTransliterator.Transform(ToTraditional, simplified).EnumerateRunes().ToArray();
        if (simplifiedGlyphs.Length != source.Length || traditionalGlyphs.Length != source.Length)
        {
            return string.Concat(source.Select(ConvertGlyph));
        }

        var hasSimplifiedGlyph = source.Where((glyph, index) =>
            glyph == simplifiedGlyphs[index] && glyph != traditionalGlyphs[index] && ConvertGlyph(glyph) != glyph).Any();
        return hasSimplifiedGlyph
            ? string.Concat(source.Select((glyph, index) =>
                glyph == simplifiedGlyphs[index] && glyph != SharedGlyph ? traditionalGlyphs[index] : glyph))
            : text;
    }

    private static Rune ConvertGlyph(Rune glyph)
    {
        var text = glyph.ToString();
        if (glyph == SharedGlyph || IcuTransliterator.Transform(ToSimplified, text) != text) return glyph;
        var converted = IcuTransliterator.Transform(ToTraditional, text).EnumerateRunes().ToArray();
        return converted.Length == 1 ? converted[0] : glyph;
    }

    [GeneratedRegex(@"[\u2E80-\u2FDF\u3005-\u3007\u3021-\u3029\u3038-\u303B\u3040-\u30FF\u31F0-\u31FF\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF\uD840-\uD8BF\uDC00-\uDFFF\u1100-\u11FF\u3130-\u318F\uAC00-\uD7AF\uFF66-\uFF9D]+")]
    private static partial Regex EastAsianRun();

    [GeneratedRegex(@"[\u3040-\u30FF\u31F0-\u31FF\u1100-\u11FF\u3130-\u318F\uAC00-\uD7AF\uFF66-\uFF9D]")]
    private static partial Regex KanaOrHangul();

    [GeneratedRegex(@"^(?:[\u2E80-\u2FDF\u3005-\u3007\u3021-\u3029\u3038-\u303B\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]|[\uD840-\uD8BF][\uDC00-\uDFFF])$")]
    private static partial Regex SingleHan();
}

internal static class IcuTransliterator
{
    private const int Forward = 0;
    private const int BufferOverflow = 15;
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, nint> Open = new(StringComparer.Ordinal);

    public static string Transform(string id, string text)
    {
        try
        {
            lock (Gate) return Handle(id) is var handle and not 0 ? Transform(handle, text) : text;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return text;
        }
    }

    private static nint Handle(string id)
    {
        if (Open.TryGetValue(id, out var known)) return known;
        var status = 0;
        var opened = OpenTransliterator(id, id.Length, Forward, 0, 0, 0, ref status);
        return Open[id] = status <= 0 ? opened : 0;
    }

    private static string Transform(nint handle, string text)
    {
        for (var capacity = (text.Length * 2) + 16; ; capacity *= 2)
        {
            var buffer = new char[capacity];
            text.CopyTo(buffer);
            var (length, limit, status) = (text.Length, text.Length, 0);
            Transliterate(handle, buffer, ref length, capacity, 0, ref limit, ref status);
            if (status == BufferOverflow) continue;
            return status <= 0 ? new string(buffer, 0, length) : text;
        }
    }

    [DllImport("icu.dll", EntryPoint = "utrans_openU", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint OpenTransliterator(
        string id, int idLength, int direction, nint rules, int rulesLength, nint parseError, ref int status);

    [DllImport("icu.dll", EntryPoint = "utrans_transUChars", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern void Transliterate(
        nint transliterator, [In, Out] char[] text, ref int length, int capacity, int start, ref int limit, ref int status);
}
