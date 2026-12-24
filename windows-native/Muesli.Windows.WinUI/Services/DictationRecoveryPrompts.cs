using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Windows.ApplicationModel.Core;

namespace Muesli.Windows.WinUI.Services;

public static class DictationRecoveryPrompts
{
    private const string PartialTranscriptNote = "The available transcript is saved with the recording. Text already inserted has been left in place.";

    public static void ShowFailure(DictationFailedException failure, bool textWasInserted) => App.UiDispatcher.TryEnqueue(async () =>
    {
        var saved = failure.RecordingIsSaved;
        if (!saved && !failure.NeedsRestart || App.Dictation.IsRecording) return;
        var details = !saved
            ? failure.Reason
            : failure.NeedsRestart
            ? $"{failure.Reason} Retry the recording from Dictations after the restart."
            : failure.Recovery is null
                ? $"{failure.Reason} The original recording was kept at {failure.KeptRecordingPath}."
                : $"{failure.Reason} Retry with your selected local model to save the text to Dictations. " +
                  "The recording stays on this PC until it is recovered or discarded.";
        if (saved && (textWasInserted || failure.Recovery?.PartialTranscript is not null)) details += $" {PartialTranscriptNote}";
        var primary = failure.NeedsRestart ? "Restart Muesli" : failure.Recovery is not null ? "Retry" : "";
        switch (await ShowAsync(saved ? "Dictation failed. Your recording is saved." : "Dictation failed", details, primary, saved ? "Show recording" : "", "Later"))
        {
            case ContentDialogResult.Primary when failure.NeedsRestart:
                await RestartAsync();
                break;
            case ContentDialogResult.Primary when failure.Recovery is { } record:
                await RetryAsync(record.Id);
                break;
            case ContentDialogResult.Secondary:
                Reveal(RecordingPath(failure));
                break;
        }
    });

    public static async Task RetryAsync(Guid id)
    {
        var result = await App.Dictation.RetryFailedDictationAsync(id);
        switch (result.Outcome)
        {
            case DictationRetryOutcome.Recovered:
                if (await ShowAsync(result.Message, result.Text ?? "", "Copy text", "", "Done") == ContentDialogResult.Primary)
                    await App.Clipboard.SetTextAsync(result.Text ?? "");
                break;
            case DictationRetryOutcome.Cancelled:
                break;
            default:
                if (await ShowAsync("Recovery needs attention", result.Message, result.NeedsRestart ? "Restart Muesli" : "", "", "OK") == ContentDialogResult.Primary)
                    await RestartAsync();
                break;
        }
    }

    public static void Reveal(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    private static string RecordingPath(DictationFailedException failure) => failure.Recovery is { } record
        ? App.Dictation.Recovery.Store.AudioPath(record.Id)
        : failure.KeptRecordingPath!;

    private static async Task RestartAsync()
    {
        var failure = await CoreApplication.RequestRestartAsync("");
        if (failure is not AppRestartFailureReason.RestartPending)
            await ShowAsync("Muesli could not restart itself", "Quit Muesli from the tray icon, then open it again.", "", "", "OK");
    }

    private static async Task<ContentDialogResult> ShowAsync(string title, string message, string primary, string secondary, string close)
    {
        if (App.Window is MainWindow window) window.ShowDashboard("dictations");
        if (App.Window.Content is not FrameworkElement owner) return ContentDialogResult.None;
        var dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            RequestedTheme = Themes.ThemeBrushes.CurrentTheme,
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            },
            PrimaryButtonText = primary,
            SecondaryButtonText = secondary,
            CloseButtonText = close,
            DefaultButton = primary.Length > 0 ? ContentDialogButton.Primary : ContentDialogButton.Close,
        };
        try
        {
            return await dialog.ShowInTurnAsync();
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException)
        {
            new AppLogService().Info("A dictation recovery message was not shown because another dialog was open.");
            return ContentDialogResult.None;
        }
    }
}
