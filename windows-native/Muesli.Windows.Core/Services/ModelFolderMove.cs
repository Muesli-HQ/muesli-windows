using System.Diagnostics;
using System.IO;

namespace Muesli.Windows.Services;

/// <summary>
/// Moves a finished model folder into place. Windows refuses to rename a folder while anything inside
/// it is open, whatever the permissions, and says "access denied". Files that were just written are
/// often open for a moment: an antivirus scan, or the Models page adding up the folder's size.
/// </summary>
internal static class ModelFolderMove
{
    private static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(15);

    public static async Task MoveAsync(
        string source, string destination, CancellationToken cancellationToken, TimeSpan? patience = null)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException &&
                Directory.Exists(source) && !Directory.Exists(destination))
            {
                if (Stopwatch.GetElapsedTime(started) >= (patience ?? DefaultPatience))
                {
                    throw new IOException(
                        "Another program, such as antivirus software, is using the model's files. Try again in a moment.",
                        exception);
                }
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }
}
