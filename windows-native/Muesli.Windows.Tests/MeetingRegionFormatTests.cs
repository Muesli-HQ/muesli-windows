using System.Globalization;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingRegionFormatTests
{
    private static readonly DateTime Start = new(2026, 12, 24, 10, 15, 35);

    [Theory]
    [InlineData("da-DK")]
    [InlineData("fi-FI")]
    [InlineData("id-ID")]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    public void TranscriptTimesAndDatesAreTheSameInEveryRegion(string region) => InRegion(region, () =>
    {
        var transcript = TranscriptFormatter.Merge(
            [new("1", "", 0, 1000, "Hi")], [new("2", "", 3000, 4000, "Hello")], [new("speaker_0", 3000, 4000)], Start);

        Assert.Equal("[10:15:35] You: Hi\n[10:15:38] Speaker 1: Hello", transcript);
        Assert.Equal(["You", "Speaker 1"], SpeakerTranscript.Labels(transcript));
        Assert.Contains("2026-12-24 10:15", MeetingExportFormatter.BuildMarkdown(
            new MeetingItem("m", "T", Start, transcript, "", "", "", 1000, null), MeetingExportMode.Notes), StringComparison.Ordinal);
    });

    [Fact]
    public void ATranscriptSavedWithDotsHasItsSpeakersBack()
    {
        const string saved = "[10.15.35] You: Hi\n[10.15.38] Speaker 1: Hello";

        Assert.Equal(["You", "Speaker 1"], SpeakerTranscript.Labels(saved));
        Assert.Equal(
            "[10.15.35] You: Hi\n[10.15.38] Anna: Hello",
            SpeakerTranscript.Relabel(saved, new Dictionary<string, string> { ["Speaker 1"] = "Anna" }));
        Assert.Equal(
            "[10:15:38] Speaker 1: Hello",
            SpeakerLabelContinuity.KeepLabels("[10:15:38] Speaker 2: Hello", saved));
    }

    private static void InRegion(string region, Action check)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(region);
        try { check(); }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
