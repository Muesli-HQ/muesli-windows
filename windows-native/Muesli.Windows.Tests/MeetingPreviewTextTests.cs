using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingPreviewTextTests
{
    [Fact]
    public void Snippet_strips_markdown_like_macOS()
    {
        var notes = "## Meeting Summary\r\n- **Owner:** [Ana](https://x.test) ships `v2`\n- [x] Done\n```\ncode\n```\n---\n> quoted _note_";

        Assert.Equal("Owner: Ana ships v2 Done quoted note", MeetingPreviewText.Snippet(notes));
        Assert.Equal("Meeting Summary Owner: Ana ships v2 Done quoted note", MeetingPreviewText.PlainText(notes));
    }

    [Fact]
    public void Snippet_starts_with_the_notes_and_not_with_their_section_heading()
    {
        Assert.Equal("The team agreed on owners. Ship on Monday",
            MeetingPreviewText.Snippet("## Summary\nThe team agreed on owners.\n\n## Decisions\n- Ship on Monday"));
        Assert.Equal("Agenda", MeetingPreviewText.Snippet("# Agenda"));
        Assert.Equal("hashtag stays", MeetingPreviewText.Snippet("## Notes\n#hashtag stays"));
    }

    [Fact]
    public void A_transcript_preview_shows_the_names_given_to_the_speakers()
    {
        var meeting = new PersistedMeeting
        {
            Transcript = "[10:00:00] SPEAKER_00: Good morning.\n[10:00:04] SPEAKER_01: Hello.",
            SpeakerAliases = new() { ["SPEAKER_00"] = "Priya" }
        };

        Assert.Contains("Priya: Good morning.", MeetingPreviewText.For(meeting));
        Assert.DoesNotContain("SPEAKER_00", MeetingPreviewText.For(meeting));
        Assert.Contains("SPEAKER_01", MeetingPreviewText.For(meeting));
    }

    [Fact]
    public void Snippet_truncates_to_88_characters_and_reports_empty_notes()
    {
        Assert.Equal(new string('a', 85) + "...", MeetingPreviewText.Snippet(new string('a', 120)));
        Assert.Equal("No notes yet", MeetingPreviewText.Snippet("  \n## \n"));
    }
}
