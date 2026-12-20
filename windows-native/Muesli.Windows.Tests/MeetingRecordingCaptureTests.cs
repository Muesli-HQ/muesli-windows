using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>"Don't Keep Audio" removes only the capture being asked about.</summary>
public sealed class MeetingRecordingCaptureTests
{
    private const string Dir = @"C:\profile\recordings\meeting-1";

    private static PersistedMeeting Meeting(string? mic, string? system) => new()
    {
        Id = "meeting-1",
        Title = "Weekly sync",
        SourcePath = string.Join("; ", new[] { mic, system }.OfType<string>()),
        MicrophoneAudioPath = mic,
        SystemAudioPath = system,
        SessionState = MeetingSessionState.Completed
    };

    [Fact]
    public void AFreshMeetingsCaptureIsAllOfItsAudio()
    {
        var saved = Meeting($@"{Dir}\microphone.wav", $@"{Dir}\system.wav");

        Assert.Equal([$@"{Dir}\microphone.wav", $@"{Dir}\system.wav"], MeetingRecordingCapture.CaptureFiles(saved, prior: null));
    }

    [Fact]
    public void AResumeKeepsTheEarlierRecordingAndOwnsItsResumeAndCombinedTracks()
    {
        var prior = Meeting($@"{Dir}\microphone.wav", $@"{Dir}\system.wav");
        var saved = Meeting($@"{Dir}\microphone-resume-s2-combined.wav", $@"{Dir}\system-resume-s2-combined.wav");

        var files = MeetingRecordingCapture.CaptureFiles(saved, prior);

        Assert.Equal(
            [
                $@"{Dir}\microphone-resume-s2-combined.wav", $@"{Dir}\microphone-resume-s2.wav",
                $@"{Dir}\system-resume-s2-combined.wav", $@"{Dir}\system-resume-s2.wav"
            ],
            files);
        Assert.DoesNotContain($@"{Dir}\microphone.wav", files);
        Assert.DoesNotContain($@"{Dir}\system.wav", files);
    }

    [Fact]
    public void AResumeOfAMeetingWithoutAudioOwnsItsResumeTracks()
    {
        var prior = Meeting(null, null);
        var saved = Meeting($@"{Dir}\microphone-resume-s2.wav", $@"{Dir}\system-resume-s2.wav");

        Assert.Equal([$@"{Dir}\microphone-resume-s2.wav", $@"{Dir}\system-resume-s2.wav"], MeetingRecordingCapture.CaptureFiles(saved, prior));
    }

    [Fact]
    public void AResumeThatAddedNoAudioHasNothingToAskAbout()
    {
        var prior = Meeting($@"{Dir}\microphone.wav", $@"{Dir}\system.wav");

        Assert.Empty(MeetingRecordingCapture.CaptureFiles(prior, prior));
    }

    [Fact]
    public void TheAnswerIsSkippedOnceTheMeetingPlaysOtherFiles()
    {
        var captured = MeetingRecordingPaths.Of(Meeting($@"{Dir}\microphone.wav", $@"{Dir}\system.wav"));

        Assert.True(captured.SameFilesAs(Meeting($@"{Dir}\microphone.wav", $@"{Dir}\system.wav")));
        Assert.False(captured.SameFilesAs(Meeting($@"{Dir}\microphone-resume-s3-combined.wav", $@"{Dir}\system.wav")));
    }
}
