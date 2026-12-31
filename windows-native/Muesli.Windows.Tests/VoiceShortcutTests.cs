using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>
/// Voice shortcuts expand only when the whole phrase was said, only in dictation, and insert exactly
/// what was saved. Words keep their fuzzy matching everywhere.
/// </summary>
public sealed class VoiceShortcutTests
{
    private const string Signature = "Best regards,\n  Sam O'Neil\n\n$1 $& ${name} {0} \\n 100%\tEND";

    private static readonly DictionaryEntryRecord MySignature = Shortcut("my signature", Signature, "sign off", "my sig");

    [Theory]
    [InlineData("my signature")]
    [InlineData("My Signature")]
    [InlineData("my  signature")]
    [InlineData("sign off")]
    [InlineData("My sig")]
    public async Task ATriggerOrAliasInsertsTheSavedTextUnchanged(string spoken)
    {
        Assert.Equal(Signature, await Dictate(spoken, MySignature));
        Assert.Equal($"Thanks. {Signature}", await Dictate($"Thanks. {spoken}", MySignature));
    }

    [Theory]
    [InlineData("my signatures")]
    [InlineData("my signatuer")]
    [InlineData("my signature's")]
    [InlineData("my-signature")]
    [InlineData("mysignature")]
    [InlineData("tommy signature")]
    [InlineData("my own signature")]
    [InlineData("my, signature")]
    [InlineData("signing off")]
    public async Task AnythingButTheWholePhraseIsLeftAlone(string spoken)
    {
        Assert.Equal($"Here is {spoken} now", await Dictate($"Here is {spoken} now", MySignature));
    }

    [Theory]
    [InlineData("Send my signature.", "Send X.")]
    [InlineData("(my signature), then my signature", "(X), then X")]
    [InlineData("my signature my signature", "X X")]
    [InlineData("my signature\nmy signatures", "X my signatures")]
    public async Task PunctuationAroundATriggerStays(string spoken, string expected)
    {
        Assert.Equal(expected, await Dictate(spoken, Shortcut("my signature", "X")));
    }

    [Fact]
    public async Task ShortcutsAndTheirAliasesNeverExpandInMeetingsOrImports()
    {
        var pipeline = Pipeline();
        var dictionary = new[] { MySignature, Word("Muesli", "", "museli") };
        const string line = "[00:00:12] Speaker 1: my signature, sign off, my sig, museli";
        const string expected = "[00:00:12] Speaker 1: my signature, sign off, my sig, Muesli";

        Assert.Equal(expected, await pipeline.PrepareMeetingTranscriptAsync(line, false, dictionary));
        Assert.Equal(expected, await pipeline.PrepareImportedTranscriptAsync(line, false, dictionary));
        Assert.Equal("my signature, sign off, my sig, Muesli",
            DictionaryCorrectionService.Apply("my signature, sign off, my sig, museli", dictionary));
    }

    [Fact]
    public async Task InsertedTextIsNeverMatchedAgain()
    {
        var dictionary = new[]
        {
            Shortcut("my address", "my signature and museli"), Shortcut("my signature", "LOOP my address"), Word("museli", "Muesli")
        };
        Assert.Equal("my signature and museli", await Dictate("my address", dictionary));
        Assert.Equal("LOOP my address Muesli", await Dictate("my signature museli", dictionary));
        // Joined to the words around it, the inserted text must not complete a trigger either.
        Assert.Equal("My signature", await Dictate("my sg",Shortcut("sg", "signature"), Shortcut("my signature", "no")));
    }

    [Fact]
    public async Task AnExactShortcutBeatsFuzzyAndEqualWords()
    {
        // "my signature" is a near miss of the word "my signatura", and "send my" could start one earlier.
        Assert.Equal("Send X", await Dictate("send my signature",
            Word("my signatura", ""), Word("sent my", "wrong"), Word("signature", "wrong"), Shortcut("my signature", "X")));
        Assert.Equal("X", await Dictate("my signature", Word("my signature", "wrong"), Shortcut("my signature", "X")));
        // A longer phrase that was itself said exactly is the more specific one.
        Assert.Equal("My Signature Dish", await Dictate("my signature dish", Word("My Signature Dish", ""), Shortcut("my signature", "X")));
        Assert.Equal("X fish", await Dictate("my signature fish", Word("My Signature Dish", ""), Shortcut("my signature", "X")));
    }

    [Fact]
    public async Task TheLongestTriggerWinsAndAPhraseBeatsAnotherShortcutsAlias()
    {
        Assert.Equal("LONG", await Dictate("my work signature", Shortcut("my work", "SHORT"), Shortcut("my work signature", "LONG")));
        Assert.Equal("own", await Dictate("sign off", Shortcut("bye", "alias", "sign off"), Shortcut("sign off", "own")));
    }

    [Fact]
    public async Task EmptyTextRemovesThePhraseAndSwitchedOffEntriesDoNothing()
    {
        Assert.Equal("So we go", await Dictate("So you know we go", Shortcut("you know", "")));
        Assert.Equal("", await Dictate("you know", Shortcut("you know", "")));
        Assert.Equal("My signature museli", await Dictate("my signature museli",
            MySignature with { IsEnabled = false }, Word("museli", "Muesli") with { IsEnabled = false }));
    }

    [Fact]
    public async Task WordAliasesAreExactAndWordsStayFuzzy()
    {
        var word = Word("Muesli", "", "new slee");
        Assert.Equal("Muesli, Muesli and new sleep", await Dictate("new slee, muesli and new sleep", word));
        Assert.Equal("GitHub", await Dictate("github", Word("GitHub", "")));
        Assert.Equal("Raheja", await Dictate("Rahejaa", Word("Raheja", "")));
        Assert.Equal("C#", await Dictate("see sharp", Word("C#", "", "see sharp")));
    }

    [Fact]
    public async Task PunctuatedTriggersMatchAsWritten()
    {
        Assert.Equal("X", await Dictate("C++", Shortcut("C++", "X")));
        Assert.Equal("C is fine", await Dictate("C is fine", Shortcut("C++", "X")));
        Assert.Equal("X", await Dictate("what’s my email", Shortcut("what's my email", "X")));
    }

    [Fact]
    public void SuggestionsNeverTouchShortcuts()
    {
        var settings = new MuesliSettings { EnableDictionaryCorrectionPrompts = true };
        IReadOnlyList<DictionaryEntryRecord> dictionary = [MySignature, Word("Muesli", "", "museli")];

        foreach (var phrase in new[] { "my signature", "My sig" })
        {
            var suggestion = new DictionarySuggestion(phrase, "Something", MySignature.Id);
            Assert.Null(DictionarySuggestionLedger.Add(settings, suggestion, dictionary).Prompt);
            Assert.Null(DictionarySuggestionLedger.Accept(settings, suggestion, dictionary).Dictionary);
        }
        Assert.Null(DictionarySuggestionLedger.Add(settings, new DictionarySuggestion("museli", "Muesli"), dictionary).Prompt);
        Assert.NotNull(DictionarySuggestionLedger.Add(settings, new DictionarySuggestion("Vatsan", "Vathsan"), dictionary).Prompt);

        // Editing inserted text is not a correction of speech, and no rule is found to have produced it.
        Assert.True(DictionarySuggestionLedger.IsShortcutOutput(dictionary, "regards", "thanks my signature"));
        Assert.False(DictionarySuggestionLedger.IsShortcutOutput(dictionary, "thanks", "thanks my signature"));
        Assert.False(DictionarySuggestionLedger.IsShortcutOutput(dictionary, "thanks", "thanks"));
        Assert.Null(DictionarySuggestionLedger.ProducingRule([Shortcut("my org", "Acme")], "Acme", "my org"));
    }

    [Fact]
    public void AcceptingASuggestionMovesAMishearingToItsOwnWord()
    {
        IReadOnlyList<DictionaryEntryRecord> dictionary = [Word("Muesli", "", "musty", "museli")];
        var changed = DictionarySuggestionLedger.Accept(new MuesliSettings(), new DictionarySuggestion("musty", "Rusty"), dictionary).Dictionary;
        Assert.NotNull(changed);
        Assert.Equal(["museli"], changed[0].Aliases);
        Assert.Equal(("musty", "Rusty", DictionaryEntryKind.Vocabulary), (changed[1].Phrase, changed[1].Replacement, changed[1].Kind));
    }

    private static TranscriptionPipelineService Pipeline() => new(new NativeTextCleanupService());

    private static Task<string> Dictate(string spoken, params DictionaryEntryRecord[] entries) =>
        Pipeline().PrepareDictationTextAsync(spoken, false, false, entries);

    private static DictionaryEntryRecord Shortcut(string phrase, string text, params string[] aliases) =>
        new() { Id = "s-" + phrase, Kind = DictionaryEntryKind.Shortcut, Phrase = phrase, Replacement = text, Aliases = aliases };

    private static DictionaryEntryRecord Word(string phrase, string replacement, params string[] aliases) =>
        new() { Id = "w-" + phrase, Phrase = phrase, Replacement = replacement, Aliases = aliases, MatchingThreshold = .85 };
}
