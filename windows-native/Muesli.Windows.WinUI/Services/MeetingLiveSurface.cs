using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

public interface IMeetingLiveSurface
{
    event EventHandler? Changed;

    MeetingRuntimeFlags Flags { get; }
    string ProcessingStage { get; }
    bool IsSourceMissing { get; }
    string? MeetingId { get; }
    string Title { get; }
    DateTime StartedAt { get; }
    MeetingCaptureSnapshot Capture { get; }
    string CaptureStatus { get; }
    LiveTranscriptSnapshot? LiveSnapshot { get; }
    MeetingAudioWarningTracker AudioWarnings { get; }
    string LiveTranscript { get; }
    string LiveTranscriptPrefix { get; }
    string PreviousNotes { get; }
    string ManualNotes { get; }
    bool AreNotesSaved { get; }
    IReadOnlyList<string> TemplateNames { get; }
    string Template { get; }
    IReadOnlyList<PersistedMeetingFolder> Folders { get; }
    string? FolderId { get; }
    IReadOnlyList<MeetingParticipant> People { get; }
    bool CanRecordScreen { get; }
    bool CanCancelStart { get; }

    PersistedMeeting? FindMeeting(string meetingId);
    void Rename(string title);
    void UpdateNotesDraft(string notes);
    void SaveNotes(string notes);
    void SelectTemplate(string name);
    void SelectFolder(string? folderId);
    void AddPerson(string name, string? email);
    void RemovePerson(string personId);
    void DismissAudioWarning();
    void KeepRecording();
    void CancelStart();
    Task PauseAsync();
    Task ResumeAsync();
    Task StopAsync(CancellationToken cancellationToken);
    Task DiscardAsync(bool hasNotes);
}

public static class MeetingLiveSurfaces
{
    private static IMeetingLiveSurface? _runtime;

#if DEBUG
    public static IMeetingLiveSurface? Preview { get; set; }

    public static IMeetingLiveSurface Current => Preview ?? Runtime;
#else
    public static IMeetingLiveSurface Current => Runtime;
#endif

    public static IMeetingLiveSurface Runtime => _runtime ??= new MeetingRuntimeSurface(App.Meetings, App.Library);
}

public sealed class MeetingRuntimeSurface(WinUiMeetingContext meetings, WinUiLibraryContext library) : IMeetingLiveSurface
{
    private (string MeetingId, string Title)? _renamed;

    public event EventHandler? Changed
    {
        add => meetings.Changed += value;
        remove => meetings.Changed -= value;
    }

    public MeetingRuntimeFlags Flags => new(
        meetings.IsRecording, meetings.IsPaused, meetings.IsBusy, meetings.IsStarting, meetings.FinalizationFailed);

    public string ProcessingStage => meetings.ProcessingStage;
    public bool IsSourceMissing => meetings.IsSourceMissing;
    public string? MeetingId => meetings.ActiveMeetingId;
    public string Title => _renamed is { } renamed && renamed.MeetingId == meetings.ActiveMeetingId ? renamed.Title : meetings.ActiveTitle;
    public DateTime StartedAt => meetings.StartedAt;
    public MeetingCaptureSnapshot Capture => meetings.CaptureSnapshot;
    public string CaptureStatus => meetings.CaptureStatus;
    public LiveTranscriptSnapshot? LiveSnapshot => meetings.LatestLiveSnapshot;
    public MeetingAudioWarningTracker AudioWarnings => meetings.AudioWarnings;
    public string LiveTranscript => meetings.LiveTranscript;
    public string LiveTranscriptPrefix => meetings.LiveTranscriptPrefix;
    public string PreviousNotes => meetings.PreviousMeetingNotes;
    public string ManualNotes => meetings.ManualNotes;
    public bool AreNotesSaved => meetings.AreNotesSaved;
    public IReadOnlyList<string> TemplateNames => meetings.TemplateNames;
    public string Template => meetings.RecordingTemplate;
    public IReadOnlyList<PersistedMeetingFolder> Folders => library.History.LoadMeetingFolders();
    public string? FolderId => meetings.ActiveMeetingId is { } id ? library.FindMeeting(id)?.FolderId : null;

    public IReadOnlyList<MeetingParticipant> People => meetings.ActiveMeetingId is { } id
        ? MeetingParticipants.Load(library.Profile.RootDirectory, id)
        : [];

    public bool CanRecordScreen => App.ScreenRecording.IsAvailable && MeetingId is not null;
    public bool CanCancelStart => meetings.CanCancelStart;

    public PersistedMeeting? FindMeeting(string meetingId) => library.FindMeeting(meetingId);

    public void Rename(string title)
    {
        var meeting = Draft();
        var renamed = MeetingNotesComposer.ApplyManualTitle(meeting, title);
        if (ReferenceEquals(renamed, meeting)) return;
        library.SaveMeeting(renamed);
        _renamed = (renamed.Id, renamed.Title);
    }

    public void UpdateNotesDraft(string notes) => meetings.UpdateManualNotesDraft(notes);
    public void SaveNotes(string notes) => meetings.SaveManualNotes(notes);
    public void SelectTemplate(string name) => meetings.SelectRecordingTemplate(name);

    public void DismissAudioWarning() => meetings.DismissAudioWarning();

    public void SelectFolder(string? folderId)
    {
        var meeting = Draft();
        if (meeting.FolderId != folderId) library.SaveMeeting(meeting with { FolderId = folderId });
    }

    public void AddPerson(string name, string? email) =>
        MeetingParticipants.Add(library.Profile.RootDirectory, RequireMeetingId(), name, email);

    public void RemovePerson(string personId) =>
        MeetingParticipants.Remove(library.Profile.RootDirectory, RequireMeetingId(), personId);

    public void KeepRecording() => meetings.KeepRecording();
    public void CancelStart() => meetings.CancelStart();
    public Task PauseAsync() => meetings.PauseAsync();
    public Task ResumeAsync() => meetings.ResumeAsync();
    public Task StopAsync(CancellationToken cancellationToken) => meetings.StopAndSaveAsync(cancellationToken);
    public Task DiscardAsync(bool hasNotes) => meetings.ConfirmAndDiscardAsync(App.Dialogs, hasNotes);

    private PersistedMeeting Draft()
    {
        var id = RequireMeetingId();
        if (library.FindMeeting(id) is { } saved) return saved;
        meetings.EnsureDraftSaved();
        return library.FindMeeting(id) ?? throw new InvalidOperationException("The meeting could not be saved yet. Try again.");
    }

    private string RequireMeetingId() =>
        meetings.ActiveMeetingId ?? throw new InvalidOperationException("This meeting is no longer recording.");
}
