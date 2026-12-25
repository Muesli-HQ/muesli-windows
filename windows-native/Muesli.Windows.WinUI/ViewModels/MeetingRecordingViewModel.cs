using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class MeetingRecordingViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan ReconnectFeedback = TimeSpan.FromSeconds(2.5);

    private readonly IMeetingLiveSurface _meeting;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action _showLiveTranscript;
    private string? _loadedMeetingId;
    private string? _lastMeetingId;
    private bool _loading;
    private bool _wasActive;
    private bool _isSwitchingAudio;
    private CancellationTokenSource? _notesDebounce;
    private CancellationTokenSource? _titleDebounce;

    public MeetingRecordingViewModel(IMeetingLiveSurface meeting, IUiDispatcher dispatcher, Action showLiveTranscript)
    {
        _meeting = meeting;
        _dispatcher = dispatcher;
        _showLiveTranscript = showLiveTranscript;
        _meeting.Changed += OnMeetingChanged;
        Refresh();
    }

    public event EventHandler<string?>? Finished;

    private void OnMeetingChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(Refresh);

    public void Dispose()
    {
        _meeting.Changed -= OnMeetingChanged;
        CommitTitle();
        _notesDebounce?.Cancel();
        if (CanEditNotes && !IsBusy && !_meeting.AreNotesSaved) SaveRecordingNotes();
    }

    public IMeetingLiveSurface Meeting => _meeting;

    [ObservableProperty] public partial MeetingRecordingPhase Phase { get; private set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string Disclosure { get; private set; } = "";
    [ObservableProperty] public partial string Notice { get; private set; } = "";
    [ObservableProperty] public partial string ManualNotes { get; set; } = "";
    [ObservableProperty] public partial string NotesSaveStatus { get; private set; } = "Saved";
    [ObservableProperty] public partial bool ShowLiveTab { get; set; }
    [ObservableProperty] public partial bool IsSourceMissing { get; private set; }
    [ObservableProperty] public partial bool IsReconnecting { get; private set; }
    [ObservableProperty] public partial MeetingAudioWarning? AudioWarning { get; private set; }
    [ObservableProperty] public partial string TemplateName { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<MeetingParticipant> People { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<RecordingFolderOption> FolderOptions { get; private set; } = [];
    [ObservableProperty] public partial RecordingFolderOption? SelectedFolder { get; set; }

    public bool IsActive => Phase != MeetingRecordingPhase.Idle;
    public bool IsRecording => Phase == MeetingRecordingPhase.Recording;
    public bool IsPaused => Phase == MeetingRecordingPhase.Paused;
    public bool IsPreparing => Phase == MeetingRecordingPhase.Preparing;
    public bool IsProcessing => Phase == MeetingRecordingPhase.Processing;
    public bool NeedsAttention => Phase == MeetingRecordingPhase.NeedsAttention;
    public bool ShowsControls => MeetingRecordingPhases.ShowsControls(Phase);
    public bool ShowsTimer => IsRecording;
    public bool ShowsResume => IsPaused || NeedsAttention;
    public bool ShowsNotes => !ShowLiveTab;
    public bool ShowsAudioWarning => AudioWarning is not null && ShowsControls;
    public bool ShowsReconnect => AudioWarning?.CanReconnect == true;
    public bool ShowsSourceMissing => IsSourceMissing && ShowsControls;
    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);
    public string AudioWarningText => AudioWarning?.Message ?? "";
    public string ReconnectLabel => IsReconnecting ? "Reconnecting…" : "Reconnect audio";
    public string StatusLabel => MeetingRecordingPhases.StatusLabel(Phase, _meeting.ProcessingStage);
    public string AccessibleStatus => MeetingRecordingPhases.AccessibleStatus(Phase, _meeting.ProcessingStage);
    public string TemplateLabel => $"Template: {TemplateName}";
    public DateTime StartedAt => _meeting.StartedAt;

    private bool IsBusy => _meeting.Flags.IsBusy;
    private bool IsEditable => ShowsControls && _meeting.MeetingId is not null;
    public bool CanEditNotes => IsEditable;
    public bool CanEditTitle => IsEditable;
    public bool CanChooseTemplate => IsEditable && !NeedsAttention && !IsBusy;
    public bool CanStop => ShowsControls && !IsBusy && !_isSwitchingAudio;
    public bool CanPause => IsRecording && !IsBusy && !_isSwitchingAudio;
    public bool CanResume => ShowsResume && !IsBusy && !_isSwitchingAudio;
    public bool CanReconnect => IsRecording && !IsBusy && !IsReconnecting;
    public bool CanRecordScreen => IsRecording && !IsBusy && _meeting.CanRecordScreen;
    public bool CanCancelStart => IsPreparing && _meeting.CanCancelStart;

    partial void OnShowLiveTabChanged(bool value) => OnPropertyChanged(nameof(ShowsNotes));
    partial void OnNoticeChanged(string value) => OnPropertyChanged(nameof(HasNotice));
    partial void OnTemplateNameChanged(string value) => OnPropertyChanged(nameof(TemplateLabel));

    partial void OnIsSourceMissingChanged(bool value) => OnPropertyChanged(nameof(ShowsSourceMissing));

    partial void OnIsReconnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(ReconnectLabel));
        NotifyCommands();
    }

    partial void OnAudioWarningChanged(MeetingAudioWarning? value)
    {
        OnPropertyChanged(nameof(ShowsAudioWarning));
        OnPropertyChanged(nameof(ShowsReconnect));
        OnPropertyChanged(nameof(AudioWarningText));
    }

    partial void OnManualNotesChanged(string value)
    {
        if (_loading || !CanEditNotes) return;
        _meeting.UpdateNotesDraft(value);
        NotesSaveStatus = "Saving…";
        Debounce(ref _notesDebounce, SaveRecordingNotes);
    }

    partial void OnTitleChanged(string value)
    {
        if (_loading || !CanEditTitle) return;
        Debounce(ref _titleDebounce, CommitTitle);
    }

    partial void OnSelectedFolderChanged(RecordingFolderOption? value)
    {
        if (_loading || value is null) return;
        Attempt("Could not move the meeting", () => _meeting.SelectFolder(value.Id.Length == 0 ? null : value.Id));
    }

    private void Debounce(ref CancellationTokenSource? pending, Action action)
    {
        pending?.Cancel();
        pending = new CancellationTokenSource();
        _ = RunAfterPauseAsync(action, pending.Token);
    }

    private static async Task RunAfterPauseAsync(Action action, CancellationToken token)
    {
        try { await Task.Delay(SaveDelay, token); }
        catch (OperationCanceledException) { return; }
        action();
    }

    public void CommitTitle()
    {
        _titleDebounce?.Cancel();
        if (!CanEditTitle) return;
        var title = Title.Trim();
        if (title.Length == 0 || title == _meeting.Title) return;
        Attempt("Could not rename the meeting", () => _meeting.Rename(title));
    }

    public void RestoreEmptyTitle()
    {
        if (Title.Trim().Length > 0) return;
        _loading = true;
        Title = _meeting.Title;
        _loading = false;
    }

    private void SaveRecordingNotes()
    {
        if (!CanEditNotes) return;
        if (IsBusy)
        {
            Debounce(ref _notesDebounce, SaveRecordingNotes);
            return;
        }
        try
        {
            _meeting.SaveNotes(ManualNotes);
            NotesSaveStatus = "Saved";
        }
        catch (Exception exception) { NotesSaveStatus = $"Could not save notes: {exception.Message}"; }
    }

    public void SelectTemplate(string name) =>
        Attempt("Could not change the template", () =>
        {
            _meeting.SelectTemplate(name);
            TemplateName = _meeting.Template;
        });

    public bool AddPerson(string name, string? email) =>
        Attempt("Could not update people", () =>
        {
            _meeting.AddPerson(name, email);
            People = _meeting.People;
        });

    public void RemovePerson(string personId) =>
        Attempt("Could not update people", () =>
        {
            _meeting.RemovePerson(personId);
            People = _meeting.People;
        });

    public void LoadDetails()
    {
        _loading = true;
        People = _meeting.People;
        FolderOptions = MeetingRecordingFolders.Options(_meeting.Folders);
        var folderId = _meeting.FolderId ?? "";
        SelectedFolder = FolderOptions.FirstOrDefault(option => option.Id == folderId) ?? FolderOptions[0];
        _loading = false;
    }

    private bool Attempt(string failure, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception exception)
        {
            Notice = $"{failure}: {exception.Message}";
            return false;
        }
    }

    [RelayCommand] private void DismissNotice() => Notice = "";

    [RelayCommand] private void KeepRecording() => _meeting.KeepRecording();

    [RelayCommand(CanExecute = nameof(CanCancelStart))]
    private void CancelStart()
    {
        _meeting.CancelStart();
        CancelStartCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand] private void ShowLiveTranscript() => _showLiveTranscript();

    [RelayCommand]
    private void DismissAudioWarning()
    {
        _meeting.DismissAudioWarning();
        AudioWarning = null;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopRecordingAsync(CancellationToken cancellationToken)
    {
        CommitTitle();
        try
        {
            Notice = "";
            await _meeting.StopAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Notice = "Saving was cancelled. The recording is kept and can be recovered from Meetings.";
        }
        catch (Exception exception)
        {
            Notice = $"Could not save the meeting: {exception.Message}";
        }
        finally { Refresh(); }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private Task DiscardRecordingAsync() =>
        RunAsync("Could not discard the recording", () => _meeting.DiscardAsync(!string.IsNullOrWhiteSpace(ManualNotes)));

    [RelayCommand(CanExecute = nameof(CanPause))]
    private Task PauseRecordingAsync() => RunAsync("Could not pause the recording", _meeting.PauseAsync);

    [RelayCommand(CanExecute = nameof(CanResume))]
    private Task ResumeRecordingAsync() => RunAsync("Could not resume the recording", _meeting.ResumeAsync);

    [RelayCommand(CanExecute = nameof(CanReconnect))]
    private async Task ReconnectAudioAsync()
    {
        _isSwitchingAudio = true;
        IsReconnecting = true;
        try
        {
            await RunAsync("Could not reconnect audio. The meeting is paused, so choose Resume to try again", async () =>
            {
                await _meeting.PauseAsync();
                await _meeting.ResumeAsync();
            });
            _isSwitchingAudio = false;
            NotifyCommands();
            await Task.Delay(ReconnectFeedback);
        }
        finally
        {
            _isSwitchingAudio = false;
            IsReconnecting = false;
            Refresh();
        }
    }

    private async Task RunAsync(string failure, Func<Task> action)
    {
        try
        {
            Notice = "";
            await action();
        }
        catch (Exception exception) { Notice = $"{failure}: {exception.Message}"; }
        finally { Refresh(); }
    }

    private void Refresh()
    {
        Phase = MeetingRecordingPhases.Next(Phase, _meeting.Flags);
        if (_meeting.MeetingId is { } id)
        {
            _lastMeetingId = id;
            if (id != _loadedMeetingId) Load(id);
        }
        else if (_loadedMeetingId is null && IsActive)
        {
            _loading = true;
            Title = _meeting.Title;
            _loading = false;
        }
        if (!IsProcessing || TemplateName.Length == 0) TemplateName = _meeting.Template;
        if (IsActive) Disclosure = MeetingRecordingPhases.Disclosure(Phase, _meeting.CaptureStatus);
        IsSourceMissing = _meeting.IsSourceMissing;
        if (!IsReconnecting) AudioWarning = _meeting.AudioWarnings.Observe(_meeting.MeetingId, _meeting.Capture, _meeting.LiveSnapshot);
        NotifyState();

        var active = IsActive;
        if (_wasActive && !active)
        {
            var saved = _lastMeetingId is { } last && _meeting.FindMeeting(last) is not null ? last : null;
            Finished?.Invoke(this, saved);
        }
        _wasActive = active;
    }

    private void Load(string id)
    {
        _loadedMeetingId = id;
        _loading = true;
        Title = _meeting.Title;
        ManualNotes = _meeting.ManualNotes;
        _loading = false;
        ShowLiveTab = false;
        NotesSaveStatus = "Saved";
        if (_meeting.AreNotesSaved) return;
        NotesSaveStatus = "Saving…";
        Debounce(ref _notesDebounce, SaveRecordingNotes);
    }

    private void NotifyState()
    {
        foreach (var name in StateProperties) OnPropertyChanged(name);
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanChooseTemplate));
        OnPropertyChanged(nameof(CanReconnect));
        OnPropertyChanged(nameof(CanRecordScreen));
        StopRecordingCommand.NotifyCanExecuteChanged();
        DiscardRecordingCommand.NotifyCanExecuteChanged();
        PauseRecordingCommand.NotifyCanExecuteChanged();
        ResumeRecordingCommand.NotifyCanExecuteChanged();
        ReconnectAudioCommand.NotifyCanExecuteChanged();
        CancelStartCommand.NotifyCanExecuteChanged();
    }

    private static readonly string[] StateProperties =
    [
        nameof(IsActive), nameof(IsRecording), nameof(IsPaused), nameof(IsPreparing), nameof(IsProcessing), nameof(NeedsAttention),
        nameof(ShowsControls), nameof(ShowsTimer), nameof(ShowsResume), nameof(ShowsAudioWarning), nameof(ShowsSourceMissing),
        nameof(CanEditNotes), nameof(CanEditTitle), nameof(StatusLabel), nameof(AccessibleStatus), nameof(StartedAt)
    ];
}

public sealed record RecordingFolderOption(string Id, string DisplayName, string ParentSuffix, string AccessibleName);

internal static class MeetingRecordingFolders
{
    public static IReadOnlyList<RecordingFolderOption> Options(IReadOnlyList<PersistedMeetingFolder> folders)
    {
        var names = folders.GroupBy(folder => folder.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
        var options = new List<RecordingFolderOption> { new("", "No folder", "", "No folder") };
        foreach (var node in MeetingFolderHierarchy.Flatten(folders))
        {
            var parent = node.Depth > 0 && node.Folder.ParentId is { } parentId && names.TryGetValue(parentId, out var name) ? name : null;
            options.Add(new RecordingFolderOption(
                node.Folder.Id,
                node.Folder.Name,
                parent is null ? "" : $"in {parent}",
                parent is null ? node.Folder.Name : $"{node.Folder.Name}, in {parent}"));
        }
        return options;
    }
}
