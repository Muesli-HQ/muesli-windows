namespace Muesli.Windows.Services;

/// <summary>Builds notification requests from detection results and deterministic preview states.</summary>
public static class MeetingNotificationRequestFactory
{
    private const string FailedNotesHeading = "## Summary failed";
    private const string FailedNotesLead = "Muesli could not generate structured meeting notes.";
    private const string FailedNotesFallback = "The notes could not be written. Open the meeting to try again.";

    public static MeetingNotificationRequest EndSuggestion(string meetingId, bool sourceMissing = false,
        bool movedToAnotherMeeting = false, bool callEnded = false, TimeSpan? quietFor = null) => new(
        $"meeting-end:{meetingId}",
        sourceMissing ? MeetingNotificationKind.SignalLost : MeetingNotificationKind.EndingSuggested,
        sourceMissing || quietFor is not null ? "Still recording" : "All done?",
        movedToAnotherMeeting ? "You're in a different meeting now."
            : callEnded ? "Your call has ended." : sourceMissing ? "Meeting no longer detected."
            : quietFor is { } quiet ? $"It's been quiet for {(int)quiet.TotalMinutes} minutes." : "Recording is still on.",
        "Meeting", "\uE7BA", "#3380FF", "M", "Stop & save", null, DismissAfterSeconds: callEnded || quietFor is not null ? 30 : 15);

    public static MeetingNotificationRequest Completed(PersistedMeeting meeting)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        if (SummaryErrorIn(meeting.Summary) is { } error) return SummaryFailed(meeting.Id, error);
        var title = string.IsNullOrWhiteSpace(meeting.Title) ? "Meeting" : meeting.Title.Trim();
        return new(CompletedPromptId(meeting.Id), MeetingNotificationKind.MeetingCompleted,
            "Transcription complete", title, "Muesli", "", "#34C759", "", "View Notes", null);
    }

    private static MeetingNotificationRequest SummaryFailed(string meetingId, string error) => new(
        CompletedPromptId(meetingId), MeetingNotificationKind.SummaryFailed,
        "Summary failed", error, "Muesli", "\uE7BA", MeetingNotificationPolicy.ErrorTintHex, "", "View Notes", null);

    private static string CompletedPromptId(string meetingId) => $"meeting-completed:{meetingId}";

    private static string? SummaryErrorIn(string? summary)
    {
        if (summary is null || !summary.StartsWith(FailedNotesHeading, StringComparison.Ordinal)) return null;
        var paragraphs = summary.Replace("\r\n", "\n").Split("\n\n");
        var lead = Array.FindIndex(paragraphs, paragraph => paragraph.StartsWith(FailedNotesLead, StringComparison.Ordinal));
        if (lead < 0 || lead + 1 >= paragraphs.Length) return FailedNotesFallback;
        var detail = paragraphs[lead + 1].Trim();
        var end = detail.IndexOf(").", StringComparison.Ordinal);
        return end > 0 ? detail[..(end + 2)] : detail.Length > 0 ? detail : FailedNotesFallback;
    }

    /// <summary>
    /// An already-joined, detected meeting is transcribe-only: it never opens the meeting URL.
    /// </summary>
    public static MeetingNotificationRequest FromDetectedMeeting(DetectedMeeting meeting)
    {
        var badge = MeetingPlatformBadges.For(meeting.Platform);
        var subtitle = string.IsNullOrWhiteSpace(meeting.Title)
            ? badge.Platform
            : meeting.Title.StartsWith(badge.Platform, StringComparison.OrdinalIgnoreCase)
                ? meeting.Title
                : $"{badge.Platform} · {meeting.Title}";

        return new MeetingNotificationRequest(
            PromptId: meeting.Key,
            Kind: MeetingNotificationKind.ActiveDetected,
            Title: "Meeting detected",
            Subtitle: subtitle,
            Platform: badge.Platform,
            Glyph: badge.Glyph,
            AccentHex: badge.AccentHex,
            ShortLabel: badge.ShortLabel,
            ActionLabel: "Start Transcribing",
            MeetingUrl: null,
            DefaultAction: MeetingJoinDefaultActions.Fallback,
            DismissAfterSeconds: MeetingNotificationPolicy.ActiveAutoDismissSeconds,
            WindowHandle: meeting.WindowHandle);
    }

    /// <summary>
    /// Deterministic preview states for visual qualification. Preview requests never touch
    /// production data and never start capture.
    /// </summary>
    public static IReadOnlyList<MeetingNotificationRequest> Preview(string state)
    {
        var normalized = (state ?? "active").Trim().ToLowerInvariant();
        var active = new MeetingNotificationRequest(
            "preview:active", MeetingNotificationKind.ActiveDetected,
            "Meeting detected", "Google Meet · Product planning", "Google Meet",
            MeetingPlatformBadges.For("Google Meet").Glyph, MeetingPlatformBadges.For("Google Meet").AccentHex, "MEET",
            "Start Transcribing", null, MeetingJoinDefaultActions.Fallback,
            MeetingNotificationPolicy.ActiveAutoDismissSeconds);
        var zoom = new MeetingNotificationRequest(
            "preview:zoom", MeetingNotificationKind.ActiveDetected,
            "Meeting detected", "Zoom · Weekly sync", "Zoom",
            MeetingPlatformBadges.For("Zoom").Glyph, MeetingPlatformBadges.For("Zoom").AccentHex, "ZM",
            "Start Transcribing", null, MeetingJoinDefaultActions.Fallback,
            MeetingNotificationPolicy.ActiveAutoDismissSeconds);
        var longTitle = new MeetingNotificationRequest(
            "preview:long-title", MeetingNotificationKind.ActiveDetected,
            "Meeting detected",
            "Google Meet · Quarterly roadmap review with the platform and infrastructure teams",
            "Google Meet", MeetingPlatformBadges.For("Google Meet").Glyph,
            MeetingPlatformBadges.For("Google Meet").AccentHex, "MEET",
            "Start Transcribing", null, MeetingJoinDefaultActions.Fallback,
            MeetingNotificationPolicy.ActiveAutoDismissSeconds);
        var fallback = new MeetingNotificationRequest(
            "preview:no-platform", MeetingNotificationKind.ActiveDetected,
            "Meeting detected", "Meeting", "Meeting",
            MeetingPlatformBadges.For(null).Glyph, MeetingPlatformBadges.For(null).AccentHex, "MTG",
            "Start Transcribing", null, MeetingJoinDefaultActions.Fallback,
            MeetingNotificationPolicy.ActiveAutoDismissSeconds);
        var scheduled = new MeetingNotificationRequest(
            "preview:scheduled", MeetingNotificationKind.ScheduledUpcoming,
            "Upcoming meeting", "Design review · starts in 2 min", "Microsoft Teams",
            MeetingPlatformBadges.For("Microsoft Teams").Glyph, MeetingPlatformBadges.For("Microsoft Teams").AccentHex, "TEAMS",
            "Join & Transcribe", "https://teams.microsoft.com/l/meetup-join/preview",
            MeetingJoinDefaultActions.Fallback, MeetingNotificationPolicy.ScheduledStartingNowSeconds);

        return normalized switch
        {
            "ending" => new[] { EndSuggestion("preview") },
            "silence" => new[] { EndSuggestion("preview", quietFor: MeetingEndSuggestionTracker.SilenceNoticeAfter) },
            "call-ended" => new[] { EndSuggestion("preview", sourceMissing: true, callEnded: true) },
            "signal-lost" => new[] { EndSuggestion("preview", sourceMissing: true) },
            "summary-failed" or "error" => new[] { SummaryFailed("preview", "OpenAI summary failed (request timed out).") },
            "zoom" => new[] { zoom },
            "long-title" => new[] { longTitle },
            "no-platform" or "fallback" => new[] { fallback },
            "scheduled" or "split" => new[] { scheduled },
            _ => new[] { active }
        };
    }
}
