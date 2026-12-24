using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class CustomWordMatcherTests
{
    [Theory]
    [InlineData("I love museli", "I love muesli")]
    [InlineData("I love museli!", "I love muesli!")]
    [InlineData("", "")]
    public void ReplacesAMishearingAndKeepsPunctuation(string text, string expected) =>
        Assert.Equal(expected, Apply(text, Word("museli", "muesli")));

    [Fact]
    public void LeavesTextAloneWithoutAMatchOrWithoutWords()
    {
        Assert.Equal("hello world", Apply("hello world", Word("muesli", "Muesli")));
        Assert.Equal("hello", Apply("hello"));
        Assert.Equal("hello Pranav", Apply("hello pranav", Word("Pranav", "Pranav")));
    }

    [Theory]
    [InlineData("kubernetes", "Kubernetes", 0.85, "deploy to kubernete", "deploy to Kubernetes")]
    [InlineData("muesli", null, 0.85, "I love museli", "I love muesli")]
    [InlineData("Caivex", "Caivex", 0.70, "talk to Kvex tomorrow", "talk to Caivex tomorrow")]
    [InlineData("Caivex", "Caivex", 0.92, "talk to Kvex tomorrow", "talk to Kvex tomorrow")]
    [InlineData("open telemetry", "OpenTelemetry", 0.85, "ship open telemetry traces", "ship OpenTelemetry traces")]
    [InlineData("open telemetry", "Open Telemetry", 0.85, "ship open telemtry traces", "ship Open Telemetry traces")]
    [InlineData("open telemetry", "OpenTelemetry", 0.85, "try open telemetry, please", "try OpenTelemetry, please")]
    [InlineData("open telemetry", "OpenTelemetry", 0.85, "try open, telemetry now", "try open, telemetry now")]
    [InlineData("new york city", null, 0.85, "book new york", "book new york")]
    [InlineData("new york city", null, 0.85, "book new york flights", "book new york flights")]
    [InlineData("new york city", "NYC", 0.85, "book new york city flights", "book NYC flights")]
    public void MatchesWholeWordsAndPhrasesWithinTheThreshold(
        string word, string? replacement, double threshold, string text, string expected) =>
        Assert.Equal(expected, Apply(text, Word(word, replacement, threshold)));

    [Theory]
    [InlineData(".NET", "the net income of a .net team", "the net income of a .NET team")]
    [InlineData("mues  lee", "I love mues lee", "I love Muesli")]
    public void PunctuationIsNeverInventedAndDoubledSpacesInAPhraseAreIgnored(string word, string text, string expected) =>
        Assert.Equal(expected, Apply(text, Word(word, word == ".NET" ? null : "Muesli")));

    [Fact]
    public void TheLongestPhraseWins() =>
        Assert.Equal(
            "OpenTelemetry helps Open systems",
            Apply("open telemetry helps open systems", Word("open", "Open"), Word("open telemetry", "OpenTelemetry")));

    [Theory]
    [InlineData("Caivex", null, 0.85, "open Caivex's settings", "open Caivex's settings")]
    [InlineData("Caivex", "Caivex", 0.70, "ask Kvex's team", "ask Caivex's team")]
    [InlineData("Caivex", null, 0.85, "open Caivex\u2019s settings", "open Caivex\u2019s settings")]
    [InlineData("open telemetry", "OpenTelemetry", 0.85, "check open telemetry's exporter", "check OpenTelemetry's exporter")]
    [InlineData("McDonald's", null, 0.85, "lunch at mcdonald's today", "lunch at McDonald's today")]
    [InlineData("mcdonald", "McDonald's", 0.85, "lunch at mcdonald's", "lunch at McDonald's")]
    public void PossessivesSurviveACorrection(
        string word, string? replacement, double threshold, string text, string expected) =>
        Assert.Equal(expected, Apply(text, Word(word, replacement, threshold)));

    [Theory]
    [InlineData("Northcap", "head north after lunch")]
    [InlineData("Yonesh", "Yes. Send it over.")]
    public void AMuchShorterWordIsNotRewritten(string word, string text) =>
        Assert.Equal(text, Apply(text, Word(word)));

    [Theory]
    [InlineData(0.70)]
    [InlineData(0.85)]
    public void ASharedPrefixDoesNotExpandAnOrdinaryWord(double threshold)
    {
        const string text = "type, typed, and types: the function returns two types";
        Assert.Equal(text, Apply(text, Word("TypeScript", threshold: threshold)));
    }

    [Fact]
    public void WholeWordCoverageAppliesToEveryWordOfAPhrase()
    {
        var phrase = Word("typescript compiler");
        Assert.Equal("typescript compiler", Apply("typscrpt compiler", phrase));
        Assert.Equal("types compiler", Apply("types compiler", phrase));
    }

    [Theory]
    [InlineData("XYWidget", "XY Widget", "order the XY Widget now", "order the XY Widget now")]
    [InlineData("XYWidget", "XY Widget", "order the XY Widgett now", "order the XY Widget now")]
    [InlineData("XYWidget", "XY Widget", "order the xywidget now", "order the XY Widget now")]
    [InlineData("xy", "XY Widget", "order the XY Widget now", "order the XY Widget now")]
    [InlineData("xy", "XY Widget", "xy xy", "XY Widget XY Widget")]
    [InlineData("nyc", "New York", "I bought something new. nyc is next.", "I bought something new. New York is next.")]
    [InlineData("York", "New York City", "visit New York City soon", "visit New York City soon")]
    [InlineData("lol", "ha ha", "lol lol", "ha ha ha ha")]
    [InlineData("nyc", "New York", "nyc's York", "New York's York")]
    [InlineData("nyc", "New, York", "New nyc", "New New, York")]
    public void AnExpansionReusesOnlyWordsAlreadyBesideIt(string word, string replacement, string text, string expected) =>
        Assert.Equal(expected, Apply(text, Word(word, replacement)));

    [Fact]
    public void AnExpansionReusesNeighboursByTheirFinalSpelling()
    {
        var nyc = Word("nyc", "New York");
        Assert.Equal("New York Yorkshire", Apply("nyc York", nyc, Word("York", "Yorkshire")));
        Assert.Equal("New York", Apply("nyc york", nyc, Word("York")));
        DictionaryEntryRecord[] widget = [Word("XY", "XY"), Word("Widget", "XY Widget")];
        Assert.Equal("XY Widget", Apply("XY Widget", widget));
        Assert.Equal("XY Widget", Apply("xy widget", widget));
    }

    [Fact]
    public void ALongRunOfASelfExpandingWordStaysLinear() =>
        Assert.Equal(
            string.Join(' ', Enumerable.Repeat("ha", 10_000)),
            Apply(string.Join(' ', Enumerable.Repeat("ha", 5_000)), Shortcut("ha", "ha ha")));

    [Fact]
    public void AnExplicitPossessiveEntryWinsOverItsBaseWord() =>
        Assert.Equal("Alex's team update", Apply("Alex's update", Word("Alex", "Alexander"), Word("Alex's", "Alex's team")));

    [Theory]
    [InlineData("New nyc", "New York City")]
    [InlineData("nyc City", "New York City")]
    [InlineData("New nyc City", "New York City")]
    [InlineData("New York nyc", "New York City")]
    [InlineData("nyc York City", "New York City")]
    [InlineData("New. nyc City!", "New. New York City!")]
    public void APartlySpokenExpansionIsCompletedOnce(string text, string expected) =>
        Assert.Equal(expected, Apply(text, Word("New York City", aliases: "nyc")));

    [Fact]
    public void AShortcutAlwaysInsertsItsWholeText() =>
        Assert.Equal("New New York City", Apply("New nyc", Shortcut("nyc", "New York City")));

    [Fact]
    public void NeighbouringCorrectionsUseTheirActualOutput()
    {
        Assert.Equal("NYC City", Apply("new york city", Word("NYC", aliases: "new york"), Word("NYC City", aliases: "city")));
        Assert.Equal("York York City", Apply("alias York City", Word("York York", aliases: "alias"), Word("York City", aliases: "York")));
        Assert.Equal("New New ( York )", Apply("New nyc", Word("New ( York )", aliases: "nyc")));
    }

    [Theory]
    [InlineData("nyc york!", "New York!")]
    [InlineData("(new nyc)", "(New York)")]
    [InlineData("nyc. York", "New York. York")]
    [InlineData("nyc\nYork", "New York\nYork")]
    [InlineData("nyc z", "New York York")]
    public void ReuseRespectsLayoutAndNeighbourRewrites(string text, string expected) =>
        Assert.Equal(expected, Apply(text, Word("New York", aliases: "nyc"), Shortcut("z", "York")));

    [Fact]
    public void ShortcutTriggersStayLiteral() =>
        Assert.Equal(
            "me@example.org, my emails, my email\u2019s, my address's, New York York, nyc's",
            Apply(
                "my email, my emails, my email\u2019s, my address's, nyc York, nyc's",
                Shortcut("my email", "me@example.org", "my address"),
                Shortcut("nyc", "New York")));

    [Fact]
    public void WordsCorrectCloseSpellingsAndListedMishearings()
    {
        var word = Word("TypeScript", aliases: ["type script", "tea ess"]);
        Assert.Equal(
            "TypeScript, TypeScript, TypeScript, TypeScript, and types",
            Apply("typscrpt, typescript, TYPE SCRIPT, tea ess, and types", word));
        Assert.Equal("type, script and tea less", Apply("type, script and tea less", word));
        Assert.Equal(
            "TypeScript, TypeScript, and two types",
            Apply("typscrpt, type script, and two types", Word("TypeScript"), Word("type script", "TypeScript")));
    }

    [Fact]
    public void ASmallVocabularyLeavesSimilarOrdinaryWordsAlone() =>
        Assert.Equal(
            "muesli, music, muslin, mussel, my emails, and person@example.org",
            Apply("Musli, music, muslin, mussel, my emails, and my email", Word("muesli"), Shortcut("my email", "person@example.org")));

    [Fact]
    public void PunctuationInsideAShortcutBelongsToItsTrigger() =>
        Assert.Equal("ready set; go!", Apply("ready set; ready, set!", Shortcut("ready, set", "go")));

    [Fact]
    public void AFormattedSpellingIsAppliedOnce()
    {
        const string formatted = "  Best regards\n";
        var word = Word("signature", formatted);
        const string paragraph = "Intro.\n" + formatted + "Footer.";
        Assert.Equal(formatted, Apply("signature", word));
        Assert.Equal(formatted, Apply("Best regards", word));
        Assert.Equal(paragraph, Apply(paragraph, word));
        Assert.Equal(formatted, Apply(formatted, word));
    }

    [Fact]
    public void ParagraphBreaksAndTabsAroundAMatchArePreserved() =>
        Assert.Equal(
            "\tUse user@example.org.\n\nThanks!\r\nTypeScript\tuser@example.org\nmy\nemail",
            Apply(
                "\tUse my email.\n\nThanks!\r\ntype script\tmy email\nmy\nemail",
                Shortcut("my email", "user@example.org"),
                Word("TypeScript", aliases: "type script")));

    [Fact]
    public void AnExplicitShortcutBeatsAnIdenticalMishearing() =>
        Assert.Equal(
            "use person@example.org.",
            Apply("use my email.", Word("Mail", aliases: "my email"), Shortcut("my email", "person@example.org")));

    [Fact]
    public void APreferredWordBeatsAnAlternateShortcutPhrase()
    {
        var word = Word("Mail");
        var shortcut = Shortcut("my email", "person@example.org", "mail", "email address");
        const string expected = "Mail, person@example.org, person@example.org.";
        Assert.Equal(expected, Apply("mail, my email, email address.", word, shortcut));
        Assert.Equal(expected, Apply("mail, my email, email address.", shortcut, word));
    }

    [Theory]
    [InlineData("delete", "")]
    [InlineData("delete's", "delete's")]
    [InlineData("delete\u2019s", "delete\u2019s")]
    public void AnEmptyShortcutRemovesOnlyItsLiteralTrigger(string text, string expected) =>
        Assert.Equal(expected, Apply(text, Shortcut("delete", "")));

    [Fact]
    public void ATurnedOffEntryDoesNothing() =>
        Assert.Equal("my email", Apply("my email", Shortcut("my email", "me@example.org") with { IsEnabled = false }));

    [Fact]
    public void ALongDictationWithALargeVocabularyStaysQuick()
    {
        var words = Enumerable.Range(0, 500).Select(index => Word($"Productname{index}", aliases: $"product name {index}")).ToArray();
        var text = string.Join(' ', Enumerable.Range(0, 5_000).Select(index => index % 50 == 0 ? "product name 7" : $"ordinary{index % 97}"));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var corrected = Apply(text, words);
        Assert.Contains("Productname7", corrected, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"Took {started.Elapsed}.");
    }

    private static string Apply(string text, params DictionaryEntryRecord[] words) =>
        DictionaryCorrectionService.Apply(text, words);

    internal static DictionaryEntryRecord Word(
        string word, string? replacement = null, double threshold = DictionaryEntryRecord.DefaultMatchingThreshold, params string[] aliases) => new()
    {
        Id = DictionaryExchangeService.NewId(),
        Phrase = word,
        Replacement = replacement ?? "",
        MatchingThreshold = threshold,
        Aliases = aliases
    };

    internal static DictionaryEntryRecord Shortcut(string trigger, string expansion, params string[] aliases) => new()
    {
        Id = DictionaryExchangeService.NewId(),
        Phrase = trigger,
        Replacement = expansion,
        Kind = DictionaryEntryKind.Shortcut,
        Aliases = aliases
    };
}
