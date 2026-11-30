namespace Muesli.Windows.Services;

/// <summary>Pauses and resumes media sessions (Windows global media transport controls).</summary>
public interface IMediaPlaybackControl
{
    /// <summary>Pauses every session that is playing and returns the ones it paused.</summary>
    Task<IReadOnlyList<object>> PausePlayingAsync();

    /// <summary>Resumes the given sessions, skipping any that are playing again or have closed.</summary>
    Task ResumeAsync(IReadOnlyList<object> paused);
}

/// <summary>The default output device's mute switch.</summary>
public interface ISystemOutputMute
{
    /// <summary>True when the default output is headphones or a headset, where nothing is changed.</summary>
    bool IsHeadphoneOutput();

    /// <summary>
    /// Mutes the default output if it is not muted already. Returns a token that restores exactly
    /// that change, or null when nothing was changed.
    /// </summary>
    object? Mute();

    /// <summary>Unmutes the device the token came from, if it is still muted.</summary>
    void Restore(object token);
}

/// <summary>
/// macOS <c>pause_media_during_dictation</c> and <c>mute_system_audio_during_dictation</c>. Only
/// what Muesli changed is put back: media that was already paused stays paused, a device that was
/// already muted stays muted. Neither applies on headphones, where nothing reaches the microphone,
/// or while a meeting records, whose loopback is capturing that audio on purpose.
/// Every call is serialized, so a dictation that starts while the previous restore is still
/// running cannot see half of it.
/// </summary>
public sealed class DictationAudioQuieting(IMediaPlaybackControl? media, ISystemOutputMute? output, Action<string, Exception>? report = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<object> _pausedMedia = [];
    private object? _muteToken;

    public async Task BeginAsync(bool pauseMedia, bool muteOutput, bool meetingActive)
    {
        if (meetingActive || (!pauseMedia && !muteOutput)) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool headphones;
            try { headphones = output?.IsHeadphoneOutput() ?? false; }
            catch (Exception exception) { report?.Invoke("Could not read the default output device.", exception); headphones = false; }
            if (headphones) return;

            if (pauseMedia && media is not null && _pausedMedia.Count == 0)
            {
                try { _pausedMedia = await media.PausePlayingAsync().ConfigureAwait(false); }
                catch (Exception exception) { report?.Invoke("Could not pause media for dictation.", exception); }
            }

            if (muteOutput && output is not null && _muteToken is null)
            {
                try { _muteToken = output.Mute(); }
                catch (Exception exception) { report?.Invoke("Could not mute system audio for dictation.", exception); }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Puts back whatever <see cref="BeginAsync"/> changed. Safe to call when nothing was.</summary>
    public async Task RestoreAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // The token is dropped only once the unmute lands, so a failed restore is retried by the
            // next stop or cancel instead of leaving the speakers muted for good.
            if (_muteToken is { } token)
            {
                try
                {
                    output?.Restore(token);
                    _muteToken = null;
                }
                catch (Exception exception) { report?.Invoke("Could not restore system audio after dictation.", exception); }
            }

            var paused = _pausedMedia;
            _pausedMedia = [];
            if (paused.Count > 0 && media is not null)
            {
                try { await media.ResumeAsync(paused).ConfigureAwait(false); }
                catch (Exception exception) { report?.Invoke("Could not resume media after dictation.", exception); }
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
