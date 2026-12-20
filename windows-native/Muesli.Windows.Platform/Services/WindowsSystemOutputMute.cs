using NAudio.CoreAudioApi;

namespace Muesli.Windows.Services;

/// <summary>
/// Mutes the default playback device through Core Audio for <see cref="DictationAudioQuieting"/>.
/// Only the device's own mute switch is used, so its volume level is never touched.
/// </summary>
public sealed class WindowsSystemOutputMute : ISystemOutputMute
{
    // PKEY_AudioEndpoint_FormFactor; Headphones = 3, Headset = 5 (EndpointFormFactor).
    private static readonly PropertyKey FormFactorKey = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    public bool IsHeadphoneOutput()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = DefaultOutput(enumerator);
        if (device is null || !device.Properties.Contains(FormFactorKey)) return false;
        return device.Properties[FormFactorKey].Value is uint formFactor && formFactor is 3 or 5;
    }

    public object? Mute()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = DefaultOutput(enumerator);
        if (device is null) return null;
        var volume = device.AudioEndpointVolume;
        if (volume.Mute) return null;
        volume.Mute = true;
        return device.ID;
    }

    public void Restore(object token)
    {
        if (token is not string deviceId) return;
        using var enumerator = new MMDeviceEnumerator();
        MMDevice device;
        try { device = enumerator.GetDevice(deviceId); }
        catch (Exception) { return; } // Unplugged while dictating: there is nothing left to unmute.
        using (device)
        {
            if (device.State != DeviceState.Active) return;
            var volume = device.AudioEndpointVolume;
            if (volume.Mute) volume.Mute = false;
        }
    }

    private static MMDevice? DefaultOutput(MMDeviceEnumerator enumerator) =>
        enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : null;
}
