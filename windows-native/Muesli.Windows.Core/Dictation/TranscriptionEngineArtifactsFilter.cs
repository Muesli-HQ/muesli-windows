using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

/// <summary>
/// Port of macOS TranscriptionEngineArtifactsFilter.swift: strips model control tokens and
/// non-speech annotations (e.g. <c>[BLANK_AUDIO]</c>) and prompt leakage, keeping real speech.
/// </summary>
public static class TranscriptionEngineArtifactsFilter
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Only decoder controls. Never match arbitrary tags, language codes, speaker changes,
    // numeric timestamps or sound annotations in meeting and import text.
    private const string Common = "end|endoftext|im_end|nospeech|notimestamp|nodiarize|noitn|pnc|startofcontext|startoftranscript";
    private static readonly Regex Controls = ControlPattern(Common);
    private static readonly Regex WhisperControls = ControlPattern(Common + "|notimestamps|transcribe|translate");
    private static readonly Regex SenseVoiceBoundary = new(@"^(?:<s>\s*)+|(?:\s*</s>)+$", RegexOptions.CultureInvariant);

    private static Regex ControlPattern(string names) =>
        new(@"[ \t]?(?:<\|[ \t]*(?:" + names + @")[ \t]*\|>[ \t]*)+", Options);

    /// <summary>Clean one decoder output, before joining chunks or applying user corrections.</summary>
    internal static string StripControls(string? text, NativeAsrModelKind? model = null)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!text.Contains('<')) return text;
        if (model == NativeAsrModelKind.SenseVoice)
            text = SenseVoiceBoundary.Replace(text, "");
        if (!text.Contains("<|", StringComparison.Ordinal)) return text;

        var pattern = model == NativeAsrModelKind.Whisper ? WhisperControls : Controls;
        return pattern.Replace(text, match =>
        {
            var end = match.Index + match.Length;
            // Preserve a quoted literal in code, e.g. print("<|end|>").
            if (match.Index > 0 && end < text.Length && text[match.Index - 1] == text[end] &&
                text[end] is '`' or '"' or '\'') return match.Value;
            if (match.Index == 0 || end == text.Length || char.IsWhiteSpace(text[match.Index - 1]) ||
                char.IsWhiteSpace(text[end]) || text[end] is ',' or '.' or ';' or ':' or '!' or '?' or '。' or '，' or '！' or '？')
                return "";
            return " ";
        });
    }

    private static readonly Regex SpeechSymbols = new(@"<\s*(?:eou|eob|unk|blank|pad)\s*>", Options);

    internal static string CleanLive(string? text)
    {
        var clean = StripControls(text);
        return (clean.Contains('<') ? SpeechSymbols.Replace(clean, " ") : clean).Trim();
    }

    private static readonly Regex[] Artifacts =
    [
        new(@"\[\s*(?:blank[_\s-]*audio|no[_\s-]*speech|silence|inaudible|music|applause|laughter|screaming|cheering)\s*\]", Options),
        new(@"[\[(<]\s*(?:speaking\s+in\s+)?(?:a\s+)?foreign\s+language\s*[\])>]", Options),
        SpeechSymbols,
    ];

    private static readonly string[] PromptLeaks =
    [
        @"\btranscribe the spoken audio accurately\.?",
        @"\bif a word is unclear,?\s*use the most likely word that fits well within the context of the overall sentence(?:\s+transcription)?\.?",
    ];

    public static string Apply(string? text)
    {
        var stripped = StripControls(text).Trim();
        var removedArtifact = false;
        foreach (var artifact in Artifacts)
        {
            var filtered = artifact.Replace(stripped, " ");
            removedArtifact |= filtered != stripped;
            stripped = filtered;
        }

        // Streaming decoders can prefix an annotation with a speaker marker; drop it with it.
        if (removedArtifact) stripped = Regex.Replace(stripped, @"^\s*(?:>>|>|»)+\s*", "");
        if (stripped.Length == 0) return stripped;

        foreach (var leak in PromptLeaks)
        {
            stripped = Regex.Replace(stripped, $@"^\s*(?:{leak})(?:\s+|$)", " ", Options);
            stripped = Regex.Replace(stripped, $@"(?:^|\s+)(?:{leak})\s*$", " ", Options);
        }

        if (removedArtifact) stripped = Regex.Replace(stripped, @"[ \t]{2,}", " ");
        stripped = Regex.Replace(stripped, @"[ \t]+([,.;:!?])", "$1");
        return stripped.Trim();
    }
}

/// <summary>
/// Port of macOS DictationPasteSpacing.swift: a trailing space after a finished sentence so
/// back-to-back dictations do not run together. Presentation only; saved text is unchanged.
/// </summary>
public static class DictationPasteSpacing
{
    public static string TrailingSeparator(string text)
    {
        if (text.Length == 0 || char.IsWhiteSpace(text[^1])) return "";
        var end = text.Length;
        while (end > 0 && IsClosingPunctuation(text[end - 1])) end--;
        if (end == 0 || !IsSentenceTerminal(text[end - 1])) return "";
        var content = text[..(end - 1)];
        var last = content.LastOrDefault(char.IsLetter);
        if (last == default) last = content.LastOrDefault(char.IsDigit);
        return last == default || IsUnspacedScript(last) ? "" : " ";
    }

    private static bool IsClosingPunctuation(char c) =>
        c is '"' or '\'' ||
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.ClosePunctuation
            or System.Globalization.UnicodeCategory.FinalQuotePunctuation;

    // .NET regex has no \p{Sentence_Terminal}; this covers Latin, CJK full-width, Arabic, Devanagari danda.
    private static bool IsSentenceTerminal(char c) => c is '.' or '!' or '?' or '…' or '。' or '！' or '？' or '؟' or '।' or '॥';

    private static bool IsUnspacedScript(char c) =>
        c is >= '぀' and <= 'ヿ' or >= '㄀' and <= 'ㄯ' or >= '一' and <= '鿿' or >= '㐀' and <= '䶿';
}
