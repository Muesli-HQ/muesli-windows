using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed partial class FailedDictationRow(FailedDictation recording, string audioPath) : ObservableObject
{
    public Guid Id => recording.Id;
    public string Title => HistoryFormat.DateAndTime(recording.StartedAt.LocalDateTime);
    public string FailureMessage => recording.FailureMessage;
    public string PartialTranscript => recording.PartialTranscript ?? "";
    public bool HasPartialTranscript => PartialTranscript.Length > 0;
    public string AudioPath => audioPath;
    public int DurationMs => (int)Math.Round(recording.DurationSeconds * 1000);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDiscard), nameof(ShowsActions))]
    public partial bool IsRetrying { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDiscard))]
    public partial bool CanRetry { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandGlyph), nameof(ExpandName))]
    public partial bool IsExpanded { get; set; }

    public bool ShowsActions => !IsRetrying;
    public bool CanDiscard => !IsRetrying;
    public string ExpandGlyph => IsExpanded ? "\uE70D" : "\uE76C";
    public string ExpandName => $"{(IsExpanded ? "Hide" : "Show")} the recording from {Title}";
}

public partial class FailedDictationsViewModel : ObservableObject, IDisposable
{
    private readonly WinUiDictationContext _dictation;
    private readonly IAppDialogService _dialogs;
    private readonly IClipboardService _clipboard;
    private readonly IUiDispatcher _dispatcher;

    public FailedDictationsViewModel(
        WinUiDictationContext dictation, IAppDialogService dialogs, IClipboardService clipboard, IUiDispatcher dispatcher)
    {
        _dictation = dictation;
        _dialogs = dialogs;
        _clipboard = clipboard;
        _dispatcher = dispatcher;
        _dictation.Changed += OnDictationChanged;
        Update();
    }

    public ObservableCollection<FailedDictationRow> Items { get; } = [];

    [ObservableProperty]
    public partial bool HasItems { get; private set; }

    public void Dispose() => _dictation.Changed -= OnDictationChanged;

    [RelayCommand]
    private void Toggle(FailedDictationRow row) => row.IsExpanded = !row.IsExpanded;

    [RelayCommand]
    private Task RetryAsync(FailedDictationRow row) => DictationRecoveryPrompts.RetryAsync(row.Id);

    [RelayCommand]
    private void CancelRetry() => _dictation.Recovery.CancelRetry();

    [RelayCommand]
    private void ShowInFolder(FailedDictationRow row) => DictationRecoveryPrompts.Reveal(row.AudioPath);

    [RelayCommand]
    private async Task CopyTranscriptAsync(FailedDictationRow row)
    {
        try { await _clipboard.SetTextAsync(row.PartialTranscript); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await _dialogs.ShowWarningAsync(WinUiClipboardService.DescribeFailure(exception), "Could not copy the transcript");
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DiscardAsync(FailedDictationRow row)
    {
        var choice = await _dialogs.ConfirmDestructiveAsync(
            "The recording and its available transcript will be deleted from this PC.",
            "Discard this failed recording?",
            "Discard recording",
            "Cancel");
        if (choice != AppDialogChoice.Primary) return;
        try { _dictation.DiscardFailedDictation(row.Id); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or DictationRecoveryException)
        {
            await _dialogs.ShowWarningAsync(exception.Message, "Recording could not be discarded");
        }
    }

    private void OnDictationChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(Update);

    private void Update()
    {
        var recovery = _dictation.Recovery;
        var recordings = recovery.Items;
        foreach (var gone in Items.Where(row => recordings.All(recording => recording.Id != row.Id)).ToList()) Items.Remove(gone);
        for (var index = 0; index < recordings.Count; index++)
        {
            var recording = recordings[index];
            if (index >= Items.Count || Items[index].Id != recording.Id)
                Items.Insert(index, new FailedDictationRow(recording, recovery.Store.AudioPath(recording.Id)));
            Items[index].IsRetrying = recording.Id == recovery.RetryingId;
            Items[index].CanRetry = _dictation.CanRetryRecovery;
        }

        HasItems = Items.Count > 0;
    }
}
