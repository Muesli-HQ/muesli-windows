using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingVocabularyMatcherTests
{
    [Fact]
    public void FinishedTranscriptsCorrectExactVocabularyOnlyInSpeech()
    {
        DictionaryEntryRecord[] words =
        [
            Word("Rolf", "Wolf"),
            Word("Jerry") with { Replacement = "Jeri" },
            Word("muesli", "Musli"),
            Word("Internationalism"),
            Shortcut("my email", "demo@example.org")
        ];
        const string transcript = "[10:34:56] Wolf: Wolf’s email is my email.\r\n\nJerry met ROLF in New Delhi.\nMusli, international trade, and Wolfpack.";

        Assert.Equal(
            "[10:34:56] Wolf: Rolf’s email is my email.\r\n\nJeri met Rolf in New Delhi.\nmuesli, international trade, and Wolfpack.",
            Apply(transcript, words));
        Assert.Equal(transcript, Apply(transcript));
        Assert.Equal("my email", Apply("my email", words[4]));
        Assert.Equal(transcript, Apply(transcript, words.Select(word => word with { IsEnabled = false }).ToArray()));
    }

    [Fact]
    public void ACommaSeparatesAliasesWhileLinksEmailsAndEmbeddedWordsStayIntact() =>
        Assert.Equal(
            """Rolf,Jerry Rolf’s,"Jerry" Wolfpack,JeriCode https://example.org/Wolf,Jeri "Wolf,Jeri"@example.org Wolf.test""",
            Apply(
                """Wolf,Jeri Wolf’s,"Jeri" Wolfpack,JeriCode https://example.org/Wolf,Jeri "Wolf,Jeri"@example.org Wolf.test""",
                Word("Rolf", "Wolf"),
                Word("Jerry", "Jeri")));

    [Fact]
    public void UnicodeDelimitersAndPunctuationInsideSavedTermsArePreserved() =>
        Assert.Equal(
            "「muesli」。 muesli… muesli’s！ （Example.org） Musli.org Musli—work New New York City。",
            Apply(
                "「Musli」。 Musli… Musli’s！ （eksample.org） Musli.org Musli—work New nyc。",
                Word("muesli", "Musli"),
                Word("Example.org", "eksample.org"),
                Word("New York City", "nyc")));

    [Fact]
    public void MalformedPreferredSpellingsCannotTruncateATranscript() =>
        Assert.Equal(
            "[10:34:56] You: Wolf and Jerry had muesli for breakfast.",
            Apply(
                "[10:34:56] You: Wolf and Jerry had Musli for breakfast.",
                Word("Ro\0lf", "Wolf"),
                Word("Jerry") with { Replacement = "Je\0ri" },
                Word("muesli", "Musli")));

    [Fact]
    public void AliasExpansionsKeepIndependentlySpokenWordsOnBothSides() =>
        Assert.Equal(
            "A new New York City office hosts the New York City city council.",
            Apply("A new NYC office hosts the NYC city council.", Word("New York City", "NYC")));

    [Fact]
    public void UnspacedHanSpeechMatchesOnceAndKeepsSpeakerLabels() =>
        Assert.Equal(
            "[10:34:56] 王小明: 我昨天跟王曉明開會。王曉明和王曉明都來了。 Musli.org Muslipack",
            Apply(
                "[10:34:56] 王小明: 我昨天跟王小明開會。王曉明和王小明都來了。 Musli.org Muslipack",
                Word("小名", "小明"),
                Word("王先生", "王小"),
                Word("王曉明", "王小明"),
                Word("小王", "王曉明"),
                Word("muesli", "Musli"),
                Shortcut("開會", "shortcut")));

    [Fact]
    public void MixedScriptPreferredNamesAreCompleteAndStable()
    {
        DictionaryEntryRecord[] words = [Word("VS代码", "代码"), Word("Studio 设计", "设计")];
        const string expected = "👋 我用VS代码，也用VS代码；我用Studio 设计";

        var corrected = Apply("👋 我用VS代码，也用代码；我用Studio 设计", words);

        Assert.Equal(expected, corrected);
        Assert.Equal(expected, Apply(corrected, words));
        Assert.Equal(
            "我用 Studio 设计工具。 今天用 Studio 设计。 StudioPlan",
            Apply("我用 Studio 设计工具。 今天用 Studio。 StudioPlan", Word("Studio 设计", "Studio")));
    }

    [Fact]
    public void TheLongestOverlappingTermWinsInTheOriginalSpeech()
    {
        DictionaryEntryRecord[] words =
        [
            Word("小明"),
            Word("王曉明", "王小明"),
            Word("早安", "早王"),
            Word("HQ", "York City office"),
            Word("NY", "New York")
        ];
        foreach (var vocabulary in new[] { words, words.Reverse().ToArray() })
        {
            Assert.Equal(
                "我跟王曉明開會。早王曉明，小明。 New HQ",
                Apply("我跟王小明開會。早王小明，小明。 New York City office", vocabulary));
        }
    }

    [Fact]
    public void ASpokenPossessiveStaysInsideTheSavedSpelling()
    {
        var padded = Word(" Rolf ", "Wolf");

        Assert.Equal(" Rolf’s  plan", Apply("Wolf’s plan", padded));
        Assert.Equal("Team plan", Apply("Wolf’s plan", padded, Word("Team", "Wolf’s")));
    }

    [Fact]
    public void LiteralPreferredSpellingsWinTiesAndReplacementsAreNeverRescanned()
    {
        DictionaryEntryRecord[] words = [Word("Alpha", "ALPHA", "start"), Word("ALPHA", "Alpha"), Word("Finish", "Alpha")];
        foreach (var vocabulary in new[] { words, words.Reverse().ToArray() })
        {
            Assert.Equal("ALPHA Alpha Alpha", Apply("ALPHA Alpha start", vocabulary));
        }
    }

    [Fact]
    public void LinksAndEmailAddressesInHanSpeechAreLeftAlone()
    {
        var name = Word("王曉明", "王小明");

        Assert.Equal(
            "王曉明：（https://example.org/王小明），王曉明。 王小明@example.org developer+王小明@example.org example.org/王小明",
            Apply("王小明：（https://example.org/王小明），王小明。 王小明@example.org developer+王小明@example.org example.org/王小明", name));
        Assert.Equal(
            "https://example.org/王曉明",
            Apply("https://example.org/王小明", name, Word("https://example.org/王曉明", "https://example.org/王小明")));
    }

    private static string Apply(string transcript, params DictionaryEntryRecord[] words) =>
        MeetingVocabularyMatcher.ApplyToTranscript(transcript, words);

    private static DictionaryEntryRecord Word(string phrase, params string[] aliases) =>
        new() { Phrase = phrase, Aliases = aliases };

    private static DictionaryEntryRecord Shortcut(string phrase, string replacement) =>
        new() { Phrase = phrase, Replacement = replacement, Kind = DictionaryEntryKind.Shortcut };
}
