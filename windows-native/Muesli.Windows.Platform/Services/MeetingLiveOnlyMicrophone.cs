using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Muesli.Windows.Services;

internal sealed class MeetingLiveOnlyMicrophone : IDisposable
{
    private readonly WasapiCapture _capture;
    private readonly CaptureBufferPump _pump;
    private readonly StreamingPcmNormalizer _normalizer = new();
    private int _disposed;

    public MeetingLiveOnlyMicrophone(string? deviceName)
    {
        using var enumerator = new MMDeviceEnumerator();
        _capture = new WasapiCapture(PickDevice(enumerator, deviceName)) { ShareMode = AudioClientShareMode.Shared };
        _pump = new CaptureBufferPump(Consume, exception => Faulted?.Invoke(exception));
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
    }

    public event Action<MeetingAudioMetrics>? MetricsAvailable;
    public event Action<LivePcmSamplesEventArgs>? PcmSamplesAvailable;
    public event Action<Exception>? Faulted;

    public void Start() => _capture.StartRecording();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        _pump.Discard();
        _ = Task.Run(() => AudioCaptureService.ContainEngineCallAsync(async () =>
        {
            _capture.StopRecording();
            await AudioCaptureService.WaitForCaptureThreadAsync(_capture).ConfigureAwait(false);
            _capture.Dispose();
        }));
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs args) => _pump.Offer(args.Buffer, args.BytesRecorded);

    private void OnRecordingStopped(object? sender, StoppedEventArgs args) =>
        Faulted?.Invoke(args.Exception ?? new InvalidOperationException("Microphone capture stopped unexpectedly."));

    private void Consume(byte[] buffer, int count)
    {
        var format = _capture.WaveFormat;
        MetricsAvailable?.Invoke(AudioBufferMetrics.Measure(MeetingAudioChannel.Microphone, buffer, count, format));
        var normalized = _normalizer.Convert(buffer, count, format);
        if (normalized.Samples.Length > 0)
        {
            PcmSamplesAvailable?.Invoke(new LivePcmSamplesEventArgs(
                LiveTranscriptChannel.Microphone,
                normalized.Samples,
                normalized.StartSample));
        }
    }

    internal static MMDevice PickDevice(MMDeviceEnumerator enumerator, string? deviceName) =>
        AudioCaptureService.IsSystemDefault(deviceName)
            ? DefaultCaptureEndpointPolicy.Resolve(enumerator)
            : enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                  .FirstOrDefault(device => device.FriendlyName.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
              ?? DefaultCaptureEndpointPolicy.Resolve(enumerator);
}

internal static class MicrophoneMuteState
{
    public static bool IsMuted(string? deviceName)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = MeetingLiveOnlyMicrophone.PickDevice(enumerator, deviceName);
            return device.AudioEndpointVolume.Mute || device.AudioEndpointVolume.MasterVolumeLevelScalar <= 0;
        }
        catch
        {
            return false;
        }
    }
}
