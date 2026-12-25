using Muesli.Windows.Services;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class MeetingEndSuggestionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset Closing = Start.AddMinutes(3);
    private static readonly float[] Sound = [0.1f, -0.1f];
    private static readonly float[] Silence = [0, 0];

    private static MeetingEndSuggestionTracker Tracker()
    {
        var tracker = new MeetingEndSuggestionTracker();
        tracker.BeginCapture(Start, newRecording: true);
        return tracker;
    }

    private static LiveTranscriptSnapshot Snapshot(string text, string id = "closing", int queue = 0, long dropped = 0) =>
        new([new(id, LiveTranscriptChannel.System, 0, 16000, text)], "", "", queue, dropped, 0, 0);

    private static void Say(MeetingEndSuggestionTracker tracker, string text, DateTimeOffset? at = null, string id = "closing")
    {
        var now = at ?? Closing;
        tracker.ObserveAudio(LiveTranscriptChannel.System, Sound, now);
        tracker.ObserveTranscript(Snapshot(text, id), now);
    }

    private static DateTimeOffset Quiet(MeetingEndSuggestionTracker tracker, int seconds = 26, DateTimeOffset? from = null)
    {
        var start = from ?? Closing;
        for (var i = 1; i <= seconds; i++) tracker.ObserveAudio(LiveTranscriptChannel.System, Silence, start.AddSeconds(i));
        return start.AddSeconds(seconds);
    }

    [Theory]
    [InlineData("That's everything for today. Thanks everyone!")]
    [InlineData("Okay, thanks everyone. See you next week.")]
    [InlineData("Let's call it a day. Have a great weekend!")]
    [InlineData("That’s all for today. Bye bye.")]
    public void ClosingExchangeNeedsSustainedQuiet(string text)
    {
        var tracker = Tracker();
        Say(tracker, text);
        Assert.False(tracker.ShouldSuggest(Quiet(tracker, 20)));
        Assert.True(tracker.ShouldSuggest(Quiet(tracker)));
    }

    [Theory]
    [InlineData("Thanks.")]
    [InlineData("Thanks everyone.")]
    [InlineData("Bye!")]
    [InlineData("Before we wrap up, thanks everyone.")]
    [InlineData("Let's wrap up this topic and move to the budget.")]
    [InlineData("Thanks everyone. One more thing.")]
    [InlineData("Are we done for today? Thanks everyone.")]
    [InlineData("He said goodbye and thanks everyone.")]
    [InlineData("Let's not wrap up. Thanks everyone.")]
    [InlineData("Thanks everyone, see you next week if we finish early.")]
    public void OrdinaryConversationAndSingleGoodbyesDoNotSuggest(string text)
    {
        var tracker = Tracker();
        Say(tracker, text);
        Assert.False(tracker.ShouldSuggest(Quiet(tracker)));
    }

    [Fact]
    public void SeparateClosingUtterancesCombineButContinuingDiscussionCancels()
    {
        var tracker = Tracker();
        Say(tracker, "Thanks everyone.", id: "thanks");
        Say(tracker, "See you next week.", Closing.AddSeconds(2), "bye");
        Assert.True(tracker.ShouldSuggest(Quiet(tracker, from: Closing.AddSeconds(2))));
        Say(tracker, "Actually, we still need to discuss the launch.", Closing.AddSeconds(30), "more");
        Assert.False(tracker.ShouldSuggest(Quiet(tracker, from: Closing.AddSeconds(30))));
    }

    [Fact]
    public void RepeatedSnapshotsDoNotExtendOrRearmClosingEvidence()
    {
        var tracker = Tracker();
        Say(tracker, "Thanks everyone. Goodbye.");
        tracker.ObserveTranscript(Snapshot("Thanks everyone. Goodbye."), Closing.AddSeconds(24));
        Assert.True(tracker.ShouldSuggest(Quiet(tracker)));
        tracker.MarkOffered();
        Assert.False(tracker.CanOffer);
        Say(tracker, "That's all for today. Thanks everyone.", Closing.AddMinutes(2), "again");
        Assert.False(tracker.ShouldSuggest(Quiet(tracker, from: Closing.AddMinutes(2))));
        tracker.BeginCapture(Closing.AddMinutes(3), newRecording: false);
        Assert.False(tracker.CanOffer);
        tracker.BeginCapture(Closing.AddMinutes(4), newRecording: true);
        Assert.True(tracker.CanOffer);
    }

    [Fact]
    public void SpeechAudioAndChangingPartialsDelayTheSuggestion()
    {
        var tracker = Tracker();
        Say(tracker, "Thanks everyone. Goodbye.");
        Quiet(tracker, 24);
        tracker.ObserveAudio(LiveTranscriptChannel.System, Sound, Closing.AddSeconds(24));
        Assert.False(tracker.ShouldSuggest(Quiet(tracker)));
        tracker.ObserveTranscript(new([], "Let's discuss", "", 0, 0, 0, 0), Closing.AddSeconds(30));
        Assert.False(tracker.ShouldSuggest(Quiet(tracker, 59)));
    }

    [Fact]
    public void StalledAudioAndStaleOrDroppedTranscriptsCannotEstablishAnEnding()
    {
        var tracker = Tracker();
        Say(tracker, "Thanks everyone. Goodbye.");
        Assert.False(tracker.ShouldSuggest(Closing.AddSeconds(26))); // No fresh capture.
        tracker.ObserveAudio(LiveTranscriptChannel.System, Silence, Closing.AddSeconds(26));
        Assert.False(tracker.ShouldSuggest(Closing.AddSeconds(26))); // Recovery isn't quiet evidence.

        foreach (var snapshot in new[]
        {
            Snapshot("Thanks everyone. Goodbye.", queue: 2),
            Snapshot("Thanks everyone. Goodbye.", dropped: 1)
        })
        {
            tracker = Tracker();
            tracker.ObserveAudio(LiveTranscriptChannel.System, Sound, Closing);
            tracker.ObserveTranscript(snapshot, Closing);
            Assert.False(tracker.ShouldSuggest(Quiet(tracker)));
        }
        tracker = Tracker();
        tracker.ObserveAudio(LiveTranscriptChannel.System, Sound, Closing.AddSeconds(-30));
        tracker.ObserveTranscript(Snapshot("Thanks everyone. Goodbye."), Closing);
        Assert.False(tracker.ShouldSuggest(Quiet(tracker)));
    }

    [Fact]
    public void EarlyAndExpiredClosingsDoNotSuggest()
    {
        var tracker = Tracker();
        Say(tracker, "Thanks everyone. Goodbye.", Start.AddSeconds(5));
        Assert.False(tracker.ShouldSuggest(Quiet(tracker, from: Start.AddSeconds(5))));
        Say(tracker, "Thanks everyone. Goodbye.", id: "later");
        Assert.False(tracker.ShouldSuggest(Quiet(tracker, 61)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndPromptRequiresActiveRecordingAndDismissalKeepsItSuppressed(bool sourceMissing)
    {
        var request = MeetingNotificationRequestFactory.EndSuggestion("session", sourceMissing);
        var state = new MeetingNotificationSuppressionState();
        Assert.Equal(MeetingNotificationAction.StopTranscribing, request.SingleAction);
        Assert.False(state.Evaluate(request, false, false, false).Show);
        Assert.False(state.Evaluate(request, false, true, true).Show);
        Assert.True(state.Evaluate(request, false, true, false).Show);
        state.SuppressForAuto(request.PromptId);
        Assert.False(state.Evaluate(request, false, true, false).Show);
        Assert.False(state.Evaluate(MeetingNotificationRequestFactory.EndSuggestion("session", !sourceMissing), false, true, false).Show);
    }

    [Fact]
    public void MicrophoneNoiseIsNotMeetingActivityButCallAudioAndSpeechAre()
    {
        var tracker = Tracker();
        tracker.ObserveAudio(LiveTranscriptChannel.System, Silence, Start.AddSeconds(1));
        var baseline = tracker.LastMeetingActivity;
        tracker.ObserveAudio(LiveTranscriptChannel.Microphone, Sound, Start.AddSeconds(2));
        Assert.Equal(baseline, tracker.LastMeetingActivity);
        tracker.ObserveAudio(LiveTranscriptChannel.System, Sound, Start.AddSeconds(3));
        Assert.Equal(Start.AddSeconds(3), tracker.LastMeetingActivity);
        tracker.ObserveTranscript(Snapshot("We still need to decide.", "speech"), Start.AddSeconds(4));
        Assert.Equal(Start.AddSeconds(4), tracker.LastMeetingActivity);
    }

    [Fact]
    public void MicrophoneNoiseStillDelaysTheClosingPhraseSuggestion()
    {
        var tracker = Tracker();
        Say(tracker, "Thanks everyone. Goodbye.");
        Quiet(tracker, 24);
        tracker.ObserveAudio(LiveTranscriptChannel.Microphone, Sound, Closing.AddSeconds(24));
        Assert.False(tracker.ShouldSuggest(Quiet(tracker)));
    }

    [Theory]
    [InlineData(true, true, false, false)] // Offering: a join link in front is enough.
    [InlineData(true, true, true, true)]   // Recording: the page after leaving keeps the link.
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    public void JoinLinkAloneDoesNotKeepARecordedCallAlive(bool url, bool foreground, bool recording, bool expected) =>
        Assert.Equal(expected, MeetingCandidateResolver.RequiresMediaActivity(url, foreground, recording));

    [Fact]
    public void ContinuingAFinishedMeetingCanBeOfferedAnEndAgainOnceForgotten()
    {
        var request = MeetingNotificationRequestFactory.EndSuggestion("session");
        var state = new MeetingNotificationSuppressionState();
        state.MarkRecordingStarted(request.PromptId); // "Stop & save" on the first recording.
        Assert.False(state.Evaluate(request, false, true, false).Show);
        state.Forget(request.PromptId);
        Assert.True(state.Evaluate(request, false, true, false).Show);
    }

    [Fact]
    public void ReconnectHasOneMinuteGraceAndAudioActivityPostponesSourceWarning()
    {
        var tracker = new MeetingAutoStopTracker(MeetingRecordingStartOrigin.DetectedMeeting, "zoom");
        tracker.Observe("zoom", Start);
        Assert.False(tracker.Observe(null, Start.AddSeconds(3)));
        Assert.False(tracker.Observe(null, Start.AddSeconds(30)));
        Assert.False(tracker.Observe("zoom", Start.AddSeconds(55)));
        Assert.False(tracker.Observe(null, Start.AddSeconds(60)));
        Assert.False(tracker.Observe(null, Start.AddSeconds(90)));
        tracker.NoteTranscriptActivity(Start.AddSeconds(100));
        Assert.False(tracker.Observe(null, Start.AddSeconds(125)));
        Assert.True(tracker.Observe(null, Start.AddSeconds(146)));
    }

    private const string RoomA = "https://meet.google.com/abc-defg-hij";
    private const string RoomB = "https://meet.google.com/xyz-uvwx-rst";

    [Theory]
    [InlineData(RoomA, RoomB, true)]
    [InlineData(RoomA, "https://meet.google.com/ABC-defg-hij?authuser=1", false)]
    [InlineData(RoomA, "https://zoom.us/j/81234567890", true)]
    [InlineData("https://zoom.us/j/81234567890?pwd=x", "https://us02web.zoom.us/wc/81234567890/join", false)]
    [InlineData("https://zoom.us/j/81234567890", "https://zoom.us/j/89999999999", true)]
    [InlineData("https://zoom.us/my/priya", "https://zoom.us/wc/81234567890/join", false)] // Same room, two forms.
    [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting_a%40thread.v2/0", "https://teams.microsoft.com/l/meetup-join/19:meeting_a@thread.v2/0?context=x", false)]
    [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting_a%40thread.v2/0", "https://teams.microsoft.com/l/meetup-join/19%3ameeting_b%40thread.v2/0", true)]
    [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting_a%40thread.v2/0", "https://teams.microsoft.com/dl/launcher/launcher.html?url=x", false)]
    [InlineData("https://acme.webex.com/meet/priya", "https://acme.webex.com/join/priya", false)]
    [InlineData("https://chime.aws/1234567890", "https://app.chime.aws/meetings/my-standup", false)]
    [InlineData(RoomA, null, false)]
    [InlineData("", RoomB, false)]
    [InlineData(RoomA, "https://meet.google.com/landing", false)]
    public void OnlyComparableLinksCanNameDifferentMeetings(string? first, string? second, bool different)
    {
        Assert.Equal(different, MeetingUrlParser.AreDifferentMeetings(first, second));
        Assert.Equal(different, MeetingUrlParser.AreDifferentMeetings(second, first));
    }

    // Observes room A every scan (3 s) with the app's audio as given, while the user keeps talking.
    private static bool Hear(MeetingAutoStopTracker tracker, MeetingSourceAudio audio, int fromSecond, int toSecond,
        bool pageVisible = false, bool visibleUsesMicrophone = false)
    {
        var notify = false;
        for (var second = fromSecond; second <= toSecond; second += 3)
        {
            tracker.NoteTranscriptActivity(Start.AddSeconds(second));
            notify = tracker.Observe(pageVisible ? "a" : null, Start.AddSeconds(second),
                pageVisible ? MeetingUrlParser.GoogleMeet : null, pageVisible ? RoomA : null, audio, visibleUsesMicrophone);
        }
        return notify;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The "You left the meeting" page keeps the link.
    public void ACallThatReleasedItsAudioIsReportedAfterFifteenSecondsEvenWhileTheUserTalks(bool pageVisible)
    {
        var tracker = RecordingRoomA();
        Assert.False(Hear(tracker, MeetingSourceAudio.InUse, 3, 60, pageVisible: true, visibleUsesMicrophone: true));
        Assert.False(Hear(tracker, MeetingSourceAudio.Released, 63, 75, pageVisible));
        Assert.True(Hear(tracker, MeetingSourceAudio.Released, 78, 78, pageVisible));
        Assert.True(tracker.CallEnded);
        Assert.True(tracker.EndsDespiteSpeech);
    }

    [Fact]
    public void AnEndedCallStopsTheRecordingOnlyWhenThatIsTurnedOn()
    {
        Assert.False(new MuesliSettings().MeetingAutoStopEnabled);

        var tracker = RecordingRoomA();
        Hear(tracker, MeetingSourceAudio.InUse, 3, 60);
        Assert.False(tracker.ShouldStop(stopWhenMeetingEnds: true));
        Hear(tracker, MeetingSourceAudio.Released, 63, 78);

        Assert.True(tracker.ShouldStop(stopWhenMeetingEnds: true));
        Assert.False(tracker.ShouldStop(stopWhenMeetingEnds: false));
        tracker.DismissWarning();
        Assert.False(tracker.ShouldStop(stopWhenMeetingEnds: true));
    }

    [Fact]
    public void MutingIsNotTheEndOfACall()
    {
        // The speakers stay open while muted, even in an app that lets go of the microphone.
        var tracker = RecordingRoomA();
        Assert.False(Hear(tracker, MeetingSourceAudio.InUse, 3, 1800));
        Assert.False(tracker.CallEnded);
    }

    [Fact]
    public void OnlyAnUnbrokenReadableAbsenceCounts()
    {
        var tracker = RecordingRoomA();
        // Never heard: the call is somewhere Muesli cannot see, so nothing has ended.
        Assert.False(Hear(tracker, MeetingSourceAudio.Released, 3, 120));
        Assert.False(tracker.CallEnded);
        Hear(tracker, MeetingSourceAudio.InUse, 123, 123);
        Hear(tracker, MeetingSourceAudio.Released, 126, 138);
        Hear(tracker, MeetingSourceAudio.Unknown, 141, 141); // Windows could not say.
        Hear(tracker, MeetingSourceAudio.Released, 144, 156);
        Assert.False(tracker.CallEnded);
        Hear(tracker, MeetingSourceAudio.InUse, 159, 159); // A breakout room.
        Hear(tracker, MeetingSourceAudio.Released, 162, 174);
        Assert.False(tracker.CallEnded);
        Hear(tracker, MeetingSourceAudio.Released, 177, 177);
        Assert.True(tracker.CallEnded);
    }

    [Fact]
    public void ACallHandedToTheDesktopAppHasNotEnded()
    {
        var tracker = RecordingRoomA();
        Hear(tracker, MeetingSourceAudio.InUse, 3, 9);
        Assert.False(Hear(tracker, MeetingSourceAudio.Released, 12, 120, pageVisible: true, visibleUsesMicrophone: true));
        Assert.False(tracker.CallEnded);
    }

    [Fact]
    public void AnIgnoredNoticeReturnsAfterRejoiningButKeepRecordingIsFinal()
    {
        var tracker = RecordingRoomA();
        Hear(tracker, MeetingSourceAudio.InUse, 3, 9);
        Assert.True(Hear(tracker, MeetingSourceAudio.Released, 12, 30));
        tracker.SuppressWarning(); // The notice timed out.
        Assert.False(Hear(tracker, MeetingSourceAudio.Released, 33, 300));
        Assert.False(Hear(tracker, MeetingSourceAudio.InUse, 303, 330)); // Rejoined.
        Assert.True(Hear(tracker, MeetingSourceAudio.Released, 333, 351));
        tracker.DismissWarning();
        Hear(tracker, MeetingSourceAudio.InUse, 354, 360);
        Assert.False(Hear(tracker, MeetingSourceAudio.Released, 363, 600));
    }

    [Fact]
    public void TheEndedNoticeOnlyOffersToStop()
    {
        var request = MeetingNotificationRequestFactory.EndSuggestion("m", sourceMissing: true, callEnded: true);
        Assert.Equal("Your call has ended. Recording continues.", request.Subtitle);
        Assert.Equal(30, request.DismissAfterSeconds);
        Assert.Equal(MeetingNotificationAction.StopTranscribing, request.SingleAction);
    }

    // One second of audio per call, as the microphone keeps delivering while nobody talks.
    private static readonly float[] QuietSecond = new float[16000];
    private static readonly float[] LoudSecond = Enumerable.Repeat(0.1f, 16000).ToArray();

    private static void Listen(MeetingEndSuggestionTracker tracker, float[] samples, int fromSecond, int toSecond)
    {
        for (var second = fromSecond; second <= toSecond; second++)
            tracker.ObserveAudio(LiveTranscriptChannel.Microphone, samples, Start.AddSeconds(second));
    }

    private static bool NotesSilenceAt(MeetingEndSuggestionTracker tracker, int second) =>
        tracker.ShouldNoteSilence(Start.AddSeconds(second));

    [Fact]
    public void FiveQuietMinutesAreReportedAndConversationStartsTheCountAgain()
    {
        var tracker = Tracker();
        Listen(tracker, LoudSecond, 0, 60);
        Listen(tracker, QuietSecond, 61, 359);
        Assert.False(NotesSilenceAt(tracker, 359));
        Listen(tracker, QuietSecond, 360, 360);
        Assert.True(NotesSilenceAt(tracker, 360));

        Listen(tracker, LoudSecond, 361, 361);
        Assert.False(NotesSilenceAt(tracker, 361));
        Listen(tracker, QuietSecond, 362, 661);
        Assert.True(NotesSilenceAt(tracker, 661));

        // Speech too soft to register as sound still counts once it is transcribed.
        tracker.ObserveTranscript(Snapshot("One more thing.", "soft"), Start.AddSeconds(661));
        Assert.False(NotesSilenceAt(tracker, 661));
    }

    [Fact]
    public void KeyPressesAndChimesDoNotCountAsConversation()
    {
        var tracker = Tracker();
        Listen(tracker, LoudSecond, 0, 1);
        var click = LoudSecond[..800]; // 50 ms
        for (var second = 2; second <= 312; second++) // Clicks within ten seconds of speech still belong to it.
        {
            tracker.ObserveAudio(LiveTranscriptChannel.Microphone, second % 2 == 0 ? click : QuietSecond, Start.AddSeconds(second));
            if (second == 200) tracker.ObserveAudio(LiveTranscriptChannel.System, LoudSecond[..8000], Start.AddSeconds(second));
        }
        Assert.True(NotesSilenceAt(tracker, 312));
    }

    [Fact]
    public void AStalledMicrophoneIsNotSilence()
    {
        var tracker = Tracker();
        Assert.Null(tracker.QuietFor(Start.AddMinutes(10)));
        Listen(tracker, QuietSecond, 0, 299);
        Assert.False(NotesSilenceAt(tracker, 400)); // Nothing has been captured since 299.
        Listen(tracker, QuietSecond, 400, 699);
        Assert.False(NotesSilenceAt(tracker, 699));
        Listen(tracker, QuietSecond, 700, 700);
        Assert.True(NotesSilenceAt(tracker, 700));
    }

    [Fact]
    public void AnIgnoredSilenceNoticeRepeatsAfterFifteenMinutesButKeepRecordingIsFinal()
    {
        var tracker = Tracker();
        tracker.MarkOffered(); // An ignored "All done?" does not hide it.
        Listen(tracker, QuietSecond, 0, 300);
        Assert.True(NotesSilenceAt(tracker, 300));
        tracker.MarkSilenceNoted(Start.AddSeconds(300));
        Listen(tracker, QuietSecond, 301, 1199);
        Assert.False(NotesSilenceAt(tracker, 1199));
        Listen(tracker, QuietSecond, 1200, 1200);
        Assert.True(NotesSilenceAt(tracker, 1200));

        tracker.Decline();
        Assert.False(tracker.CanOffer);
        Listen(tracker, QuietSecond, 1201, 5000);
        Assert.False(NotesSilenceAt(tracker, 5000));
        tracker.BeginCapture(Start.AddSeconds(5001), newRecording: false); // Pause and resume.
        Listen(tracker, QuietSecond, 5001, 5400);
        Assert.False(NotesSilenceAt(tracker, 5400));
        tracker.BeginCapture(Start.AddSeconds(5401), newRecording: true);
        Listen(tracker, QuietSecond, 5401, 5701);
        Assert.True(NotesSilenceAt(tracker, 5701));
    }

    [Fact]
    public void TheSilenceNoticeReadsLikeTheMacAndOnlyOffersToStop()
    {
        var request = MeetingNotificationRequestFactory.EndSuggestion("m", quietFor: TimeSpan.FromSeconds(1210));
        Assert.Equal("Is the meeting still happening?", request.Title);
        Assert.Equal("Recording continues. Stop if the meeting ended.", request.Subtitle);
        Assert.Equal("Stop Transcribing", request.ActionLabel);
        Assert.Empty(request.Glyph);
        Assert.Equal(MeetingNotificationKind.EndingSuggested, request.Kind);
        Assert.Equal(MeetingNotificationAction.StopTranscribing, request.SingleAction);
    }

    private static MeetingAutoStopTracker RecordingRoomA()
    {
        var tracker = new MeetingAutoStopTracker(MeetingRecordingStartOrigin.DetectedMeeting, "a",
            sourcePlatform: MeetingUrlParser.GoogleMeet, sourceLink: RoomA);
        tracker.Observe("a", Start, MeetingUrlParser.GoogleMeet, RoomA);
        return tracker;
    }

    private static bool See(MeetingAutoStopTracker tracker, string link, int fromSecond, int toSecond)
    {
        var warned = false;
        for (var second = fromSecond; second <= toSecond; second += 3)
        {
            tracker.NoteTranscriptActivity(Start.AddSeconds(second)); // People keep talking throughout.
            warned = tracker.Observe(link == RoomA ? "a" : "b", Start.AddSeconds(second), MeetingUrlParser.GoogleMeet, link);
        }
        return warned;
    }

    [Fact]
    public void JoiningAnotherMeetingOnTheSamePlatformEndsTheFirstEvenWhilePeopleTalk()
    {
        var tracker = RecordingRoomA();
        Assert.False(See(tracker, RoomB, 3, 60));
        Assert.False(tracker.MovedToAnotherMeeting);
        Assert.True(See(tracker, RoomB, 63, 66));
        Assert.True(tracker.MovedToAnotherMeeting);
        Assert.False(See(tracker, RoomA, 69, 69)); // Going back withdraws it.
        Assert.False(tracker.MovedToAnotherMeeting);
        tracker.DismissWarning();
        Assert.False(See(tracker, RoomB, 72, 180)); // "Keep recording" is respected.
    }

    [Fact]
    public void LookingBrieflyAtAnotherMeetingLinkDoesNotAddUp()
    {
        var tracker = RecordingRoomA();
        Assert.False(See(tracker, RoomB, 3, 45));
        Assert.False(See(tracker, RoomA, 48, 48));
        Assert.False(See(tracker, RoomB, 51, 99));
        Assert.False(tracker.MovedToAnotherMeeting);
    }

    [Fact]
    public void AnotherMeetingsLinkMustBeLiveBeforeItCountsDuringARecording() =>
        Assert.True(MeetingCandidateResolver.RequiresMediaActivity(hasJoinUrl: true, isForeground: true,
            recordingFollowsMicrophone: false, isAnotherMeeting: true));

    [Fact]
    public void MovedMeetingNoticeSaysSoAndSharesTheOneEndPrompt()
    {
        var moved = MeetingNotificationRequestFactory.EndSuggestion("session", sourceMissing: true, movedToAnotherMeeting: true);
        var lost = MeetingNotificationRequestFactory.EndSuggestion("session", sourceMissing: true);
        Assert.Equal("You're in a different meeting now.", moved.Subtitle);
        Assert.Equal("Meeting signal lost", lost.Title);
        Assert.Equal("Recording continues. Stop if the meeting ended.", lost.Subtitle);
        Assert.Equal(lost.PromptId, moved.PromptId);
        Assert.Equal(MeetingNotificationAction.StopTranscribing, moved.SingleAction);
    }
}
