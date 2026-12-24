using System.Diagnostics;
using Muesli.Windows.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class SystemAudioTrackTests
{
    private const long TicksPerSecond = 1000;
    private static readonly WaveFormat DeviceFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    [Fact]
    public void QuietStretchesAreWrittenSoLaterSpeechKeepsItsPlace()
    {
        using var directory = new TestDirectory();
        var delivered = new List<(long Start, int Count, bool Silent)>();
        using var track = NewTrack(directory, (samples, start, silent) => delivered.Add((start, samples.Length, silent)));

        track.Accept(Tone(seconds: 1), Tone(1).Length, DeviceFormat, arrivedAt: 1000);
        for (long now = 1250; now <= 60_000; now += 250) track.FillQuiet(now, lastCallbackAt: 1000);
        track.Accept(Tone(seconds: 1), Tone(1).Length, DeviceFormat, arrivedAt: 61_000);
        var path = Assert.Single(track.Finish());

        using var reader = new WaveFileReader(path);
        Assert.Equal(16000, reader.WaveFormat.SampleRate);
        Assert.InRange(reader.TotalTime.TotalSeconds, 60.95, 61.05);
        var speech = delivered.Where(chunk => !chunk.Silent).ToList();
        Assert.Equal(2, speech.Count);
        Assert.InRange(speech[1].Start, 59.95 * 16000, 60.05 * 16000);
        for (var index = 1; index < delivered.Count; index++)
        {
            Assert.Equal(delivered[index - 1].Start + delivered[index - 1].Count, delivered[index].Start);
        }
    }

    [Fact]
    public void SteadyAudioIsNeverPadded()
    {
        using var directory = new TestDirectory();
        var silent = 0;
        using var track = NewTrack(directory, (_, _, isSilent) => silent += isSilent ? 1 : 0);
        var packet = Tone(seconds: 0.05);
        for (var index = 1; index <= 400; index++)
        {
            track.Accept(packet, packet.Length, DeviceFormat, arrivedAt: index * 50 + index % 7 * 10);
            track.FillQuiet(index * 50 + 60, index * 50);
        }

        Assert.Equal(0, silent);
        Assert.InRange(track.PositionSamples, 19.9 * 16000, 20.1 * 16000);
    }

    [Fact]
    public void AFullDriveStopsTheFileButNotTheTranscriptAndSavingResumesInANewPart()
    {
        using var directory = new TestDirectory();
        var failures = 0;
        var resumed = 0;
        var room = false;
        var delivered = 0;
        var opened = 0;
        var full = new DriveState();
        using var track = new MeetingAlignedTrack(
            () => directory.File($"part-{++opened}.wav"),
            new AlignedTrackOutput((samples, _, _) => delivered += samples.Length, _ => failures++, () => resumed++, () => room),
            startedAt: 0,
            TicksPerSecond,
            path => new LimitedFile(path, full));
        var packet = Tone(seconds: 1);
        track.Accept(packet, packet.Length, DeviceFormat, 1000);
        full.IsFull = true;
        track.Accept(packet, packet.Length, DeviceFormat, 2000);
        track.Accept(packet, packet.Length, DeviceFormat, 3000);

        Assert.Equal(1, failures);
        Assert.InRange(delivered, 2.95 * 16000, 3.05 * 16000);

        track.FillQuiet(4_000, 4_000);
        track.FillQuiet(20_000, 20_000);
        Assert.Equal(0, resumed);
        room = true;
        full.IsFull = false;
        track.FillQuiet(40_000, 40_000);
        Assert.Equal(1, resumed);
        track.Accept(packet, packet.Length, DeviceFormat, 41_000);
        Assert.Equal(2, track.Finish().Count);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void EveryDeviceSampleFormatIsRead(int bits)
    {
        var format = new WaveFormat(48000, bits, 2);
        var bytes = new byte[format.BlockAlign];
        for (var channel = 0; channel < 2; channel++)
        {
            bytes[(channel + 1) * bits / 8 - 1] = 0x40;
        }
        Assert.Equal(0.5f, Assert.Single(PcmBufferReader.ReadMono(bytes, bytes.Length, format)), 3);
    }

    [Fact]
    public async Task ChangingTheOutputDeviceKeepsOneTrack()
    {
        using var directory = new TestDirectory();
        var devices = new FakeDevices();
        using var service = new SystemAudioCaptureService(directory.Path, null, devices);
        var changed = new TaskCompletionSource<AudioRouteChangedEventArgs>();
        service.RouteChanged += (_, args) => changed.TrySetResult(args);
        await service.StartAsync();
        devices.Current.Deliver(Tone(0.5));

        devices.DefaultId = "headset";
        devices.Raise(new AudioEndpointChange(AudioEndpointChangeKind.DefaultChanged, "headset"));
        var route = await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        devices.Current.Deliver(Tone(0.5));
        using var audio = await service.StopAsync();

        Assert.Equal(AudioRouteChangeKind.Recovered, route.Kind);
        Assert.Equal(["speakers", "headset"], devices.Opened);
        Assert.Equal(1, audio.RouteSegmentCount);
        using var reader = new WaveFileReader(audio.TranscriptionPath);
        Assert.True(reader.TotalTime.TotalSeconds >= 0.95);
    }

    [Fact]
    public async Task ADefaultChangeForAnotherRoleDoesNotInterruptCapture()
    {
        using var directory = new TestDirectory();
        var devices = new FakeDevices();
        using var service = new SystemAudioCaptureService(directory.Path, null, devices);
        await service.StartAsync();

        devices.Raise(new AudioEndpointChange(AudioEndpointChangeKind.DefaultChanged, "speakers"));
        devices.Raise(new AudioEndpointChange(AudioEndpointChangeKind.DefaultChanged, "monitor"));
        await Task.Delay(200);
        using var audio = await service.StopAsync();

        Assert.Equal(["speakers"], devices.Opened);
        Assert.False(SystemAudioRouteRecoveryPolicy.ShouldRotate(
            "speakers", new AudioEndpointChange(AudioEndpointChangeKind.DefaultChanged, "speakers")));
        Assert.True(SystemAudioRouteRecoveryPolicy.ShouldRotate(
            "speakers", new AudioEndpointChange(AudioEndpointChangeKind.StateChanged, "speakers", DeviceState.Unplugged)));
    }

    [Fact]
    public async Task ReconnectingFollowsTheRestartedAppInTheSameTrack()
    {
        using var directory = new TestDirectory();
        var devices = new FakeDevices();
        using var service = new SystemAudioCaptureService(directory.Path, null, devices);
        var start = await service.StartAsync(41);
        Assert.Equal(SystemAudioCaptureMode.ProcessTreeLoopback, start.Mode);
        devices.Current.Deliver(Tone(0.2));

        await service.ReconnectAsync(42);
        devices.Current.Deliver(Tone(0.2));
        using var audio = await service.StopAsync();

        Assert.Equal(["pid:41", "pid:42"], devices.Opened);
        Assert.Equal(1, audio.RouteSegmentCount);
    }

    [Fact]
    public async Task AnAppThatCannotBeRecordedAloneFallsBackWithTheDisclosure()
    {
        using var directory = new TestDirectory();
        var devices = new FakeDevices { ProcessFails = true };
        using var service = new SystemAudioCaptureService(directory.Path, null, devices);
        var start = await service.StartAsync(41);

        Assert.Equal(SystemAudioCaptureMode.EndpointLoopback, start.Mode);
        Assert.Equal(SystemAudioCaptureService.MeetingAppAudioFallbackWarning, start.Warning);
        await service.CancelAsync();
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void ASilentRouteMovesToTheOutputThatIsPlayingOnlyUntilItHasBeenHeard()
    {
        var watchdog = new SystemAudioRouteWatchdog(followsProcess: false, TimeSpan.Zero);
        IReadOnlyList<string> headset = ["headset"];
        Assert.Equal(SystemAudioRouteAction.Keep, watchdog.Check("speakers", headset, TimeSpan.FromSeconds(2)));
        Assert.Equal(SystemAudioRouteAction.Keep, watchdog.Check("speakers", headset, TimeSpan.FromSeconds(6)));
        Assert.Equal(SystemAudioRouteAction.Keep, watchdog.Check("speakers", [], TimeSpan.FromSeconds(8)));
        Assert.Equal(SystemAudioRouteAction.Keep, watchdog.Check("speakers", headset, TimeSpan.FromSeconds(10)));
        Assert.Equal(SystemAudioRouteAction.Keep, watchdog.Check("speakers", headset, TimeSpan.FromSeconds(12)));
        Assert.Equal(SystemAudioRouteAction.UseAudibleEndpoint, watchdog.Check("speakers", headset, TimeSpan.FromSeconds(14)));

        var heard = new SystemAudioRouteWatchdog(followsProcess: true, TimeSpan.Zero);
        heard.NoteSignal();
        for (var second = 30; second < 60; second += 2)
        {
            Assert.Equal(SystemAudioRouteAction.Keep, heard.Check("pid:4", headset, TimeSpan.FromSeconds(second)));
        }
    }

    [Fact]
    public void ARestartedMeetingAppIsFollowedByName()
    {
        var running = new Dictionary<int, string> { [10] = "ms-teams", [11] = "chrome" };
        var follower = new MeetingAppFollower(10, id => running.GetValueOrDefault(id),
            name => running.Where(process => process.Value == name).Select(process => process.Key).ToList());
        Assert.Null(follower.RestartedProcessId());
        running.Remove(10);
        Assert.Null(follower.RestartedProcessId());
        running[27] = "ms-teams";
        Assert.Equal(27, follower.RestartedProcessId());
        Assert.Null(follower.RestartedProcessId());
    }

    private static MeetingAlignedTrack NewTrack(TestDirectory directory, Action<float[], long, bool> delivered) => new(
        () => directory.File("system.wav"),
        new AlignedTrackOutput(delivered, exception => throw exception, () => { }, () => true),
        startedAt: 0,
        TicksPerSecond);

    private static byte[] Tone(double seconds)
    {
        var frames = (int)(48000 * seconds);
        var samples = new float[frames * 2];
        for (var frame = 0; frame < frames; frame++)
        {
            samples[frame * 2] = samples[(frame * 2) + 1] = (float)(0.3 * Math.Sin(2 * Math.PI * 440 * frame / 48000));
        }
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private sealed class DriveState
    {
        public bool IsFull { get; set; }
    }

    private sealed class LimitedFile(string path, DriveState drive) : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (drive.IsFull) throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            base.Write(buffer, offset, count);
        }
    }

    private sealed class FakeDevices : ISystemAudioDevices
    {
        public event Action<AudioEndpointChange>? EndpointChanged;
        public string DefaultId { get; set; } = "speakers";
        public bool ProcessFails { get; init; }
        public List<string> Opened { get; } = [];
        public FakeSource Current { get; private set; } = new(false);

        public void Raise(AudioEndpointChange change) => EndpointChanged?.Invoke(change);
        public ProcessLoopbackCapability InspectProcess(int? processId) => new(true, true, true, "");
        public SystemCaptureRoute OpenProcess(int processId) => Open($"pid:{processId}", ProcessFails);
        public SystemCaptureRoute OpenEndpoint(string? deviceId = null) => Open(deviceId ?? DefaultId, false);
        public string? DefaultEndpointId() => DefaultId;
        public IReadOnlyList<string> AudibleEndpointIds() => [];
        public void Dispose() { }

        private SystemCaptureRoute Open(string id, bool fails)
        {
            Opened.Add(id);
            Current = new FakeSource(fails);
            return new SystemCaptureRoute(Current, id, id);
        }
    }

    private sealed class FakeSource(bool fails) : ISystemCaptureSource
    {
        public WaveFormat WaveFormat => DeviceFormat;
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped { add { } remove { } }
        public void Deliver(byte[] audio) => DataAvailable?.Invoke(this, new WaveInEventArgs(audio, audio.Length));
        public Task StartAsync(CancellationToken cancellationToken) =>
            fails ? Task.FromException(new NotSupportedException()) : Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public void Dispose() { }
    }
}
