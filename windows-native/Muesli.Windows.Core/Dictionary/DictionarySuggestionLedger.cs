namespace Muesli.Windows.Services;

/// <summary>
/// What happens to a detected correction, ported from macOS <c>MuesliController</c>
/// (<c>addDictionarySuggestion</c>, <c>acceptDictionarySuggestion</c>, <c>dismissDictionarySuggestion</c>).
/// Pure functions over the settings record and the dictionary, so the rules are testable without
/// a window. Showing a prompt or letting it time out is not an answer: only Add or Ignore stops a
/// correction from being offered again.
/// </summary>
public static class DictionarySuggestionLedger
{
    public const int MaxSuggestions = 50;
    public const int MaxDismissedKeys = 200;

    /// <summary>
    /// Auto-learned corrections come from one observed edit, so they match more strictly than a
    /// word the user typed into the dictionary (macOS <c>DictionarySuggestion.customWord</c>).
    /// </summary>
    public const double AcceptedMatchingThreshold = 0.92;

    /// <summary>macOS <c>DictionarySuggestion.key</c>: trimmed, whitespace-collapsed, lower-cased.</summary>
    public static string Key(string observed, string replacement) => $"{Normalize(observed)}->{Normalize(replacement)}";

    /// <summary>
    /// Records a detected correction. Returns the settings to save (null when nothing changes) and
    /// the suggestion to prompt for (null when it must not be offered).
    /// </summary>
    public static (MuesliSettings? Settings, DictionarySuggestion? Prompt) Add(
        MuesliSettings settings,
        DictionarySuggestion suggestion,
        IEnumerable<DictionaryEntryRecord> dictionary)
    {
        if (!settings.EnableDictionaryCorrectionPrompts) return (null, null);
        var observed = (suggestion.Observed ?? "").Trim();
        var replacement = (suggestion.Replacement ?? "").Trim();
        if (observed.Length == 0 || replacement.Length == 0 || observed == replacement) return (null, null);

        var key = Key(observed, replacement);
        if ((settings.DismissedDictionarySuggestionKeys ?? []).Contains(key)) return (null, null);
        var entries = dictionary.ToList();
        if (IsAnswered(entries, observed, replacement)) return (null, null);

        var existing = (settings.DictionarySuggestions ?? []).FirstOrDefault(item => Key(item.Observed, item.Replacement) == key);
        // The producing rule found for this dictation is kept with the suggestion; an older copy that
        // had none picks it up.
        var prompt = existing is null
            ? new DictionarySuggestion(observed, replacement, suggestion.ProducingRuleId)
            : existing.ProducingRuleId is null && suggestion.ProducingRuleId is not null
                ? existing with { ProducingRuleId = suggestion.ProducingRuleId }
                : existing;
        var list = new List<DictionarySuggestion> { prompt };
        list.AddRange((settings.DictionarySuggestions ?? []).Where(item => Key(item.Observed, item.Replacement) != key));
        return (settings with { DictionarySuggestions = list.Take(MaxSuggestions).ToArray() }, prompt);
    }

    /// <summary>
    /// True when the dictionary leaves nothing to suggest: a word already makes this correction, or the
    /// phrase triggers a voice shortcut, which a word rule could never override.
    /// </summary>
    public static bool IsAnswered(IReadOnlyList<DictionaryEntryRecord> dictionary, string observed, string replacement)
    {
        var key = Key(observed, replacement);
        return DictionaryEntryRules.FindShortcut(dictionary, observed) is not null ||
               dictionary.Any(entry => entry.IsEnabled && entry.Kind == DictionaryEntryKind.Vocabulary &&
                   (Key(entry.Phrase, entry.Replacement) == key ||
                    entry.Aliases.Any(alias => Key(alias, DictionaryEntryRules.Target(entry)) == key)));
    }

    /// <summary>
    /// True when <paramref name="observed"/> was pasted only as part of a shortcut's saved text. Editing
    /// a signature after it is inserted says nothing about how a word was heard, so it is no suggestion.
    /// </summary>
    public static bool IsShortcutOutput(IEnumerable<DictionaryEntryRecord> dictionary, string observed, string? dictionaryInput)
    {
        if (string.IsNullOrWhiteSpace(observed) || string.IsNullOrWhiteSpace(dictionaryInput)) return false;
        var segments = DictionaryCorrectionService.ApplyForDictation(dictionaryInput, dictionary);
        if (!segments.Any(segment => segment.IsLiteral)) return false;
        var pasted = DictationCorrectionMonitorPolicy.CollapsedWhitespace(string.Concat(segments.Select(segment => segment.Text)));
        return DictionaryCorrectionDetector.ContainsPhrase(pasted, observed) &&
               !segments.Any(segment => !segment.IsLiteral && DictionaryCorrectionDetector.ContainsPhrase(
                   DictationCorrectionMonitorPolicy.CollapsedWhitespace(segment.Text), observed));
    }

    /// <summary>
    /// The dictionary rule that produced <paramref name="observed"/> in this dictation, if it can be
    /// shown from <paramref name="dictionaryInput"/>, the text the dictionary pass actually ran on
    /// (after cleanup and filler removal): the word is not in that input, and exactly one rule both
    /// outputs it and, applied to that input, produces it. Otherwise null, and Add changes no rule.
    /// </summary>
    public static string? ProducingRule(IEnumerable<DictionaryEntryRecord> dictionary, string observed, string? dictionaryInput)
    {
        if (string.IsNullOrWhiteSpace(observed) || string.IsNullOrWhiteSpace(dictionaryInput)) return null;
        if (DictionaryCorrectionDetector.ContainsPhrase(dictionaryInput, observed)) return null;
        var producers = dictionary
            .Where(entry => entry.Kind == DictionaryEntryKind.Vocabulary && Normalize(entry.Replacement) == Normalize(observed))
            .Where(entry => DictionaryCorrectionDetector.ContainsPhrase(DictionaryCorrectionService.Apply(dictionaryInput, [entry]), observed))
            .Take(2)
            .ToList();
        return producers.Count == 1 ? producers[0].Id : null;
    }

    /// <summary>
    /// Add: the correction becomes a dictionary entry and leaves the suggestion list. When
    /// <paramref name="producingRuleId"/> names the rule that produced the corrected word, that rule is
    /// pointed at the correction too.
    /// </summary>
    public static (MuesliSettings Settings, IReadOnlyList<DictionaryEntryRecord>? Dictionary) Accept(
        MuesliSettings settings,
        DictionarySuggestion suggestion,
        IReadOnlyList<DictionaryEntryRecord> dictionary,
        string? producingRuleId = null)
    {
        // The card and the Dictionary page both pass the stored suggestion, which carries its producer.
        producingRuleId ??= suggestion.ProducingRuleId;
        var key = Key(suggestion.Observed, suggestion.Replacement);
        var replacement = (suggestion.Replacement ?? "").Trim();
        var observed = Normalize(suggestion.Observed);
        var remaining = settings with
        {
            DictionarySuggestions = (settings.DictionarySuggestions ?? []).Where(item => Key(item.Observed, item.Replacement) != key).ToArray(),
            DismissedDictionarySuggestionKeys = (settings.DismissedDictionarySuggestionKeys ?? []).Where(item => item != key).ToArray()
        };

        // A suggestion with a blank side (only possible from a damaged settings file) would become a
        // rule that deletes words. It is dropped without touching the dictionary. The no-op check is
        // case-sensitive: a capitalization fix (github -> GitHub, api -> API) is a real rule.
        if (observed.Length == 0 || replacement.Length == 0 ||
            string.Equals(suggestion.Observed.Trim(), replacement, StringComparison.Ordinal)) return (remaining, null);

        // The phrase became a voice shortcut after the suggestion was made. The shortcut would always
        // win, and suggestions never touch shortcuts, so there is nothing to add.
        if (DictionaryEntryRules.FindShortcut(dictionary, suggestion.Observed) is not null) return (remaining, null);

        var entries = dictionary.ToList();
        var changed = false;

        // The pasted word may itself be a rule's output (museli -> Musli, then Musli corrected to
        // Muesli). The dictionary pass does not chain rules, so a new Musli -> Muesli rule would never
        // fire; the one rule known to have produced the word is pointed at the correction. Rules that
        // merely share the output are the user's own and are left alone.
        if (producingRuleId is not null)
        {
            var index = entries.FindIndex(entry => entry.Id == producingRuleId && entry.IsEnabled && entry.Kind == DictionaryEntryKind.Vocabulary &&
                                                   Normalize(entry.Replacement) == observed &&
                                                   Normalize(entry.Phrase) != Normalize(replacement));
            if (index >= 0)
            {
                entries[index] = entries[index] with { Replacement = replacement };
                changed = true;
            }
        }

        // The word can also come straight from speech recognition, so it gets its own rule as well.
        // A rule for the same phrase that says something else (musli -> cereal, say, reachable when
        // hosted text skipped the dictionary) is updated rather than shadowed: the dictionary pass
        // takes the first rule for a phrase, so a second one would never apply. Phrases are matched
        // as the dictionary stores them (DictionaryCorrectionService.PhraseKey).
        var phraseKey = DictionaryCorrectionService.PhraseKey(suggestion.Observed);
        var samePhrase = false;
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Kind != DictionaryEntryKind.Vocabulary) continue;
            if (DictionaryCorrectionService.PhraseKey(entries[index].Phrase) != phraseKey)
            {
                if (!DictionaryEntryRules.HasAlias(entries[index], suggestion.Observed)) continue;
                if (entries[index].IsEnabled && DictionaryEntryRules.Target(entries[index]) == replacement) samePhrase = true;
                else
                {
                    // It was listed as a mishearing of another word. It gets its own rule below.
                    entries[index] = entries[index] with
                    {
                        Aliases = entries[index].Aliases.Where(alias => !DictionaryEntryRules.SamePhrase(alias, suggestion.Observed)).ToArray()
                    };
                    changed = true;
                }
                continue;
            }
            samePhrase = true;
            if (entries[index].IsEnabled && entries[index].Replacement == replacement) continue;
            entries[index] = entries[index] with { Replacement = replacement, IsEnabled = true };
            changed = true;
        }

        if (!samePhrase)
        {
            entries.Add(new DictionaryEntryRecord
            {
                Id = $"dict_{Guid.NewGuid():N}",
                Phrase = suggestion.Observed.Trim(),
                Replacement = replacement,
                MatchingThreshold = AcceptedMatchingThreshold
            });
            changed = true;
        }

        return (remaining, changed ? entries : null);
    }

    /// <summary>Ignore: the correction leaves the list and is never offered again.</summary>
    public static MuesliSettings Ignore(MuesliSettings settings, DictionarySuggestion suggestion)
    {
        var key = Key(suggestion.Observed, suggestion.Replacement);
        var dismissed = (settings.DismissedDictionarySuggestionKeys ?? []).Where(item => item != key).Append(key);
        return settings with
        {
            DictionarySuggestions = (settings.DictionarySuggestions ?? []).Where(item => Key(item.Observed, item.Replacement) != key).ToArray(),
            DismissedDictionarySuggestionKeys = dismissed.TakeLast(MaxDismissedKeys).ToArray()
        };
    }

    private static string Normalize(string? value) =>
        string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
}

/// <summary>
/// Timing and snapshot rules of the macOS <c>DictationCorrectionMonitor</c>: poll quickly for the
/// first ten seconds after a paste, then once a second until 45 seconds; judge a text box's content
/// only after it has stayed the same for 1.5 seconds; at most three suggestions per dictation.
/// </summary>
public static class DictationCorrectionMonitorPolicy
{
    public static readonly TimeSpan InitialPollDelay = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan FastPollInterval = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan SteadyPollInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan FastPollingWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MonitoringWindow = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan SnapshotQuietWindow = TimeSpan.FromSeconds(1.5);
    public const int MaxSuggestionsPerSession = 3;
    public const int MaxCandidateCharacters = 2_000;
    public const int MaxEnglishWordCandidates = 128;

    /// <summary>
    /// The text box's content in a comparable form, or null when it cannot be an edit of this
    /// dictation: unchanged, empty, over 2,000 characters, or a very different length.
    /// </summary>
    public static string? NormalizedSnapshot(string? value, string originalText)
    {
        if (value is null) return null;
        var normalized = CollapsedWhitespace(value);
        if (normalized.Length == 0 || normalized.Length > MaxCandidateCharacters) return null;
        // A multi-line paste read back unchanged must not look edited because its line breaks collapsed.
        if (normalized == CollapsedWhitespace(originalText)) return null;

        var originalLength = originalText.Length;
        var allowedDelta = Math.Max(240, originalLength * 2);
        if (normalized.Length < Math.Max(2, originalLength / 2) || Math.Abs(normalized.Length - originalLength) > allowedDelta) return null;
        return normalized;
    }

    /// <summary>
    /// The words to ask the spell checker about: every word the decision needs, then the shortest
    /// other words of both texts, up to 128 in all.
    /// </summary>
    public static IReadOnlySet<string> EnglishWordCandidates(string originalText, string editedText)
    {
        var required = DictionaryCorrectionDetector.RequiredEnglishWordCandidates(originalText, editedText);
        var extra = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in new[] { originalText, editedText })
        {
            foreach (var token in SplitNonLetters(text.ToLowerInvariant()))
            {
                if (token.Length >= 2 && !required.Contains(token)) extra.Add(token);
            }
        }

        var budget = Math.Max(0, MaxEnglishWordCandidates - required.Count);
        var result = new HashSet<string>(required, StringComparer.Ordinal);
        foreach (var word in extra.OrderBy(word => word.Length).ThenBy(word => word, StringComparer.Ordinal).Take(budget)) result.Add(word);
        return result;
    }

    private static IEnumerable<string> SplitNonLetters(string text)
    {
        var start = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            var isLetter = index < text.Length && char.IsLetter(text[index]);
            if (isLetter && start < 0) start = index;
            else if (!isLetter && start >= 0)
            {
                yield return text[start..index];
                start = -1;
            }
        }
    }

    internal static string CollapsedWhitespace(string value) =>
        string.Join(' ', value.Replace(' ', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>
/// The text box as it stood just after the paste, before the user edited it. Edits are judged
/// against this rather than against the dictation alone, so a correction still counts when the
/// box already held the same misheard word elsewhere (the substitution guard compares occurrence
/// counts before and after). macOS compares with the dictation only; this is a Windows refinement.
/// </summary>
public sealed class DictationCorrectionBaseline
{
    private readonly string _original;

    public DictationCorrectionBaseline(string original) => _original = original;

    /// <summary>The first readable content after the paste, or null until one has been seen.</summary>
    public string? Text { get; private set; }

    /// <summary>
    /// Takes one poll's raw reads and returns the ones that are edits worth judging. The first read
    /// that shares the dictation's context becomes the baseline. Later reads are related to the
    /// baseline, not to the dictation alone: correcting the only distinctive word of a short
    /// dictation leaves nothing of it to match, yet the rest of the box still matches the baseline.
    /// </summary>
    public IReadOnlyList<string> EditedSnapshots(IEnumerable<string> reads)
    {
        var edited = new List<string>();
        foreach (var read in reads)
        {
            var collapsed = DictationCorrectionMonitorPolicy.CollapsedWhitespace(read);
            if (collapsed.Length == 0 || collapsed.Length > DictationCorrectionMonitorPolicy.MaxCandidateCharacters) continue;
            if (Text is null)
            {
                if (DictionaryCorrectionDetector.HasSufficientSharedContext(_original, collapsed)) Text = collapsed;
                continue;
            }

            if (collapsed == Text || edited.Contains(collapsed)) continue;
            if (!DictionaryCorrectionDetector.HasSufficientSharedContext(_original, collapsed) &&
                !DictionaryCorrectionDetector.HasSufficientSharedContext(Text, collapsed)) continue;
            // Length rules are measured against the box as pasted, so an unrelated, much longer or
            // much shorter read is still not taken for an edit.
            if (DictationCorrectionMonitorPolicy.NormalizedSnapshot(read, Text) is not null) edited.Add(collapsed);
        }
        return edited;
    }

    /// <summary>What the detector compares an edit with: the baseline once seen, else the dictation.</summary>
    public string Before => Text ?? _original;
}

/// <summary>
/// macOS <c>DictationCorrectionSnapshotStabilizer</c>: a snapshot is judged once, after it has been
/// seen unchanged for the quiet window, so a word being typed is not judged half-written.
/// </summary>
public sealed class DictationCorrectionSnapshotStabilizer
{
    private readonly Dictionary<string, DateTime> _firstSeen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _evaluated = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Observe(IReadOnlyList<string> snapshots, DateTime now, TimeSpan quietWindow)
    {
        var current = snapshots.ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _firstSeen.Keys.Where(key => !current.Contains(key)).ToList()) _firstSeen.Remove(stale);
        foreach (var snapshot in snapshots) _firstSeen.TryAdd(snapshot, now);

        var stable = new List<string>();
        foreach (var snapshot in snapshots)
        {
            if (_evaluated.Contains(snapshot) || !_firstSeen.TryGetValue(snapshot, out var seen) || now - seen < quietWindow) continue;
            _evaluated.Add(snapshot);
            stable.Add(snapshot);
        }
        return stable;
    }
}
