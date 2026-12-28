namespace Muesli.Windows.Tests;

public sealed class AuxiliaryCaptureOwnershipTests
{
    [Fact]
    public void FailedPlannerReleasesMicBeforeNotifyingItsOwner()
    {
        var capture = new AuxiliaryCaptureOwnership();
        using var planner = new CancellationTokenSource();
        var listening = true;
        string? status = null;
        capture.Begin(planner, failure =>
        {
            listening = false;
            status = failure;
        });

        var notify = capture.Interrupt(MicrophoneNoAudioException.UserMessage);
        Assert.False(capture.IsActive);
        // Before the UI callback runs, a new ordinary dictation may already be recording.
        Assert.False(capture.TryEnd(planner));
        Assert.Null(capture.Interrupt(null));
        Assert.NotNull(notify);
        notify();
        Assert.False(listening);
        Assert.Equal(MicrophoneNoAudioException.UserMessage, status);
    }

    [Fact]
    public void LateStopAndCancelCannotTakeAnotherOwnersCapture()
    {
        var capture = new AuxiliaryCaptureOwnership();
        var old = new object();
        var setup = new object();
        var plannerFailures = 0;
        var setupFailures = 0;
        capture.Begin(old, _ => plannerFailures++);
        var notify = capture.Interrupt("mic failed");
        capture.Begin(setup, _ => setupFailures++);

        notify!();
        Assert.Equal(1, plannerFailures);
        Assert.Equal(0, setupFailures);
        Assert.False(capture.TryEnd(old));
        Assert.True(capture.IsOwnedBy(setup));
        Assert.True(capture.TryEnd(setup));
        Assert.False(capture.TryEnd(setup));
        Assert.Null(capture.Interrupt("late failure"));
    }

    [Fact]
    public void SetupFailureOnlyNotifiesTheRouteThatStartedCapture()
    {
        var capture = new AuxiliaryCaptureOwnership();
        var route = new object();
        string? error = null;
        capture.Begin(route, failure => error = failure);
        Assert.False(capture.TryEnd(new object()));
        capture.Interrupt("No input")!();
        Assert.Equal("No input", error);
        Assert.False(capture.IsOwnedBy(route));
    }

    [Fact]
    public void CancellationReleasesPlannerWithoutReportingAMicFailure()
    {
        var capture = new AuxiliaryCaptureOwnership();
        var planner = new object();
        string? status = "listening";
        capture.Begin(planner, failure => status = failure);
        capture.Interrupt(null)!();
        Assert.Null(status);
        Assert.False(capture.TryEnd(planner));
    }
}
