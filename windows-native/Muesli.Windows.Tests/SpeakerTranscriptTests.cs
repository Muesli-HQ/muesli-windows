using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class SpeakerTranscriptTests
{
    private static readonly Dictionary<string, string> Aliases = new() { ["SPEAKER_00"] = "Alex", ["SPEAKER_01"] = "Jordan" };

    [Theory]
    [InlineData("[00:00:04] You: Good morning", "You", "00:00:04", "Good morning")]
    [InlineData("[09:12] Speaker 2: Hi", "Speaker 2", "09:12", "Hi")]
    [InlineData("[00:00:04] SPEAKER_00: Hi: there", "SPEAKER_00", "00:00:04", "Hi: there")]
    [InlineData("Others: Second", "Others", null, "Second")]
    [InlineData("Ana de la Cruz: Hola", "Ana de la Cruz", null, "Hola")]
    [InlineData("[00:01] priya: hello", "priya", "00:01", "hello")]
    [InlineData("[You] We shipped", "You", null, "We shipped")]
    [InlineData("[System audio] Nice work", "System audio", null, "Nice work")]
    public void SpeakerLinesAreSplitIntoLabelTimestampAndSpeech(string line, string label, string? timestamp, string body)
    {
        var parsed = SpeakerTranscript.ParseLine(line);
        Assert.NotNull(parsed);
        Assert.Equal((label, timestamp, body), (parsed.Label, parsed.Timestamp, parsed.Body));
        Assert.Equal(line, parsed.Prefix + parsed.Label + parsed.Suffix);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("Note: ask about the certificate")]
    [InlineData("we met at 3:30 today")]
    [InlineData("the plan is this: ship it")]
    [InlineData("[Laughter] That was good")]
    [InlineData("  Alice: indented quote")]
    public void SpokenTextIsNotMistakenForASpeaker(string line) => Assert.Null(SpeakerTranscript.ParseLine(line));

    [Fact]
    public void RenamingTouchesOnlyTheSpeakerLabelAndKeepsLineEndings()
    {
        var transcript = "[00:01] Speaker 1: Others agree with Speaker 1\r\n[00:02] Speaker 10: no\n[00:03] Others: yes";
        var renamed = SpeakerAliasService.Apply(transcript, new Dictionary<string, string> { ["Speaker 1"] = "Priya", ["Others"] = "Sam" });
        Assert.Equal("[00:01] Priya: Others agree with Speaker 1\r\n[00:02] Speaker 10: no\n[00:03] Sam: yes", renamed);
    }

    [Fact]
    public void ChainedRenamesDoNotCascade()
    {
        var swapped = SpeakerAliasService.Apply("Speaker 1: a\nSpeaker 2: b",
            new Dictionary<string, string> { ["Speaker 1"] = "Speaker 2", ["Speaker 2"] = "Speaker 1" });
        Assert.Equal("Speaker 2: a\nSpeaker 1: b", swapped);
    }

    [Fact]
    public void EditingTheRenamedTranscriptKeepsTheStoredLabelsSoARenameCanStillBeReverted()
    {
        const string original = "[00:01] SPEAKER_00: Hello\n[00:02] SPEAKER_01: Hi";
        var shown = SpeakerAliasService.Apply(original, Aliases);
        Assert.Equal("[00:01] Alex: Hello\n[00:02] Jordan: Hi", shown);
        Assert.Equal(original, SpeakerAliasService.Restore(shown, original, Aliases));
        Assert.Equal(
            "[00:01] SPEAKER_00: Hello everyone\n[00:02] SPEAKER_01: Hi\nSPEAKER_00: One more",
            SpeakerAliasService.Restore("[00:01] Alex: Hello everyone\n[00:02] Jordan: Hi\nAlex: One more", original, Aliases));
    }

    [Fact]
    public void TwoSpeakersWithTheSameNameKeepTheirOwnUneditedLines()
    {
        var same = new Dictionary<string, string> { ["Speaker 1"] = "Alex", ["Speaker 2"] = "Alex" };
        const string original = "[00:01] Speaker 1: one\n[00:02] Speaker 2: two";
        Assert.Equal(original + "\nNew line", SpeakerAliasService.Restore("[00:01] Alex: one\n[00:02] Alex: two\nNew line", original, same));
    }

    [Fact]
    public void SavedTurnsShowTheAliasAndRememberTheStoredLabel()
    {
        var turns = TranscriptChatMessage.Parse("[00:04] SPEAKER_00: Morning\r\n\r\n[00:09] You: Hi\nhttps://example.com\n[00:12] just text", Aliases);
        Assert.Equal(["Alex", "You", null, null], turns.Select(turn => turn.Speaker));
        Assert.Equal(["SPEAKER_00", "You", null, null], turns.Select(turn => turn.SourceSpeaker));
        Assert.Equal(["Morning", "Hi", "https://example.com", "just text"], turns.Select(turn => turn.Text));
        Assert.Equal(["00:04", "00:09", null, "00:12"], turns.Select(turn => turn.Timestamp));
        Assert.Equal([false, true, false, false], turns.Select(turn => turn.IsYou));
    }

    [Fact]
    public void AliasesReplaceNumberedLabelsInNotesButNeverPlainWords()
    {
        var aliases = new Dictionary<string, string> { ["Speaker 1"] = "Priya", ["Others"] = "Sam" };
        Assert.Equal("Priya and Speaker 12 agreed. Others left.",
            SpeakerAliasService.ApplyToNotes("Speaker 1 and Speaker 12 agreed. Others left.", aliases));
    }

    [Fact]
    public void ExportedTranscriptsRenameWholeLabelsOnly()
    {
        var meeting = new MeetingItem("m", "Sync", new DateTime(2026, 1, 5), "Speaker 1: a\nSpeaker 10: b", "", "", "p", 1000, null, 4, null);
        var markdown = MeetingExportFormatter.BuildMarkdown(meeting, MeetingExportMode.Transcript, new() { ["Speaker 1"] = "Priya" });
        Assert.Contains("Priya: a\nSpeaker 10: b", markdown, StringComparison.Ordinal);
    }
}
