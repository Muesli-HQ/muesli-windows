using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingStartCancellationTests
{
    [Fact]
    public async Task CancelWhileComputerSoundStartsLeavesNothingCapturing()
    {
        using var directory = new TestDirectory();
        using var coordinator = NewCoordinator(directory);
        using var cancellation = new CancellationTokenSource();
        var microphones = new List<AudioCaptureService>();
        var microphoneStarted = new TaskCompletionSource();
        coordinator.Capture.StartMicrophone = (capture, _) =>
        {
            microphones.Add(capture);
            microphoneStarted.SetResult();
            return Task.CompletedTask;
        };
        coordinator.Capture.StartSystemAudio = async (_, _, token) =>
        {
            await microphoneStarted.Task;
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return ComputerSound;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.StartAsync("test microphone", cancellationToken: cancellation.Token));

        await AssertNothingIsLeftAsync(coordinator, directory, microphones);
        Assert.Equal(MeetingSessionState.Cancelled, coordinator.State);
    }

    [Fact]
    public async Task CancelAfterBothSoundsStartedLeavesNothingCapturing()
    {
        using var directory = new TestDirectory();
        using var coordinator = NewCoordinator(directory);
        using var cancellation = new CancellationTokenSource();
        var microphones = new List<AudioCaptureService>();
        coordinator.Capture.StartMicrophone = (capture, _) =>
        {
            microphones.Add(capture);
            return Task.CompletedTask;
        };
        coordinator.Capture.StartSystemAudio = (_, _, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(ComputerSound);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.StartAsync("test microphone", cancellationToken: cancellation.Token));

        await AssertNothingIsLeftAsync(coordinator, directory, microphones);
    }

    [Fact]
    public async Task StartWithoutAnySoundLeavesNoFolderBehind()
    {
        using var directory = new TestDirectory();
        using var coordinator = NewCoordinator(directory);
        coordinator.Capture.StartMicrophone = (_, _) => throw new InvalidOperationException("no microphone");
        coordinator.Capture.StartSystemAudio = (_, _, _) => throw new InvalidOperationException("no computer sound");

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.StartAsync("test microphone"));

        await AssertNothingIsLeftAsync(coordinator, directory, []);
        Assert.Equal(MeetingSessionState.Failed, coordinator.State);
    }

    [Fact]
    public async Task RefusedSecondStartLeavesTheRunningMeetingAlone()
    {
        using var directory = new TestDirectory();
        using var coordinator = NewCoordinator(directory);
        coordinator.Capture.StartMicrophone = (_, _) => Task.CompletedTask;
        coordinator.Capture.StartSystemAudio = (_, _, _) => Task.FromResult(ComputerSound);
        var running = await coordinator.StartAsync("test microphone");

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.StartAsync("test microphone"));

        Assert.True(coordinator.IsRecording);
        Assert.True(coordinator.CaptureSnapshot.MicrophoneAvailable);
        Assert.True(Directory.Exists(new MeetingSessionJournalStore(directory.Path).GetSessionDirectory(running.MeetingId)));

        await coordinator.CancelAsync();
        Assert.False(coordinator.IsRecording);
        Assert.False(coordinator.CaptureSnapshot.MicrophoneAvailable);
        Assert.Empty(MeetingFolders(directory));
    }

    private static readonly SystemAudioCaptureStartResult ComputerSound = new(
        SystemAudioCaptureMode.EndpointLoopback, null, false, null, "test speakers");

    private static MeetingRecordingCoordinator NewCoordinator(TestDirectory directory)
    {
        var coordinator = MeetingCoordinatorCharacterizationTests.CreateCoordinator(directory);
        coordinator.Capture.PrepareSpeechDetection = _ => throw new FileNotFoundException("no speech detector in the test profile");
        return coordinator;
    }

    private static string[] MeetingFolders(TestDirectory directory) =>
        Directory.GetDirectories(directory.Path, "meet_*", SearchOption.AllDirectories);

    private static async Task AssertNothingIsLeftAsync(
        MeetingRecordingCoordinator coordinator, TestDirectory directory, IReadOnlyList<AudioCaptureService> microphones)
    {
        Assert.False(coordinator.IsRecording);
        Assert.False(coordinator.IsBusy);
        Assert.False(coordinator.CaptureSnapshot.MicrophoneAvailable);
        Assert.False(coordinator.CaptureSnapshot.SystemAudioAvailable);
        Assert.False(coordinator.Capture.HasLiveTranscript);
        foreach (var microphone in microphones)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => microphone.StopAsync());
        Assert.Empty(MeetingFolders(directory));
        Assert.Empty(coordinator.DiscoverRecoverableSessions());
    }
}
