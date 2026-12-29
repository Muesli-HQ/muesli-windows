using Microsoft.Windows.AppLifecycle;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI;

public partial class App
{
    private bool _deleteLibraryOnClose;

    /// <summary>
    /// Deletes the whole library from Settings. Every service holds the library open, so the app closes
    /// the way Quit does, deletes it once nothing uses it, and starts again with an empty one.
    /// </summary>
    public static ILibraryDeletion LibraryDeletion { get; } = new ShellLibraryDeletion();

    private sealed class ShellLibraryDeletion : ILibraryDeletion
    {
        public string? ReasonNotNow()
        {
            if (Meetings.IsRecording || Meetings.IsPaused) return "Stop or cancel the current meeting recording before deleting your library.";
            if (Meetings.IsBusy) return "Wait for the current meeting operation to finish before deleting your library.";
            if (Meetings.HasNotesInProgress) return "Wait for the meeting notes to finish before deleting your library.";
            return Library.ReasonNotDeletable();
        }

        public async Task<string?> DeleteAndRestartAsync()
        {
            var app = (App)Current;
            if (app._exiting) return "Muesli is already closing.";
            // The confirmation was open for as long as the user liked, so ask again.
            if (ReasonNotNow() is { } reason) return reason;
            app._exiting = true;
            try
            {
                await LibraryDeletionSteps.RunAsync(
                    confirm: () =>
                    {
                        Library.ConfirmDeletion();
                        app._deleteLibraryOnClose = true;
                        app._log.Info("The user confirmed deleting the library.");
                    },
                    stopWork:
                    [
                        () => Dictation.IsRecording || Dictation.IsBusy ? Dictation.CancelAsync() : Task.CompletedTask,
                        () => { MeetingChat?.Stop(); return Task.CompletedTask; },
                        Meetings.PreserveForShutdownAsync
                    ],
                    report: exception => app._log.Error("Something could not be stopped before deleting the library; closing anyway.", exception),
                    close: ((MainWindow)Window).CloseForExit);
                return null;
            }
            finally
            {
                app._exiting = false;
            }
        }
    }

    /// <summary>Closes the library as the app exits, deleting it first if the user asked for that.</summary>
    private void CloseLibrary()
    {
        if (!_deleteLibraryOnClose)
        {
            Library.Dispose();
            return;
        }

        LibraryEraseResult result;
        try
        {
            result = Library.DisposeAndErase();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Error("The library deletion was interrupted.", exception);
            ShowSystemWarning($"Muesli could not finish deleting your library. {exception.Message} It asks again the next time it starts.");
            return;
        }

        _log.Info($"Library deletion. completed={result.Completed} deleted={result.DeletedFiles} failed={result.FailedPaths.Count} othersRemain={result.OthersRemain}");
        if (!result.Completed || result.OthersRemain) ShowSystemWarning(result.Message);
        _restartAfterClose = result.Completed;
    }

    private bool _restartAfterClose;

    private void RestartIfRequested()
    {
        if (!_restartAfterClose) return;
        // Ends this process when it succeeds; it only returns with the reason it could not.
        var failure = AppInstance.Restart("");
        _log.Info($"Restart after deleting the library was not possible. reason={failure}");
        ShowSystemWarning("Your Muesli library was deleted. Start Muesli again to begin a new one.");
    }

    /// <summary>
    /// Asks again about a deletion that was interrupted. Nothing is deleted at startup without this
    /// answer, and No is the default.
    /// </summary>
    private static bool AskToDeleteTheRest(LibraryStartupResult unfinished)
    {
        const uint yesNo = 0x4, warning = 0x30, secondIsDefault = 0x100;
        const int yes = 6;
        var keeping = File.Exists(unfinished.DatabasePath)
            ? "Choose No to keep what is left and open it."
            : "Your history is already gone. Choose No to leave the remaining files where they are and close Muesli.";
        return ShowSystemMessage(
            $"{unfinished.Message}\n\nDelete the rest permanently? This cannot be undone. Files that Muesli did not create are kept.\n\n{keeping}",
            yesNo | warning | secondIsDefault) == yes;
    }

    /// <summary>A plain system dialog, for when no Muesli window is there to show one.</summary>
    private static void ShowSystemWarning(string message)
    {
        const uint ok = 0x0, warning = 0x30;
        ShowSystemMessage(message, ok | warning);
    }

    private static int ShowSystemMessage(string message, uint type)
    {
        const uint setForeground = 0x10000, topMost = 0x40000;
        return MessageBoxW(IntPtr.Zero, message, MuesliDevSlot.Current is { } slot ? $"Muesli ({slot})" : "Muesli", type | setForeground | topMost);
    }
}
