using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed record FailedDictationRow(FailedDictation Recording, bool IsRetrying, bool CanRetry)
{
    public Guid Id => Recording.Id;
    public string Title => Recording.StartedAt.LocalDateTime.ToString("ddd, MMM d, h:mm tt");
    public string DurationLabel => TimeSpan.FromSeconds(Recording.DurationSeconds).ToString(Recording.DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
    public string ModelLabel => Recording.ModelName;
    public string FailureMessage => Recording.FailureMessage;
    public string PartialTranscript => Recording.PartialTranscript ?? "";
    public bool HasPartialTranscript => PartialTranscript.Length > 0;
    public bool CanDiscard => !IsRetrying;
}

public partial class FailedDictationsViewModel : ObservableObject, IDisposable
{
    public const string Title = "Recordings to recover";
    public const string Description =
        "Failed recordings stay on this PC until recovered or discarded. Retry uses your selected local model and saves text to history.";
    public const string PartialTranscriptLabel = "Available transcript (may be incomplete)";

    private readonly WinUiDictationContext _dictation;
    private readonly IAppDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;

    public FailedDictationsViewModel(WinUiDictationContext dictation, IAppDialogService dialogs, IUiDispatcher dispatcher)
    {
        _dictation = dictation;
        _dialogs = dialogs;
        _dispatcher = dispatcher;
        _dictation.Changed += OnDictationChanged;
        Update();
    }

    [NotifyPropertyChangedFor(nameof(HasItems))]
    [ObservableProperty] public partial IReadOnlyList<FailedDictationRow> Items { get; private set; } = [];

    public bool HasItems => Items.Count > 0;

    public void Dispose() => _dictation.Changed -= OnDictationChanged;

    [RelayCommand]
    private Task RetryAsync(Guid id) => DictationRecoveryPrompts.RetryAsync(id);

    [RelayCommand]
    private void CancelRetry() => _dictation.Recovery.CancelRetry();

    [RelayCommand]
    private void ShowInFolder(Guid id) => DictationRecoveryPrompts.Reveal(_dictation.Recovery.Store.AudioPath(id));

    [RelayCommand]
    private async Task DiscardAsync(Guid id)
    {
        var choice = await _dialogs.ConfirmAsync(
            "The recording and its available transcript will be deleted from this PC.",
            "Discard this failed recording?",
            "Discard",
            "Cancel");
        if (choice != AppDialogChoice.Primary) return;
        try { _dictation.Recovery.Discard(id); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or DictationRecoveryException)
        {
            await _dialogs.ShowWarningAsync(exception.Message, "The recording was not discarded");
        }
    }

    private void OnDictationChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(Update);

    private void Update()
    {
        var retrying = _dictation.Recovery.RetryingId;
        var canRetry = _dictation.CanRetryRecovery;
        var rows = _dictation.Recovery.Items
            .Select(recording => new FailedDictationRow(recording, recording.Id == retrying, canRetry))
            .ToList();
        if (!rows.SequenceEqual(Items)) Items = rows;
    }
}
