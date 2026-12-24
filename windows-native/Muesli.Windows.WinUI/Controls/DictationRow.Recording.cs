using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class DictationRow
{
    private void ShowRecording()
    {
        _recordingPath = Item is { } item ? App.Dictation.Recordings.Find(item.Id) : null;
        if (_recordingPath is not null)
        {
            FindName(nameof(Player));
            FindName(nameof(RecordingActions));
            Player.DurationMs = Item!.DurationMs;
        }

        if (Player is null) return;
        Player.RecordingPath = _recordingPath;
        Player.Visibility = RecordingActions.Visibility = Visible(_recordingPath is not null);
        ShowRetranscription();
    }

    private void ShowRetranscription()
    {
        if (RecordingActions is null || Item is not { } item) return;
        var running = App.Dictation.RetranscribingId == item.Id;
        RetranscribeProgress.Visibility = Visible(running);
        RetranscribeButton.Visibility = Visible(!running);
        RetranscribeButton.IsEnabled = App.Dictation.CanRetranscribe;
    }

    private void OnDictationChanged(object? sender, EventArgs e)
    {
        if (_recordingPath is not null) App.UiDispatcher.TryEnqueue(ShowRetranscription);
    }

    private void Retranscribe_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout menu) return;
        menu.Items.Clear();
        foreach (var model in App.Dictation.RetranscriptionModels())
        {
            var choice = new MenuFlyoutItem { Text = model.DisplayName };
            choice.Click += (_, _) => Retranscribe(model);
            menu.Items.Add(choice);
        }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuFlyoutItem { Text = "Download a local model in Models", IsEnabled = false });
    }

    private async void Retranscribe(TranscriptionModelDefinition model)
    {
        if (Item is not { } item) return;
        try
        {
            var choice = await App.Dialogs.ConfirmAsync(
                "The new transcript replaces this history entry when transcription succeeds. You can replay the original recording again.",
                "Replace this transcript?",
                $"Retranscribe with {model.DisplayName}",
                "Cancel");
            if (choice == AppDialogChoice.Primary) await App.Dictation.RetranscribeAsync(item.Id, model.Id);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var reason = DictationFailureText.Reason(exception, model.DisplayName);
            await App.Dialogs.ShowWarningAsync(
                exception is DictationRecoveryException ? reason : $"The recording is still available. {reason}",
                "Recovery needs attention");
        }
    }

    private void CancelRetranscribe_Click(object sender, RoutedEventArgs e) => App.Dictation.CancelRetranscription();

    private void ShowRecording_Click(object sender, RoutedEventArgs e)
    {
        if (_recordingPath is { } path) DictationRecoveryPrompts.Reveal(path);
    }
}
