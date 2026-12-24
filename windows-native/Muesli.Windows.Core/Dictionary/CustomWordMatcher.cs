namespace Muesli.Windows.Services;

internal static class CustomWordMatcher
{
    private const string BoundaryPunctuation = ".,!?;:\"'()[]{}";
    private const string StraightPossessive = "'s";
    private const string CurlyPossessive = "\u2019s";

    public static string Apply(string text, IEnumerable<DictionaryEntryRecord> dictionary) =>
        text.Length == 0 ? text : Prepare(dictionary)(text);

    public static Func<string, string> Prepare(IEnumerable<DictionaryEntryRecord> dictionary)
    {
        var entries = Entries(dictionary);
        if (entries.Count == 0) return static text => text;

        var byTokenCount = entries.GroupBy(entry => entry.Tokens.Length)
            .OrderByDescending(group => group.Key)
            .Select(group => (Count: group.Key, Entries: group.ToList()))
            .ToList();
        var checksOverlap = entries.Any(entry => entry.ExtraWords > 0);
        return text => Correct(text, byTokenCount, checksOverlap);
    }

    private static string Correct(string text, List<(int Count, List<Entry> Entries)> byTokenCount, bool checksOverlap)
    {
        var output = new System.Text.StringBuilder(text.Length + 16);
        var position = 0;
        while (position < text.Length)
        {
            if (EndsRun(text[position]))
            {
                output.Append(text[position++]);
                continue;
            }

            var end = position;
            while (end < text.Length && !EndsRun(text[end])) end++;
            AppendCorrected(output, text, position, end, byTokenCount, checksOverlap);
            position = end;
        }

        return output.ToString();
    }

    private static bool EndsRun(char character) => character != ' ' && char.IsWhiteSpace(character);

    private static List<Entry> Entries(IEnumerable<DictionaryEntryRecord> dictionary)
    {
        var words = dictionary.Where(word => word.IsEnabled).Select(word => word.AsPreferredSpelling()).ToList();
        var primary = words
            .Select(word => Entry.Create(word.Phrase, word.TargetWord, word.Kind, word.IsShortcut ? null : ClampThreshold(word.MatchingThreshold)))
            .OfType<Entry>()
            .ToList();
        var aliases = words.SelectMany(word => word.Aliases.Select(alias => Entry.Create(alias, word.TargetWord, word.Kind, null))).OfType<Entry>();
        return [.. primary.Where(entry => entry.Threshold is null), .. primary.Where(entry => entry.Threshold is not null), .. aliases];
    }

    private static double ClampThreshold(double threshold) =>
        double.IsNaN(threshold) || threshold <= 0
            ? DictionaryEntryRecord.DefaultMatchingThreshold
            : Math.Clamp(threshold, DictionaryCorrectionService.MinimumThreshold, DictionaryCorrectionService.MaximumThreshold);

    private static void AppendCorrected(
        System.Text.StringBuilder destination,
        string text,
        int start,
        int end,
        List<(int Count, List<Entry> Entries)> byTokenCount,
        bool checksOverlap)
    {
        var words = SplitWords(text, start, end);
        var output = new List<string>(words.Count);
        var neighbors = new List<Neighbor>();
        var expansions = new List<Expansion>();
        for (var index = 0; index < words.Count;)
        {
            if (BestMatch(text, words, index, byTokenCount) is not { } match)
            {
                output.Add(words[index].In(text));
                if (checksOverlap) neighbors.Add(Neighbor.Spoken);
                index++;
                continue;
            }

            if (checksOverlap)
            {
                var spoken = Span.Between(words[index], words[index + match.Consumed - 1]).In(text);
                var isVocabulary = match.Entry.Kind == DictionaryEntryKind.Vocabulary;
                var rendered = match.Text.Split(' ');
                var neighbor = isVocabulary && spoken.Equals(match.Text, StringComparison.OrdinalIgnoreCase) ? Neighbor.Spoken
                    : isVocabulary && rendered.Length <= match.Consumed ? Neighbor.Corrected
                    : Neighbor.Protected;
                if (match.Entry.ExtraWords > 0)
                {
                    expansions.Add(new Expansion(output.Count, rendered.Length, match.Entry.ExtraWords, !match.IsPossessive));
                }

                output.AddRange(rendered);
                neighbors.AddRange(Enumerable.Repeat(neighbor, rendered.Length));
            }
            else
            {
                output.Add(match.Text);
            }

            index += match.Consumed;
        }

        var omitted = new HashSet<int>();
        foreach (var expansion in expansions) ReuseNeighbors(expansion, output, neighbors, omitted);
        var first = true;
        for (var index = 0; index < output.Count; index++)
        {
            if (omitted.Contains(index)) continue;
            if (!first) destination.Append(' ');
            destination.Append(output[index]);
            first = false;
        }
    }

    private static List<Span> SplitWords(string text, int start, int end)
    {
        var words = new List<Span>();
        for (var index = start; index <= end; index++)
        {
            if (index != end && text[index] != ' ') continue;
            words.Add(new Span(start, index));
            start = index + 1;
        }

        return words;
    }

    private static Match? BestMatch(
        string text, List<Span> words, int index, List<(int Count, List<Entry> Entries)> byTokenCount)
    {
        Match? possessive = null;
        Match? longestFuzzy = null;
        foreach (var (count, entries) in byTokenCount)
        {
            if (index + count > words.Count) continue;
            var phrase = Span.Between(words[index], words[index + count - 1]);
            if (ExactMatch(text, phrase, entries, count, vocabularyOnly: false) is { } exact) return exact;

            if (possessive is not null) continue;
            var parts = Parts(text, words, index, count);
            if (parts is null) continue;
            var last = parts[^1];
            var ending = PossessiveEnding(last.Core);
            if (ending.Length > 0)
            {
                var spokenBase = new Span(phrase.Start, phrase.End - ending.Length - last.Suffix.Length);
                if (ExactMatch(text, spokenBase, entries, count, vocabularyOnly: true) is { } found)
                {
                    possessive = WithPossessive(found, ending, last.Suffix);
                    continue;
                }
            }

            if (longestFuzzy is not null || !KeepsInnerPunctuation(parts)) continue;
            var spoken = parts.Select(part => part.Core.ToLowerInvariant()).ToArray();
            var withoutEnding = spoken.ToArray();
            withoutEnding[^1] = withoutEnding[^1][..^ending.Length];
            Entry? best = null;
            var bestScore = 0.0;
            foreach (var entry in entries.Where(entry => !entry.HasBoundaryPunctuation))
            {
                var score = Similarity(entry.IsPossessive ? spoken : withoutEnding, entry);
                if (score > bestScore) (best, bestScore) = (entry, score);
            }

            if (best is not null)
            {
                longestFuzzy = WithPossessive(
                    new Match(parts[0].Prefix + best.Replacement, count, best), best.IsPossessive ? "" : ending, last.Suffix);
            }
        }

        return possessive ?? longestFuzzy;
    }

    private static Match? ExactMatch(string text, Span phrase, List<Entry> entries, int count, bool vocabularyOnly)
    {
        var spoken = phrase.In(text);
        var core = spoken.AsSpan().Trim(BoundaryPunctuation);
        Match? found = null;
        foreach (var entry in entries)
        {
            if (vocabularyOnly && entry.Kind != DictionaryEntryKind.Vocabulary) continue;
            if (!entry.HasBoundaryPunctuation && !core.Equals(entry.Phrase, StringComparison.OrdinalIgnoreCase)) continue;
            var start = spoken.IndexOf(entry.Phrase, StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            var end = start + entry.Phrase.Length;
            if (!spoken.AsSpan(0, start).Trim(BoundaryPunctuation).IsEmpty || !spoken.AsSpan(end).Trim(BoundaryPunctuation).IsEmpty) continue;
            if (entry.Threshold is not null && IsAlreadyPresent(entry.Replacement, text, new Span(phrase.Start + start, phrase.Start + end)))
            {
                return new Match(spoken, count, entry);
            }

            if (found is not null) continue;
            found = new Match(string.Concat(spoken.AsSpan(0, start), entry.Replacement, spoken.AsSpan(end)), count, entry);
            if (entry.Threshold is null) return found;
        }

        return found;
    }

    private static bool IsAlreadyPresent(string replacement, string text, Span matched)
    {
        var spoken = matched.In(text);
        if (spoken == replacement) return true;
        var body = replacement.Trim();
        if (body.Length == replacement.Length || spoken != body) return false;
        var start = replacement.IndexOf(body, StringComparison.Ordinal);
        return text.AsSpan(0, matched.Start).EndsWith(replacement.AsSpan(0, start)) &&
            text.AsSpan(matched.End).StartsWith(replacement.AsSpan(start + body.Length));
    }

    private static string PossessiveEnding(string word) =>
        word.Length > 2 && (word.EndsWith(StraightPossessive, StringComparison.OrdinalIgnoreCase) || word.EndsWith(CurlyPossessive, StringComparison.OrdinalIgnoreCase))
            ? word[^2..]
            : "";

    private static Match WithPossessive(Match match, string ending, string trailing) => match with
    {
        Text = InsertPossessive(match.Text, ending) + trailing,
        IsPossessive = ending.Length > 0
    };

    private static string InsertPossessive(string text, string ending)
    {
        if (ending.Length == 0) return text;
        var end = text.Length;
        while (end > 0 && (char.IsWhiteSpace(text[end - 1]) || BoundaryPunctuation.Contains(text[end - 1]))) end--;
        return end == 0 || PossessiveEnding(text[..end]).Length > 0 ? text : text.Insert(end, ending);
    }

    private static Part[]? Parts(string text, List<Span> words, int index, int count)
    {
        var parts = new Part[count];
        for (var offset = 0; offset < count; offset++)
        {
            if (PartOf(words[index + offset].In(text)) is not { } part) return null;
            parts[offset] = part;
        }

        return parts;
    }

    private static Part? PartOf(string token)
    {
        var start = 0;
        var end = token.Length;
        while (start < end && BoundaryPunctuation.Contains(token[start])) start++;
        while (end > start && BoundaryPunctuation.Contains(token[end - 1])) end--;
        return start == end ? null : new Part(token[..start], token[start..end], token[end..]);
    }

    private static bool KeepsInnerPunctuation(IReadOnlyList<Part> parts)
    {
        for (var index = 0; index < parts.Count; index++)
        {
            if (index > 0 && parts[index].Prefix.Length > 0) return false;
            if (index < parts.Count - 1 && parts[index].Suffix.Length > 0) return false;
        }

        return true;
    }

    private static double Similarity(string[] spoken, Entry entry)
    {
        if (entry.Threshold is not { } threshold) return 0;
        var total = 0.0;
        for (var index = 0; index < spoken.Length; index++)
        {
            var candidate = spoken[index];
            var target = entry.Tokens[index];
            var combined = (double)(candidate.Length + target.Length);
            if (2.0 * Math.Min(candidate.Length, target.Length) / combined < threshold) return 0;
            var score = Math.Min(
                DictionaryCorrectionService.JaroWinkler(candidate, target),
                1 - SpellingEdits(candidate, target) / combined);
            if (score < threshold) return 0;
            total += score;
        }

        return total / spoken.Length;
    }

    private static int SpellingEdits(string candidate, string target)
    {
        var beforePrevious = new int[target.Length + 1];
        var previous = Enumerable.Range(0, target.Length + 1).ToArray();
        var row = new int[target.Length + 1];
        for (var i = 0; i < candidate.Length; i++)
        {
            row[0] = i + 1;
            for (var j = 0; j < target.Length; j++)
            {
                var substitution = candidate[i] == target[j] ? 0 : 1;
                row[j + 1] = Math.Min(Math.Min(row[j] + 1, previous[j + 1] + 1), previous[j] + substitution);
                if (i > 0 && j > 0 && candidate[i] == target[j - 1] && candidate[i - 1] == target[j])
                {
                    row[j + 1] = Math.Min(row[j + 1], beforePrevious[j - 1] + 1);
                }
            }

            (beforePrevious, previous, row) = (previous, row, beforePrevious);
        }

        return previous[target.Length];
    }

    private static void ReuseNeighbors(Expansion expansion, List<string> output, List<Neighbor> neighbors, HashSet<int> omitted)
    {
        var parts = output.Skip(expansion.Start).Take(expansion.Length).Select(PartOf).OfType<Part>().ToList();
        if (parts.Count != expansion.Length || !KeepsInnerPunctuation(parts)) return;

        var before = parts[0].Prefix.Length == 0 ? Reusable(expansion, output, neighbors, omitted, isBefore: true) : [0];
        var after = expansion.AllowsFollowing && parts[^1].Suffix.Length == 0
            ? Reusable(expansion, output, neighbors, omitted, isBefore: false)
            : [0];
        var (left, right) = before
            .SelectMany(count => after.Select(following => (Left: count, Right: following)))
            .Where(pair => pair.Left + pair.Right <= expansion.Extra)
            .OrderByDescending(pair => pair.Left + pair.Right)
            .ThenByDescending(pair => pair.Left)
            .First();
        if (left > 0)
        {
            var start = expansion.Start - left;
            output[expansion.Start] = PartOf(output[start])?.Prefix + output[expansion.Start];
            omitted.UnionWith(Enumerable.Range(start, left));
        }

        if (right > 0)
        {
            var last = expansion.End - 1;
            output[last] += PartOf(output[last + right])?.Suffix;
            omitted.UnionWith(Enumerable.Range(expansion.End, right));
        }
    }

    private static List<int> Reusable(
        Expansion expansion, List<string> output, List<Neighbor> neighbors, HashSet<int> omitted, bool isBefore)
    {
        var limit = Math.Min(expansion.Extra, isBefore ? expansion.Start : output.Count - expansion.End);
        var lengths = new List<int> { 0 };
        for (var count = 1; count <= limit; count++)
        {
            var from = isBefore ? expansion.Start - count : expansion.End;
            var target = isBefore ? expansion.Start : expansion.End - count;
            var isCopy = Enumerable.Range(0, count).All(offset =>
            {
                var neighbor = from + offset;
                if (omitted.Contains(neighbor) || neighbors[neighbor] == Neighbor.Protected) return false;
                if (!isBefore && neighbors[neighbor] != Neighbor.Spoken) return false;
                return PartOf(output[neighbor]) is { } part &&
                    (part.Prefix.Length == 0 || (isBefore && offset == 0)) &&
                    (part.Suffix.Length == 0 || (!isBefore && offset == count - 1)) &&
                    part.Core.Equals(output[target + offset], StringComparison.OrdinalIgnoreCase);
            });
            if (isCopy) lengths.Add(count);
        }

        return lengths;
    }

    private enum Neighbor
    {
        Spoken,
        Corrected,
        Protected
    }

    private readonly record struct Span(int Start, int End)
    {
        public static Span Between(Span first, Span last) => new(first.Start, last.End);

        public string In(string text) => text[Start..End];
    }

    private sealed record Part(string Prefix, string Core, string Suffix);

    private sealed record Match(string Text, int Consumed, Entry Entry, bool IsPossessive = false);

    private readonly record struct Expansion(int Start, int Length, int Extra, bool AllowsFollowing)
    {
        public int End => Start + Length;
    }

    private sealed record Entry(
        string Phrase,
        string Replacement,
        DictionaryEntryKind Kind,
        double? Threshold,
        string[] Tokens,
        int ExtraWords,
        bool IsPossessive,
        bool HasBoundaryPunctuation)
    {
        public static Entry? Create(string word, string replacement, DictionaryEntryKind kind, double? threshold)
        {
            var phrase = string.Join(' ', word.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
            if (phrase.Length == 0) return null;
            var tokens = phrase.Split(' ');
            var written = replacement.Split(' ');
            var isPlainPhrase = written.All(part => part.Length > 0 && !part.Any(char.IsWhiteSpace));
            return new Entry(
                phrase,
                replacement,
                kind,
                threshold,
                tokens,
                kind == DictionaryEntryKind.Vocabulary && isPlainPhrase ? Math.Max(0, written.Length - tokens.Length) : 0,
                PossessiveEnding(phrase).Length > 0,
                BoundaryPunctuation.Contains(phrase[0]) || BoundaryPunctuation.Contains(phrase[^1]));
        }
    }
}
