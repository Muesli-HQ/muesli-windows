using System.Text.RegularExpressions;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingLiveExperienceTests
{
    private const string MeetingId = "meeting";

    [Theory]
    [InlineData(false, false, true, true, false, MeetingRecordingPhase.Preparing)]
    [InlineData(true, false, false, false, false, MeetingRecordingPhase.Recording)]
    [InlineData(true, false, true, false, false, MeetingRecordingPhase.Recording)]
    [InlineData(false, true, false, false, false, MeetingRecordingPhase.Paused)]
    [InlineData(false, true, false, false, true, MeetingRecordingPhase.NeedsAttention)]
    [InlineData(false, false, true, false, false, MeetingRecordingPhase.Processing)]
    [InlineData(false, false, true, false, true, MeetingRecordingPhase.Processing)]
    [InlineData(false, false, false, false, false, MeetingRecordingPhase.Idle)]
    public void PhaseFollowsTheRuntime(bool recording, bool paused, bool busy, bool starting, bool failed, MeetingRecordingPhase expected) =>
        Assert.Equal(expected, MeetingRecordingPhases.Next(MeetingRecordingPhase.Idle, new MeetingRuntimeFlags(recording, paused, busy, starting, failed)));

    [Fact]
    public void ResumingKeepsThePausedControlsInsteadOfFlashingPreparing()
    {
        var resuming = new MeetingRuntimeFlags(false, false, true, true, false);
        Assert.Equal(MeetingRecordingPhase.Paused, MeetingRecordingPhases.Next(MeetingRecordingPhase.Paused, resuming));
        Assert.Equal(MeetingRecordingPhase.NeedsAttention, MeetingRecordingPhases.Next(MeetingRecordingPhase.NeedsAttention, resuming));
    }

    [Fact]
    public void EveryActivePhaseDisclosesWhatIsHappeningToTheAudio()
    {
        foreach (var phase in Enum.GetValues<MeetingRecordingPhase>().Where(phase => phase != MeetingRecordingPhase.Idle))
        {
            Assert.False(string.IsNullOrWhiteSpace(MeetingRecordingPhases.Disclosure(phase, "Recording your microphone.")));
            Assert.False(string.IsNullOrWhiteSpace(MeetingRecordingPhases.StatusLabel(phase)));
            Assert.False(string.IsNullOrWhiteSpace(MeetingRecordingPhases.AccessibleStatus(phase)));
        }
        Assert.Equal("Recording your microphone.", MeetingRecordingPhases.Disclosure(MeetingRecordingPhase.Recording, "Recording your microphone."));
        Assert.Equal("Transcribing", MeetingRecordingPhases.StatusLabel(MeetingRecordingPhase.Processing, "Transcribing"));
        Assert.Equal("Processing", MeetingRecordingPhases.StatusLabel(MeetingRecordingPhase.Processing, ""));
    }

    [Fact]
    public void ReadingHistoryHoldsTheTranscriptUntilTheReaderReturns()
    {
        var follow = new LiveTranscriptFollowState();
        Assert.True(follow.ReceiveUpdate());
        Assert.False(follow.UpdateDistanceFromLatest(LiveTranscriptFollowState.FollowTolerance + 1));
        Assert.False(follow.ReceiveUpdate());
        Assert.True(follow.HasPendingUpdates);
        Assert.True(follow.UpdateDistanceFromLatest(LiveTranscriptFollowState.FollowTolerance));
        Assert.False(follow.HasPendingUpdates);
        Assert.False(follow.UpdateDistanceFromLatest(0));

        follow.UpdateDistanceFromLatest(500);
        follow.ReceiveUpdate();
        follow.ShowLatest();
        Assert.True(follow.IsFollowing);
        Assert.False(follow.HasPendingUpdates);
    }

    [Theory]
    [InlineData("Recording paused. Capture will resume when you choose Resume.")]
    [InlineData("Recording resumed after a Windows power interruption.")]
    [InlineData("Speech detection is unavailable. Live captions will use timed audio chunks.")]
    public void HousekeepingMessagesAreNotAudioWarnings(string message) =>
        Assert.Null(new MeetingAudioWarningTracker().Observe(MeetingId, Capture([message]), null));

    [Fact]
    public void HealthMonitorWarningsReachTheReader()
    {
        foreach (var (peer, silent, expected) in new[]
                 {
                     (MeetingAudioChannel.Microphone, MeetingAudioChannel.System, "system-silent"),
                     (MeetingAudioChannel.System, MeetingAudioChannel.Microphone, "microphone-silent")
                 })
        {
            var start = DateTimeOffset.UnixEpoch;
            var monitor = new MeetingAudioHealthMonitor(start);
            var snapshot = monitor.Evaluate(start);
            for (var second = 0; second <= 60; second++)
            {
                monitor.Note(new MeetingAudioMetrics(silent, start.AddSeconds(second), 160, 0, 0, 0));
                snapshot = monitor.Note(new MeetingAudioMetrics(peer, start.AddSeconds(second), 160, 0.2, 0.3f, 0));
            }
            var warning = new MeetingAudioWarningTracker().Observe(MeetingId, Capture(snapshot.Warnings), null);
            Assert.Equal(expected, warning?.Id);
            Assert.True(warning!.CanReconnect);
        }
    }

    [Fact]
    public void EveryRecognizedWarningIsStillWrittenByTheCaptureCode()
    {
        var sources = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.Core", "Services", "MeetingAudioHealthMonitor.cs"))
            + File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.Platform", "Services", "MeetingCaptureSession.cs"));
        foreach (var (prefix, _) in MeetingAudioWarningTracker.Known) Assert.Contains($"\"{prefix}", sources, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryLiveHealthWarningReachesTheReader()
    {
        var monitor = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.Core", "Services", "MeetingAudioHealthMonitor.cs"));
        var messages = Regex.Matches(monitor, "=>\\s*\"([^\"]+)\"").Select(match => match.Groups[1].Value)
            .Append(MeetingCaptureSession.MicrophoneMutedWarning)
            .Append(MeetingCaptureSession.DriveFullWarning)
            .Append(MeetingDiskSpace.LowSpaceWarning(100L << 20)!)
            .ToArray();
        Assert.True(messages.Length >= 9);
        foreach (var message in messages) Assert.NotNull(new MeetingAudioWarningTracker().Observe(MeetingId, Capture([message]), null));
    }

    [Fact]
    public void LosingSavedAudioOutranksEveryOtherWarning()
    {
        var capture = Capture(["Microphone is muted in Windows", MeetingCaptureSession.DriveFullWarning], system: false);
        var warning = new MeetingAudioWarningTracker().Observe(MeetingId, capture, null);
        Assert.Equal("drive-full", warning?.Id);
        Assert.False(warning!.CanReconnect);
    }

    [Fact]
    public void AWarningClosesWhenThatSideIsHeardAgain()
    {
        var tracker = new MeetingAudioWarningTracker();
        var capture = Capture(["System audio has been silent since the recording started; remote speakers may be missing."]);
        Assert.Equal("system-silent", tracker.Observe(MeetingId, capture, Live(others: 0, you: 1))?.Id);
        Assert.Equal("system-silent", tracker.Observe(MeetingId, capture, Live(others: 0, you: 4))?.Id);
        Assert.Null(tracker.Observe(MeetingId, capture, Live(others: 1, you: 4)));
        Assert.Null(tracker.Observe(MeetingId, capture, Live(others: 1, you: 5)));
    }

    [Fact]
    public void DismissingAWarningLastsForThatMeetingOnly()
    {
        var tracker = new MeetingAudioWarningTracker();
        var capture = Capture([], system: false);
        Assert.Equal("system-unavailable", tracker.Observe(MeetingId, capture, null)?.Id);
        tracker.Dismiss();
        Assert.Null(tracker.Current);
        Assert.Null(tracker.Observe(MeetingId, capture, null));
        Assert.Equal("system-unavailable", tracker.Observe("another meeting", capture, null)?.Id);
        Assert.Null(tracker.Observe(null, capture, null));
    }

    [Fact]
    public void AnUnavailableSourceWarnsOnlyWhileCapturing()
    {
        var tracker = new MeetingAudioWarningTracker();
        Assert.Equal("microphone-unavailable", tracker.Observe(MeetingId, Capture([], microphone: false), null)?.Id);
        Assert.Null(tracker.Observe(MeetingId, Capture([], microphone: false, state: MeetingSessionState.RecoverableInterruption), null));
        Assert.Null(tracker.Observe(MeetingId, Capture([]), null));
    }

    [Fact]
    public void AFinishedMeetingOffersItsNotes()
    {
        var request = MeetingCompletionNotice.From(Finished("## Decisions\n\nShip it."))!.ToRequest();
        Assert.Equal("Transcription complete", request.Title);
        Assert.Equal("Weekly planning", request.Subtitle);
        Assert.Equal("View Notes", request.ActionLabel);
        Assert.Equal(MeetingNotificationAction.ViewNotes, request.SingleAction);
        Assert.Equal(MeetingNotificationTone.Standard, request.Tone);
        Assert.False(request.OpensFromBody);
        Assert.True(request.IsCompletion);
    }

    [Fact]
    public void AFailedSummaryNamesTheReasonAndNeverTheTranscript()
    {
        var notes = MeetingSummaryService.SummaryFailureNotes("Private words.", "Weekly planning", "OpenAI", "timeout");
        var request = MeetingCompletionNotice.From(Finished(notes))!.ToRequest();
        Assert.Equal("Summary failed", request.Title);
        Assert.Equal("OpenAI summary failed (timeout).", request.Subtitle);
        Assert.Equal(MeetingNotificationTone.Error, request.Tone);
        Assert.True(request.OpensFromBody);
        Assert.DoesNotContain("Private words", request.AccessibleAnnouncement, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingIsAnnouncedForNotesOnlyOrEmptyMeetings()
    {
        Assert.Null(MeetingCompletionNotice.From(null));
        Assert.Null(MeetingCompletionNotice.From(Finished("") with { SessionState = MeetingSessionState.NoteOnly }));
        Assert.Null(MeetingCompletionNotice.From(Finished("") with { Transcript = " " }));
    }

    [Fact]
    public void JoinAlternativesReadLikeTheMacTooltip() =>
        Assert.Equal("Join Only · Transcribe Only", MeetingJoinDefaultAction.JoinAndRecord.AlternativesTooltip(true, true));

    [Fact]
    public void EscapeNeverStopsAMeeting()
    {
        var page = WinUi("Pages", "MeetingRecordingPage.xaml.cs");
        Assert.DoesNotContain("StopRecordingCommand.Execute", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<KeyboardAccelerator", WinUi("Pages", "MeetingRecordingPage.xaml"), StringComparison.Ordinal);
        var panel = WinUi("MeetingLiveTranscriptWindow.xaml.cs");
        var handler = Regex.Match(panel, @"void DismissAccelerator_Invoked.*?\n    \{(.*?)\}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("Hide();", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("StopAsync", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("DiscardAsync", panel, StringComparison.Ordinal);
    }

    [Fact]
    public void PreviewsAreCompiledOnlyInDebugAndOpenNoAudioDevice()
    {
        foreach (var file in new[] { "MeetingLivePreview.cs", "MeetingLivePreviewSurface.cs" })
        {
            var source = WinUi("Services", file).Replace("\r\n", "\n");
            Assert.StartsWith("#if DEBUG\n", source.TrimStart('\uFEFF'), StringComparison.Ordinal);
            Assert.EndsWith("#endif\n", source, StringComparison.Ordinal);
            Assert.DoesNotContain("App.Meetings", source, StringComparison.Ordinal);
            Assert.DoesNotContain("App.Library", source, StringComparison.Ordinal);
        }
        var app = WinUi("App.xaml.cs");
        var start = app.IndexOf("#if DEBUG", app.IndexOf("StartFirstRunFlows();", StringComparison.Ordinal), StringComparison.Ordinal);
        var end = app.IndexOf("#endif", start, StringComparison.Ordinal);
        foreach (var option in new[] { "--preview-meeting-notification", "--preview-meeting-recording", "--preview-live-transcript", "--preview-screen-picker" })
        {
            var position = app.IndexOf(option, StringComparison.Ordinal);
            Assert.InRange(position, start, end);
        }
    }

    [Fact]
    public void TheRecordingPageKeepsItsControlsInReadingOrder()
    {
        var page = WinUi("Pages", "MeetingRecordingPage.xaml");
        var ids = new[]
        {
            "MeetingRecordingBackButton", "MeetingRecordingTitle", "MeetingRecordingElapsed", "PauseMeetingButton", "ResumeMeetingButton",
            "StopMeetingButton", "DiscardMeetingButton", "MeetingCaptureStatusLabel", "MeetingAudioWarning", "MeetingRecordingTemplate",
            "MeetingRecordingDetailsButton", "MeetingRecordingTabs", "MeetingRecordingNotesEditor", "MeetingLiveCaptionList"
        };
        var positions = ids.Select(id => page.IndexOf($"AutomationId=\"{id}\"", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
    }

    private static string WinUi(params string[] parts) =>
        File.ReadAllText(TestRepositoryLayout.Combine(["windows-native", "Muesli.Windows.WinUI", .. parts]));

    private static PersistedMeeting Finished(string summary) => new()
    {
        Id = MeetingId, Title = "Weekly planning", Transcript = "You: hello", Summary = summary, SessionState = MeetingSessionState.Completed
    };

    private static MeetingCaptureSnapshot Capture(IReadOnlyList<string> warnings, bool microphone = true, bool system = true,
        MeetingSessionState state = MeetingSessionState.Recording) =>
        new(state, "endpoint", microphone, system, warnings, state == MeetingSessionState.RecoverableInterruption, false);

    private static LiveTranscriptSnapshot Live(int others, int you) => new(
        [
            .. Enumerable.Range(0, others).Select(index => new LiveTranscriptSegment($"o{index}", LiveTranscriptChannel.System, index, index + 1, "words")),
            .. Enumerable.Range(0, you).Select(index => new LiveTranscriptSegment($"y{index}", LiveTranscriptChannel.Microphone, index, index + 1, "words"))
        ],
        "", "", 0, 0, 0, 0);
}
