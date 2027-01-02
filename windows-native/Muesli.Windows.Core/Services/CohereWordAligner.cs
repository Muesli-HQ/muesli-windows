using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Muesli.Windows.Services;

/// <summary>A word as it reads in the transcript, with its leading space, and its time in seconds.</summary>
internal readonly record struct TimedWord(string Text, float Start, float Duration);

/// <summary>
/// Times the words of a finished Cohere Transcribe 2 transcript, to the encoder's 80 ms frames, the way
/// Cohere's own processor does (<c>align_word_timestamps</c> in transformers' cohere_asr_v2). The scores
/// only say where a known word is: the highest-scoring label of a frame is usually a token the model
/// never learned, so the words cannot be read from them directly.
/// </summary>
internal sealed class CohereWordAligner
{
    private const float FrameSeconds = 0.08f;

    // A second without a label inside one word. A year read aloud can pause for most of that.
    private const int StrayGapFrames = 12;

    private readonly Dictionary<string, int> _labels = [];
    private readonly Dictionary<(string Left, string Right), int> _merges = [];

    internal CohereWordAligner(IReadOnlyList<string> labels, IEnumerable<string> merges)
    {
        for (int index = 0; index < labels.Count; index++) _labels.Add(labels[index], index);
        foreach (var rule in merges)
        {
            int space = rule.IndexOf(' ');
            if (space <= 0 || space == rule.Length - 1) throw new InvalidDataException("Invalid BPE pair.");
            // The GGUF includes the decoder merge table. Restrict it to pieces that
            // exist in the CTC vocabulary, preserving the original rank order.
            var pair = (rule[..space], rule[(space + 1)..]);
            if (_labels.ContainsKey(pair.Item1 + pair.Item2)) _merges.TryAdd(pair, _merges.Count);
        }
    }

    public CohereWordAligner(string tokenizerPath)
    {
        using var stream = File.OpenRead(tokenizerPath);
        using var document = JsonDocument.Parse(stream);
        var model = document.RootElement.GetProperty("model");
        foreach (var entry in model.GetProperty("vocab").EnumerateObject())
        {
            _labels[entry.Name] = entry.Value.GetInt32();
        }

        foreach (var pair in model.GetProperty("merges").EnumerateArray())
        {
            _merges.TryAdd((pair[0].GetString()!, pair[1].GetString()!), _merges.Count);
        }
    }

    /// <summary>
    /// Times each word against one score per label for every frame, the last label being the blank.
    /// Punctuation on its own joins its neighbour. Null when nothing can be timed.
    /// </summary>
    public IReadOnlyList<TimedWord>? Align(IReadOnlyList<string> words, ReadOnlySpan<float> scores, int labelCount)
    {
        var blank = labelCount - 1;
        var labels = new List<int>();
        var texts = new List<string>();
        var firstLabels = new List<int>();
        var leading = "";
        foreach (var word in words)
        {
            var wordLabels = Labels(word).Where(label => label != blank).ToArray();
            if (wordLabels.Length > 0)
            {
                texts.Add(leading + word);
                firstLabels.Add(labels.Count);
                labels.AddRange(wordLabels);
                leading = "";
            }
            else if (texts.Count > 0)
            {
                texts[^1] += word;
            }
            else
            {
                leading += word;
            }
        }

        if (texts.Count == 0)
        {
            return null;
        }

        // Very fast speech can hold more labels than frames, so each frame is then counted twice.
        var split = 1;
        var spans = PlaceLabels(labels, scores, labelCount, split) ?? PlaceLabels(labels, scores, labelCount, split = 2);
        if (spans is null)
        {
            return null;
        }

        var seconds = FrameSeconds / split;
        return
        [
            .. texts.Select((text, index) =>
            {
                var next = index + 1 < texts.Count ? firstLabels[index + 1] : labels.Count;
                var (first, last) = WithoutStrayLabels(spans.AsSpan(firstLabels[index]..next), StrayGapFrames * split);
                return new TimedWord(text, first * seconds, (last + 1 - first) * seconds);
            })
        ];
    }

    /// <summary>
    /// The frames of one word. Now and then a word's first label lands in the silence before it, more
    /// than a second early, so only the part of the word that holds together counts: the one with the
    /// most labels, or the later of two equal ones.
    /// </summary>
    internal static (int First, int Last) WithoutStrayLabels(ReadOnlySpan<(int First, int Last)> labels, int maximumGap)
    {
        var (bestStart, bestCount) = (0, 0);
        var start = 0;
        for (var i = 1; i <= labels.Length; i++)
        {
            if (i < labels.Length && labels[i].First - labels[i - 1].Last - 1 <= maximumGap)
            {
                continue;
            }

            if (i - start >= bestCount)
            {
                (bestStart, bestCount) = (start, i - start);
            }

            start = i;
        }

        return (labels[bestStart].First, labels[bestStart + bestCount - 1].Last);
    }

    /// <summary>
    /// The most likely frames of each label, in order (CTC forced alignment): every label gets at least
    /// one frame, and a repeated label needs a blank in between. Null when there are too few frames.
    /// </summary>
    internal static (int First, int Last)[]? PlaceLabels(
        IReadOnlyList<int> labels, ReadOnlySpan<float> scores, int labelCount, int split = 1)
    {
        var frames = scores.Length / labelCount * split;
        var repeats = Enumerable.Range(1, Math.Max(0, labels.Count - 1)).Count(i => labels[i] == labels[i - 1]);
        if (labels.Count == 0 || frames < labels.Count + repeats)
        {
            return null;
        }

        // States alternate blank, label, blank, label, ... blank.
        var blank = labelCount - 1;
        var states = 2 * labels.Count + 1;
        var best = new float[states];
        var next = new float[states];
        Array.Fill(best, float.NegativeInfinity);
        var steps = new byte[frames, states];
        for (var frame = 0; frame < frames; frame++)
        {
            var row = scores.Slice(frame / split * labelCount, labelCount);
            for (var state = 0; state < states; state++)
            {
                var score = frame == 0 ? (state < 2 ? 0 : float.NegativeInfinity) : best[state];
                byte step = 0;
                if (frame > 0 && state > 0 && best[state - 1] > score)
                {
                    score = best[state - 1];
                    step = 1;
                }

                if (frame > 0 && state > 1 && state % 2 == 1 &&
                    labels[state / 2] != labels[state / 2 - 1] && best[state - 2] > score)
                {
                    score = best[state - 2];
                    step = 2;
                }

                // Relative to the blank, which keeps the sums small and changes no comparison.
                next[state] = state % 2 == 0 ? score : score + row[labels[state / 2]] - row[blank];
                steps[frame, state] = step;
            }

            (best, next) = (next, best);
        }

        var spans = new (int First, int Last)[labels.Count];
        Array.Fill(spans, (-1, -1));
        var current = best[states - 2] > best[states - 1] ? states - 2 : states - 1;
        for (var frame = frames - 1; frame >= 0; frame--)
        {
            if (current % 2 == 1)
            {
                var label = current / 2;
                spans[label] = (frame, spans[label].Last < 0 ? frame : spans[label].Last);
            }

            current -= steps[frame, current];
        }

        return spans;
    }

    /// <summary>The labels of one word: its characters, joined in the tokenizer's merge order.</summary>
    internal IReadOnlyList<int> Labels(string word)
    {
        var text = Normalize(word);
        if (text.Length == 0)
        {
            return [];
        }

        var pieces = ("\u2581" + text.Replace(' ', '\u2581')).EnumerateRunes().Select(rune => rune.ToString()).ToList();
        while (true)
        {
            var at = -1;
            var earliest = int.MaxValue;
            for (var i = 0; i + 1 < pieces.Count; i++)
            {
                if (_merges.TryGetValue((pieces[i], pieces[i + 1]), out var rank) && rank < earliest)
                {
                    (at, earliest) = (i, rank);
                }
            }

            if (at < 0)
            {
                break;
            }

            pieces[at] += pieces[at + 1];
            pieces.RemoveAt(at + 1);
        }

        // A character outside the vocabulary is spelled as its UTF-8 bytes.
        return
        [
            .. pieces.SelectMany(piece => _labels.TryGetValue(piece, out var label)
                ? [label]
                : Encoding.UTF8.GetBytes(piece).Select(value => _labels[$"<0x{value:X2}>"]))
        ];
    }

    /// <summary>
    /// The tokenizer's own text rules: lower case, no punctuation or symbols, and a full stop only
    /// between digits.
    /// </summary>
    internal static string Normalize(string word)
    {
        var runes = word.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
            .Replace("ß", "ss", StringComparison.Ordinal)
            .Replace('ς', 'σ')
            .Replace('\u066B', '.')
            .EnumerateRunes()
            .ToArray();
        var result = new StringBuilder();
        for (var i = 0; i < runes.Length; i++)
        {
            var rune = runes[i];
            if (Rune.IsWhiteSpace(rune))
            {
                result.Append(' ');
            }
            else if (rune.Value == '.'
                ? i > 0 && i + 1 < runes.Length && Rune.IsNumber(runes[i - 1]) && Rune.IsNumber(runes[i + 1])
                : !IsControlPunctuationOrSymbol(rune))
            {
                result.Append(rune.ToString());
            }
        }

        return result.ToString().Trim();
    }

    private static bool IsControlPunctuationOrSymbol(Rune rune) =>
        Rune.IsPunctuation(rune) || Rune.IsSymbol(rune) ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;
}
