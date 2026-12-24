namespace Muesli.Windows.Services;

public sealed record MeetingCompletionNotice(string MeetingId, string Title, string? SummaryError)
{
    private const string FailedNotesHeading = "## Summary failed";
    private const string FailedNotesLead = "Muesli could not generate structured meeting notes.";
    private const string FallbackError = "The notes could not be written. Open the meeting to try again.";

    public static MeetingCompletionNotice? From(PersistedMeeting? meeting)
    {
        if (meeting is null || meeting.SessionState != MeetingSessionState.Completed) return null;
        if (string.IsNullOrWhiteSpace(meeting.Transcript)) return null;
        var title = string.IsNullOrWhiteSpace(meeting.Title) ? "Meeting" : meeting.Title.Trim();
        return new MeetingCompletionNotice(meeting.Id, title, SummaryErrorIn(meeting.Summary));
    }

    public MeetingNotificationRequest ToRequest() => new(
        $"meeting-complete:{MeetingId}",
        SummaryError is null ? MeetingNotificationKind.MeetingCompleted : MeetingNotificationKind.SummaryFailed,
        SummaryError is null ? "Transcription complete" : "Summary failed",
        SummaryError ?? Title,
        "Meeting",
        SummaryError is null ? "" : "\uE7BA",
        MeetingNotificationPolicy.ErrorTintHex,
        "",
        "View Notes",
        null);

    private static string? SummaryErrorIn(string? summary)
    {
        if (summary is null || !summary.StartsWith(FailedNotesHeading, StringComparison.Ordinal)) return null;
        var paragraphs = summary.Replace("\r\n", "\n").Split("\n\n");
        var lead = Array.FindIndex(paragraphs, paragraph => paragraph.StartsWith(FailedNotesLead, StringComparison.Ordinal));
        if (lead < 0 || lead + 1 >= paragraphs.Length) return FallbackError;
        var detail = paragraphs[lead + 1].Trim();
        var end = detail.IndexOf(").", StringComparison.Ordinal);
        return end > 0 ? detail[..(end + 2)] : detail.Length > 0 ? detail : FallbackError;
    }
}
