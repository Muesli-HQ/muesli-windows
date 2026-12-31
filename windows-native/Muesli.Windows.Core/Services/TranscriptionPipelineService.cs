using System.Diagnostics;
using System.Text.RegularExpressions;
using Muesli.Windows.Services.Text;

namespace Muesli.Windows.Services;

public sealed class TranscriptionPipelineService
{
    private static readonly Regex TimestampSpeakerLine = new(
        @"^(?<prefix>\[\d{2}:\d{2}:\d{2}\]\s+[^:\r\n]+:\s*)(?<body>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BracketSpeakerLine = new(
        @"^(?<prefix>\[[^\]\r\n]+\]\s*)(?<body>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly NativeTextCleanupService _cleanupService;
    private readonly AppLogService? _logService;
    private readonly ITranscriptTextProcessor? _textProcessor;

    public TranscriptionPipelineService(
        NativeTextCleanupService cleanupService,
        AppLogService? logService = null,
        ITranscriptTextProcessor? textProcessor = null)
    {
        _cleanupService = cleanupService;
        _logService = logService;
        _textProcessor = textProcessor;
    }

    public async Task<string> PrepareDictationTextAsync(
        string rawText,
        bool enableCleanup,
        bool removeFillerWords,
        IEnumerable<DictionaryEntryRecord> dictionaryEntries) =>
        (await PrepareDictationTextWithInputAsync(rawText, enableCleanup, removeFillerWords, dictionaryEntries)).Text;

    /// <summary>
    /// The same preparation, also returning the dictionary pass's input (the text after cleanup and
    /// filler removal), so a later correction can be traced to the rule that produced a word.
    /// </summary>
    public async Task<PreparedDictationText> PrepareDictationTextWithInputAsync(
        string rawText,
        bool enableCleanup,
        bool removeFillerWords,
        IEnumerable<DictionaryEntryRecord> dictionaryEntries,
        string languageCode = "en")
    {
        // The fast path never probes model files, loads a vocabulary or waits for inference.
        var cleaned = enableCleanup ? await CleanupAsync(rawText, true, "dictation") : rawText;
        // English pronouns and punctuation rules would corrupt e.g. the Polish conjunction "i".
        var useRules = !enableCleanup && languageCode == "en";
        if (removeFillerWords)
        {
            cleaned = useRules ? FillerWordFilter.RemoveFillers(cleaned) : FillerWordFilter.Apply(cleaned);
        }
        if (useRules)
        {
            cleaned = FastDictationCleanup.Apply(cleaned);
        }

        // Canonical shared-core transcript normalization, applied exactly once at the domain
        // boundary. The returned value is what the repository stores and the shell pastes/displays,
        // so all three stay consistent. Cleanup and dictionary passes keep their existing behavior.
        // Text inserted by a voice shortcut is the one exception: it is delivered exactly as saved.
        var segments = DictionaryCorrectionService.ApplyForDictation(cleaned, dictionaryEntries);
        return new PreparedDictationText(NormalizeAroundLiterals(segments), cleaned);
    }

    private string NormalizeAroundLiterals(IReadOnlyList<DictionaryTextSegment> segments)
    {
        var processor = _textProcessor ?? TranscriptTextProcessing.Current;
        if (!segments.Any(segment => segment.IsLiteral))
        {
            return processor.NormalizeTranscript(string.Concat(segments.Select(segment => segment.Text)));
        }

        var output = new System.Text.StringBuilder();
        for (var index = 0; index < segments.Count; index++)
        {
            var text = segments[index].Text;
            if (segments[index].IsLiteral)
            {
                output.Append(text);
                continue;
            }

            // One space separates spoken words from inserted text, unless that text brings its own.
            var before = index > 0 && char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(segments[index - 1].Text[^1]);
            var after = index < segments.Count - 1 && char.IsWhiteSpace(text[^1]) && !char.IsWhiteSpace(segments[index + 1].Text[0]);
            var words = processor.NormalizeTranscript(text);
            if (words.Length == 0)
            {
                if (before && after) output.Append(' ');
                continue;
            }

            if (before) output.Append(' ');
            output.Append(words);
            if (after) output.Append(' ');
        }

        return output.ToString();
    }

    public async Task<string> PrepareMeetingTranscriptAsync(
        string mergedTranscript,
        bool enableCleanup,
        IEnumerable<DictionaryEntryRecord> dictionaryEntries,
        bool removeFillerWords = false)
    {
        var cleaned = await CleanupAsync(mergedTranscript, enableCleanup, "meeting");
        return FinishSpeakerTranscript(cleaned, removeFillerWords, dictionaryEntries);
    }

    public async Task<string> PrepareImportedTranscriptAsync(
        string rawTranscript,
        bool enableCleanup,
        IEnumerable<DictionaryEntryRecord> dictionaryEntries,
        CancellationToken cancellationToken = default,
        bool removeFillerWords = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cleaned = await CleanupAsync(rawTranscript, enableCleanup, "imported media");
        cancellationToken.ThrowIfCancellationRequested();
        return FinishSpeakerTranscript(cleaned, removeFillerWords, dictionaryEntries);
    }

    /// <summary>
    /// TXT-03: meeting and import transcripts now share dictation's filler-then-dictionary order.
    /// Both passes run on line bodies only, so a timestamp or speaker prefix is never rewritten.
    /// Filler removal is opt-in through the same <c>RemoveFillerWords</c> setting as dictation; the
    /// default <c>false</c> preserves the retired WPF caller's behavior.
    /// </summary>
    private static string FinishSpeakerTranscript(
        string cleaned,
        bool removeFillerWords,
        IEnumerable<DictionaryEntryRecord> dictionaryEntries)
    {
        if (removeFillerWords)
        {
            cleaned = ApplyFillerPreservingSpeakerPrefixes(cleaned);
        }

        return ApplyDictionaryPreservingSpeakerPrefixes(cleaned, dictionaryEntries);
    }

    public void LogTranscriptionResult(string context, TranscriptionResult result, string engineId, string modelId)
    {
        var diagnostic = string.IsNullOrWhiteSpace(result.Diagnostic)
            ? "no diagnostic"
            : result.Diagnostic.Replace(Environment.NewLine, " | ");
        _logService?.Info(
            $"Transcription completed. context={context}; engine={engineId}; model={modelId}; durationMs={result.DurationMs}; segments={result.Segments?.Count ?? 0}; {diagnostic}");
    }

    public static bool HasUsableTimestampedSegments(TranscriptionResult result)
    {
        return result.Segments is { Count: > 0 } &&
               result.Segments.Any(segment => segment.EndMs > segment.StartMs);
    }

    public static string ApplyDictionaryPreservingSpeakerPrefixes(string text, IEnumerable<DictionaryEntryRecord> dictionaryEntries)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var entries = dictionaryEntries.ToList();
        if (entries.Count == 0)
        {
            return text;
        }

        return MapLineBodies(text, body => DictionaryCorrectionService.Apply(body, entries));
    }

    /// <summary>
    /// Applies deterministic filler removal per line body so speaker/timestamp prefixes survive.
    /// </summary>
    public static string ApplyFillerPreservingSpeakerPrefixes(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return MapLineBodies(text, FillerWordFilter.Apply);
    }

    private static string MapLineBodies(string text, Func<string, string> transform)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = ApplyToLineBody(lines[i], transform);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private async Task<string> CleanupAsync(string transcript, bool enableCleanup, string context)
    {
        if (!enableCleanup || string.IsNullOrWhiteSpace(transcript))
        {
            _logService?.Info($"Native cleanup skipped. context={context}; enabled={enableCleanup}; status={NativeTextCleanupService.Status(enableCleanup)}");
            return transcript;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var cleaned = await _cleanupService.CleanupAsync(transcript, enableCleanup);
            stopwatch.Stop();
            _logService?.Info(
                $"Native cleanup completed. context={context}; status={NativeTextCleanupService.Status(enableCleanup)}; durationMs={stopwatch.ElapsedMilliseconds}; changed={!string.Equals(cleaned, transcript, StringComparison.Ordinal)}");
            return cleaned;
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            _logService?.Error($"Native cleanup failed. context={context}; durationMs={stopwatch.ElapsedMilliseconds}; using raw ASR text.", exception);
            return transcript;
        }
    }

    private static string ApplyToLineBody(string line, Func<string, string> transform)
    {
        var timestampMatch = TimestampSpeakerLine.Match(line);
        if (timestampMatch.Success)
        {
            return timestampMatch.Groups["prefix"].Value +
                   transform(timestampMatch.Groups["body"].Value);
        }

        var bracketMatch = BracketSpeakerLine.Match(line);
        if (bracketMatch.Success)
        {
            return bracketMatch.Groups["prefix"].Value +
                   transform(bracketMatch.Groups["body"].Value);
        }

        return transform(line);
    }

}

/// <summary>Dictation text ready to paste, and the dictionary pass input it was made from.</summary>
public sealed record PreparedDictationText(string Text, string DictionaryInput);
