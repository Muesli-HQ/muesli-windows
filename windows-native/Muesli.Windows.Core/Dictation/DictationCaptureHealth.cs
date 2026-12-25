namespace Muesli.Windows.Services;

public sealed class DictationCaptureException(Exception fault) : Exception(DictationCaptureHealth.NothingCaptured(fault), fault)
{
    public bool DiskIsFull => DictationFailureText.IsDiskFull(InnerException);
}

public static class DictationCaptureHealth
{
    public const string StillConnecting = "Microphone is still connecting. Wait before speaking.";
    public const string StillConnectingTitle = "Microphone is still connecting";
    public const string MicrophoneStopped = "Microphone stopped. Check it and try again.";
    public const string MicrophoneStoppedPartway = "Microphone stopped; only what it heard was transcribed.";
    public const string DiskFull = "Disk full. muesli could not save the recording.";
    public const string DiskFullPartway = "Disk full; the end of this dictation may be missing.";
    public static readonly TimeSpan SlowStartDelay = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan RouteChangeGrace = TimeSpan.FromMilliseconds(750);

    public static string NothingCaptured(Exception fault) =>
        DictationFailureText.IsDiskFull(fault) ? DiskFull : MicrophoneStopped;

    public static string? CapturedPartway(Exception? fault) => fault switch
    {
        null => null,
        _ when DictationFailureText.IsDiskFull(fault) => DiskFullPartway,
        _ => MicrophoneStoppedPartway
    };

    public static async Task WatchStartAsync(
        Task firstAudio,
        Action stillConnecting,
        Action connected,
        TimeSpan? slowAfter = null)
    {
        try
        {
            await firstAudio.WaitAsync(slowAfter ?? SlowStartDelay).ConfigureAwait(false);
            return;
        }
        catch (TimeoutException)
        {
            stillConnecting();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await firstAudio.ConfigureAwait(false);
            connected();
        }
        catch (OperationCanceledException)
        {
        }
    }
}
