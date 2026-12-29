namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// The order in which the app goes from "delete my library" to closing. Stopping the meeting service cannot
/// be undone while the app runs, so it waits for the one step that can fail and leave the app open: writing
/// the confirmation into the library. After that the app always closes, because it must not go on using a
/// library that is marked for deletion.
/// </summary>
internal static class LibraryDeletionSteps
{
    /// <param name="confirm">Records the confirmation. If it throws, nothing else has happened or will.</param>
    /// <param name="stopWork">What to stop before closing. One that fails is reported and does not hold up the rest.</param>
    public static async Task RunAsync(Action confirm, IReadOnlyList<Func<Task>> stopWork, Action<Exception> report, Action close)
    {
        confirm();
        foreach (var stop in stopWork)
        {
            try
            {
                await stop();
            }
            catch (Exception exception)
            {
                report(exception);
            }
        }

        close();
    }
}
