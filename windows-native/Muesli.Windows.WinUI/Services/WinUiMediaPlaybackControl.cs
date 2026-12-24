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
            try
            {
                if (session.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
                // The session itself, not its app id: one app can expose several sessions, and only
                // the ones paused here may be played again.
                if (await session.TryPauseAsync().AsTask().ConfigureAwait(false)) paused.Add(session);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A player closing mid-loop must not lose the sessions already paused before it.
            }
        }
        return paused;
    }

    public async Task ResumeAsync(IReadOnlyList<object> paused)
    {
        foreach (var session in paused.OfType<GlobalSystemMediaTransportControlsSession>())
        {
            try
            {
                // A player that is playing again (the user resumed it meanwhile) is left alone.
                if (session.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) continue;
                await session.TryPlayAsync().AsTask().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The player closed while dictating; there is nothing left to resume.
            }
        }
    }
}
