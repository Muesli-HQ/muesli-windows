using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Muesli.Windows.Services;

internal interface ISystemCaptureSource : IDisposable
{
    WaveFormat WaveFormat { get; }
    event EventHandler<WaveInEventArgs>? DataAvailable;
    event EventHandler<StoppedEventArgs>? RecordingStopped;
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();
}

internal sealed record SystemCaptureRoute(
    ISystemCaptureSource Source,
    string DeviceId,
    string DeviceName);

internal interface ISystemAudioDevices : IDisposable
{
    event Action<AudioEndpointChange>? EndpointChanged;
    ProcessLoopbackCapability InspectProcess(int? processId);
    SystemCaptureRoute OpenProcess(int processId);
    SystemCaptureRoute OpenEndpoint(string? deviceId = null);
    string? DefaultEndpointId();
    IReadOnlyList<string> AudibleEndpointIds();
}

internal sealed class WindowsSystemAudioDevices : ISystemAudioDevices
{
    private const float AudiblePeak = 0.001f;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly NotificationClient _notifications;

    public WindowsSystemAudioDevices()
    {
        _notifications = new NotificationClient(this);
        _enumerator.RegisterEndpointNotificationCallback(_notifications);
    }

    public event Action<AudioEndpointChange>? EndpointChanged;

    public ProcessLoopbackCapability InspectProcess(int? processId) => WindowsProcessLoopbackSupport.Inspect(processId);

    public SystemCaptureRoute OpenProcess(int processId) =>
        new(new ProcessCaptureSource(processId), $"pid:{processId}", "Target process tree");

    public SystemCaptureRoute OpenEndpoint(string? deviceId = null)
    {
        var device = deviceId is null ? DefaultRenderDevice() : _enumerator.GetDevice(deviceId);
        return new SystemCaptureRoute(new EndpointCaptureSource(device), device.ID, device.FriendlyName);
    }

    public string? DefaultEndpointId()
    {
        try
        {
            return DefaultRenderDevice().ID;
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<string> AudibleEndpointIds()
    {
        try
        {
            return _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Select(device => (device.ID, Peak: Peak(device)))
                .Where(endpoint => endpoint.Peak >= AudiblePeak)
                .OrderByDescending(endpoint => endpoint.Peak)
                .Select(endpoint => endpoint.ID)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public void Dispose()
    {
        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(_notifications);
        }
        catch
        {
        }
        _enumerator.Dispose();
    }

    private static float Peak(MMDevice device)
    {
        try
        {
            return device.AudioMeterInformation.MasterPeakValue;
        }
        catch
        {
            return 0;
        }
    }

    private MMDevice DefaultRenderDevice()
    {
        try
        {
            return _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications);
        }
        catch
        {
            return _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
    }

    private sealed class EndpointCaptureSource : ISystemCaptureSource
    {
        private readonly WasapiLoopbackCapture _capture;

        public EndpointCaptureSource(MMDevice device)
        {
            _capture = new WasapiLoopbackCapture(device);
            _capture.DataAvailable += ForwardData;
            _capture.RecordingStopped += ForwardStopped;
        }

        public WaveFormat WaveFormat => _capture.WaveFormat;
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _capture.StartRecording();
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            _capture.StopRecording();
            return AudioCaptureService.WaitForCaptureThreadAsync(_capture);
        }

        public void Dispose()
        {
            _capture.DataAvailable -= ForwardData;
            _capture.RecordingStopped -= ForwardStopped;
            _capture.Dispose();
        }

        private void ForwardData(object? sender, WaveInEventArgs args) => DataAvailable?.Invoke(this, args);
        private void ForwardStopped(object? sender, StoppedEventArgs args) => RecordingStopped?.Invoke(this, args);
    }

    private sealed class ProcessCaptureSource : ISystemCaptureSource
    {
        private readonly WindowsProcessLoopbackCapture _capture;

        public ProcessCaptureSource(int processId)
        {
            _capture = new WindowsProcessLoopbackCapture(processId);
            _capture.DataAvailable += ForwardData;
            _capture.RecordingStopped += ForwardStopped;
        }

        public WaveFormat WaveFormat => _capture.WaveFormat;
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public Task StartAsync(CancellationToken cancellationToken) => _capture.StartAsync(cancellationToken);
        public Task StopAsync() => _capture.StopAsync();

        public void Dispose()
        {
            _capture.DataAvailable -= ForwardData;
            _capture.RecordingStopped -= ForwardStopped;
            _capture.Dispose();
        }

        private void ForwardData(object? sender, WaveInEventArgs args) => DataAvailable?.Invoke(this, args);
        private void ForwardStopped(object? sender, StoppedEventArgs args) => RecordingStopped?.Invoke(this, args);
    }

    private sealed class NotificationClient(WindowsSystemAudioDevices owner) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) =>
            owner.EndpointChanged?.Invoke(new AudioEndpointChange(AudioEndpointChangeKind.StateChanged, deviceId, newState));
        public void OnDeviceAdded(string pwstrDeviceId) =>
            owner.EndpointChanged?.Invoke(new AudioEndpointChange(AudioEndpointChangeKind.Added, pwstrDeviceId));
        public void OnDeviceRemoved(string deviceId) =>
            owner.EndpointChanged?.Invoke(new AudioEndpointChange(AudioEndpointChangeKind.Removed, deviceId));
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow is DataFlow.Render or DataFlow.All)
            {
                owner.EndpointChanged?.Invoke(new AudioEndpointChange(AudioEndpointChangeKind.DefaultChanged, defaultDeviceId));
            }
        }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
