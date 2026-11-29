using Muesli.Windows.Services;
using Windows.Media.Control;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// Pauses media through the Windows global media transport controls (the sessions shown in the
/// volume flyout). Unlike a play/pause media key, each session reports whether it is playing, so a
/// paused player is never started and only the sessions Muesli paused are resumed.
/// </summary>
public sealed class WinUiMediaPlaybackControl : IMediaPlaybackControl
{
    public async Task<IReadOnlyList<object>> PausePlayingAsync()
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
        var paused = new List<object>();
        foreach (var session in manager.GetSessions())
        {
            if (session.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
            if (await session.TryPauseAsync().AsTask().ConfigureAwait(false)) paused.Add(session.SourceAppUserModelId);
        }
        return paused;
    }

    public async Task ResumeAsync(IReadOnlyList<object> paused)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
        var ids = paused.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var session in manager.GetSessions())
        {
            if (!ids.Contains(session.SourceAppUserModelId)) continue;
            // A player that is playing again (the user resumed it meanwhile) is left alone.
            if (session.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) continue;
            await session.TryPlayAsync().AsTask().ConfigureAwait(false);
        }
    }
}
