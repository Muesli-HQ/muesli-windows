using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingCopyDocumentTests
{
    private static MeetingItem Meeting(string summary) => new(
        Id: "copy",
        Title: "Release sync",
        CreatedAt: new DateTime(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc),
        Transcript: "[09:00:00] You: the secret launch date",
        Summary: summary,
        SourcePath: "",
        ModelProfile: "test",
        DurationMs: 1000,
        FolderId: null,
        HealthWarnings: [],
        SessionState: MeetingSessionState.Completed,
        ManualNotes: "Owner: Priya");

    [Theory]
    [InlineData(MeetingNotesSection.Summary, "Decisions", "Owner: Priya")]
    [InlineData(MeetingNotesSection.Personal, "Owner: Priya", "Decisions")]
    public void SplitTabsCopyAndExportOnlyTheVisibleSection(MeetingNotesSection section, string shown, string hidden)
    {
        var meeting = Meeting("## Decisions");
        var copy = MeetingExportFormatter.BuildVisibleDocument(meeting, MeetingExportMode.Notes, section: section);
        var export = MeetingExportFormatter.BuildMarkdown(meeting, MeetingExportMode.Notes, section: section);
        Assert.Equal(copy, export);
        Assert.Contains(shown, copy);
        Assert.DoesNotContain(hidden, copy);
        Assert.DoesNotContain("secret launch date", copy);

        var full = MeetingExportFormatter.BuildMarkdown(meeting, MeetingExportMode.FullMeeting, section: section);
        Assert.Contains(shown, full);
        Assert.Contains(hidden, full);
        Assert.Contains("secret launch date", full);
    }

    [Theory]
    [InlineData(MeetingNotesSection.Summary)]
    [InlineData(MeetingNotesSection.Personal)]
    public void EmptyEditsNeverFallBackToAnotherTab(MeetingNotesSection section)
    {
        var meeting = section == MeetingNotesSection.Summary ? Meeting("") : Meeting("Decisions") with { ManualNotes = "" };
        var export = MeetingExportFormatter.BuildMarkdown(meeting, MeetingExportMode.Notes, section: section);
        Assert.DoesNotContain("Owner: Priya", export);
        Assert.DoesNotContain("Decisions", export);
        Assert.DoesNotContain("secret launch date", export);
        Assert.Equal(export, MeetingExportFormatter.BuildVisibleDocument(meeting, MeetingExportMode.Notes, section: section));
    }

    [Fact]
    public void CopyingNotesWithoutGeneratedNotesTakesOnlyMyNotes()
    {
        var copied = MeetingExportFormatter.BuildVisibleDocument(Meeting(""), MeetingExportMode.Notes);

        Assert.Contains("Owner: Priya", copied);
        Assert.DoesNotContain("secret launch date", copied);
        Assert.DoesNotContain("Raw Transcript", copied);
    }

    [Fact]
    public void ExportingNotesWithoutGeneratedNotesStillIncludesTheTranscriptLikeMacOS()
    {
        var exported = MeetingExportFormatter.BuildMarkdown(Meeting(""), MeetingExportMode.Notes);

        Assert.Contains("secret launch date", exported);
    }

    [Fact]
    public void CopyingNotesWithGeneratedNotesTakesThemAndMyNotes()
    {
        var copied = MeetingExportFormatter.BuildVisibleDocument(Meeting("## Decisions\n- Ship"), MeetingExportMode.Notes);

        Assert.Contains("## Decisions", copied);
        Assert.Contains("Owner: Priya", copied);
        Assert.DoesNotContain("secret launch date", copied);
    }
}
