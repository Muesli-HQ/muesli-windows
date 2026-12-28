using NAudio.CoreAudioApi;

namespace Muesli.Windows.Services;

internal static class MicrophoneFormatChange
{
    // Windows SDK mmdeviceapi.h. Ignore unrelated notifications such as endpoint volume.
    private static readonly PropertyKey DeviceFormat = new(new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), 0);
    private static readonly PropertyKey OemFormat = new(new Guid("e4870e26-3cc5-4cd2-ba46-ca0a9a70ed04"), 3);
    private static readonly PropertyKey DisableSystemEffects = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 5);

    public static bool Invalidates(string? preparedId, string changedId, PropertyKey key) =>
        (preparedId is null || string.Equals(preparedId, changedId, StringComparison.OrdinalIgnoreCase)) &&
        (key.Equals(DeviceFormat) || key.Equals(OemFormat) || key.Equals(DisableSystemEffects));
}

internal enum MicrophoneStartupAction { None, Reopen, Fail }

/// <summary>
/// One attempt to obtain the first dictation buffer. A silent buffer counts. The audio callback
/// and timeout compete for the same transition so a late callback cannot write to a retired file.
/// </summary>
internal sealed class MicrophoneStartup(bool retry = false)
{
    public const int TimeoutMilliseconds = 1000;
    private const int Waiting = 0, Receiving = 1, Expired = 2;
    private int _state;

    public bool HasAudio => Volatile.Read(ref _state) == Receiving;
    public bool ExpiredWithoutAudio => Volatile.Read(ref _state) == Expired;

    public bool AcceptPacket(int byteCount) =>
        byteCount > 0 && (HasAudio || Interlocked.CompareExchange(ref _state, Receiving, Waiting) != Expired);

    // Called under the capture gate. Stop, cancel, or a subsequent dictation retires this attempt.
    public MicrophoneStartupAction OnTimeout(MicrophoneStartup? active)
    {
        if (!ReferenceEquals(this, active) ||
            Interlocked.CompareExchange(ref _state, Expired, Waiting) != Waiting)
        {
            return MicrophoneStartupAction.None;
        }

        return retry ? MicrophoneStartupAction.Fail : MicrophoneStartupAction.Reopen;
    }
}

public sealed class MicrophoneNoAudioException() : InvalidOperationException(UserMessage)
{
    public const string UserMessage = "Microphone failed to send audio. Check your input and try again.";
}
