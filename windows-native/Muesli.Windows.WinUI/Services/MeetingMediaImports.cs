using System.Runtime.InteropServices;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Windows.Storage.Pickers;

namespace Muesli.Windows.WinUI.Services;

public sealed class MeetingMediaImports
{
    private readonly WinUiMeetingContext _meetings;
    private readonly IAppDialogService _dialogs;
    private CancellationTokenSource? _running;
    private MeetingImportItem? _current;

    private MeetingMediaImports(WinUiMeetingContext meetings, IAppDialogService dialogs)
    {
        _meetings = meetings;
        _dialogs = dialogs;
        _meetings.Changed += (_, _) => ReportNotesStage();
    }

    public static MeetingMediaImports Shared => field ??= new(App.Meetings, App.Dialogs);

    public event EventHandler? Changed;

    public event EventHandler? MeetingSaved;

    public bool IsRunning => _running is not null;

    public bool IsCancelling => _running?.IsCancellationRequested == true;

    public string Title => _current?.FileName ?? "Importing";

    public string Status { get; private set; } = "";

    public double Percent { get; private set; }

    public bool IsIndeterminate { get; private set; } = true;

    public string? UnreadFailure { get; private set; }

    public void ForgetFailure() => UnreadFailure = null;

    public static async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            CommitButtonText = "Import"
        };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        foreach (var extension in MediaImportFormats.SupportedExtensions) picker.FileTypeFilter.Add(extension);
        return (await picker.PickMultipleFilesAsync()).Select(file => file.Path).ToList();
    }

    public async Task<MeetingImportBatch?> RunAsync(IReadOnlyList<string> paths, string? folderId)
    {
        if (IsRunning || paths.Count == 0) return null;
        UnreadFailure = null;
        MeetingImportBatch batch;
        using (var cancellation = new CancellationTokenSource())
        {
            _running = cancellation;
            try
            {
                batch = await MeetingImportBatch.RunAsync(
                    paths, (item, token) => ImportAsync(item, folderId, token), cancellation.Token);
            }
            finally
            {
                _running = null;
                _current = null;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        if (!batch.WasCancelled && batch.FailureMessage is { } failure) await ShowFailureAsync(batch, failure);
        return batch;
    }

    public void Cancel()
    {
        if (_running is not { IsCancellationRequested: false } running) return;
        running.Cancel();
        Status = MeetingImportProgressMapper.Cancelling(Percent).Label;
        IsIndeterminate = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<string> ImportAsync(MeetingImportItem item, string? folderId, CancellationToken cancellationToken)
    {
        _current = item;
        Show(MeetingImportProgressMapper.Map(MeetingImportStage.Preparing, null));
        var progress = new Progress<TranscriptionProgress>(report =>
        {
            if (ReferenceEquals(_current, item) && !IsCancelling && _meetings.ProcessingStage.Length == 0)
                Show(MeetingImportProgressMapper.Map(MeetingImportProgressMapper.From(report.Stage), report.Fraction));
        });
        var meeting = await _meetings.ImportAsync(item.Path, progress, cancellationToken, folderId);
        MeetingSaved?.Invoke(this, EventArgs.Empty);
        return meeting.Id;
    }

    private void ReportNotesStage()
    {
        if (_current is null || IsCancelling || _meetings.ProcessingStage.Length == 0) return;
        var stage = _meetings.ProcessingStage == MeetingProcessingStages.Label(MeetingProcessingStage.Cleaning)
            ? MeetingImportStage.CleaningUp
            : MeetingImportStage.GeneratingNotes;
        Show(MeetingImportProgressMapper.Map(stage, null));
    }

    private void Show(MeetingImportProgress progress)
    {
        if (_current is not { } item) return;
        Status = item.ProgressLabel(progress.Label);
        Percent = item.OverallPercent(progress.Percent);
        IsIndeterminate = progress.IsIndeterminate;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task ShowFailureAsync(MeetingImportBatch batch, string message)
    {
        try
        {
            await _dialogs.ShowWarningAsync(
                message, batch.MeetingIds.Count == 0 ? "Import Failed" : "Some Files Couldn’t Be Imported");
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            UnreadFailure = message;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
