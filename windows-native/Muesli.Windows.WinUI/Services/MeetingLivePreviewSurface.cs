#if DEBUG
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

public sealed class MeetingLivePreviewSurface : IMeetingLiveSurface
{
    public const string PreviewId = "preview-meeting";

    private static readonly string[] SampleLines =
    [
        "Sample line one from the other side of the call.",
        "Sample reply from your microphone.",
        "This synthetic sentence is longer, so you can see how a bubble wraps when someone speaks for a while without a pause.",
        "Short sample.",
        "Another synthetic reply that shows your own bubbles on the right."
    ];

    private readonly string _state;
    private readonly List<MeetingParticipant> _people = [new("1", "Sample Person", null), new("2", "sample@example.com", "sample@example.com")];

    public MeetingLivePreviewSurface(string state)
    {
        _state = state;
        Flags = state switch
        {
            "preparing" => new(false, false, true, true, false),
            "paused" => new(false, true, false, false, false),
            "finishing" => new(false, false, true, false, false),
            "failed" => new(false, true, false, false, true),
            _ => new(true, false, false, false, false)
        };
        Title = state is "long-title" or "long-transcript"
            ? "Preview: a deliberately long synthetic meeting title that cannot fit on one line at any supported window width"
            : "Preview: synthetic meeting";
        LiveSnapshot = Snapshot(state switch
        {
            "preparing" or "no-speech" or "audio-warning" => 0,
            "long-transcript" => 120,
            _ => 6
        });
        ManualNotes = state is "recording" ? "# Sample heading\n- Synthetic note one\n- Synthetic note two" : "";
        PreviousNotes = state is "resumed" ? "# Sample summary\n- Synthetic point from the earlier part of this meeting" : "";
    }

    public event EventHandler? Changed;

    public MeetingRuntimeFlags Flags { get; private set; }
    public string ProcessingStage => _state == "finishing" ? "Transcribing" : "";
    public bool IsSourceMissing { get; private set; }
    public string? MeetingId => _state == "preparing" ? null : PreviewId;
    public string Title { get; private set; }
    public DateTime StartedAt { get; } = DateTime.Now - TimeSpan.FromSeconds(754);

    public MeetingCaptureSnapshot Capture => new(
        Flags.IsPaused ? MeetingSessionState.RecoverableInterruption : MeetingSessionState.Recording,
        "preview", true, true,
        _state switch
        {
            "audio-warning" => ["System audio has been silent since the recording started; remote speakers may be missing."],
            "no-captions" => ["Live transcription could not start; retained audio will still be finalized locally."],
            _ => []
        },
        Flags.IsPaused, false);

    public string CaptureStatus => MeetingCaptureStatusFormatter.Describe(Capture);
    public LiveTranscriptSnapshot? LiveSnapshot { get; private set; }
    public string LiveTranscript => LiveSnapshot?.CommittedText ?? "";
    public string LiveTranscriptPrefix => "";
    public string PreviousNotes { get; }
    public string ManualNotes { get; private set; }
    public bool AreNotesSaved => true;
    public IReadOnlyList<string> TemplateNames => [.. MeetingSummaryService.BuiltInTemplateNames, "Sample custom template"];
    public string Template { get; private set; } = MeetingSummaryService.BuiltInTemplateNames[0];
    public IReadOnlyList<PersistedMeetingFolder> Folders { get; } = [new("a", "Sample folder"), new("b", "Nested sample", "a")];
    public string? FolderId { get; private set; }
    public IReadOnlyList<MeetingParticipant> People => [.. _people];
    public bool CanRecordScreen => MeetingId is not null;
    public bool CanCancelStart => Flags.IsStarting;

    public PersistedMeeting? FindMeeting(string meetingId) => null;
    public void Rename(string title) => Title = title;
    public void UpdateNotesDraft(string notes) => ManualNotes = notes;
    public void SaveNotes(string notes) => ManualNotes = notes;
    public void SelectTemplate(string name) => Template = name;
    public void SelectFolder(string? folderId) => FolderId = folderId;
    public void AddPerson(string name, string? email) => _people.Add(new(Guid.NewGuid().ToString("N"), name, email));
    public void RemovePerson(string personId) => _people.RemoveAll(person => person.Id == personId);

    public void KeepRecording() => Apply(Flags, sourceMissing: false);
    public void CancelStart() => Apply(default);
    public MeetingAudioWarningTracker AudioWarnings { get; } = new();
    public void DismissAudioWarning() => AudioWarnings.Dismiss();
    public Task PauseAsync() => Apply(new(false, true, false, false, false));
    public Task ResumeAsync() => Apply(new(true, false, false, false, false));
    public Task StopAsync(CancellationToken cancellationToken) => Apply(new(false, false, true, false, false));
    public Task DiscardAsync(bool hasNotes) => Apply(default);

    public void SpeakSample()
    {
        LiveSnapshot = Snapshot((LiveSnapshot?.Committed.Count ?? 0) + 1);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void LoseSource() => Apply(Flags, sourceMissing: true);

    private Task Apply(MeetingRuntimeFlags flags, bool? sourceMissing = null)
    {
        Flags = flags;
        IsSourceMissing = sourceMissing ?? IsSourceMissing;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private static LiveTranscriptSnapshot Snapshot(int lines) => new(
        [.. Enumerable.Range(0, lines).Select(index => new LiveTranscriptSegment(
            index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            index % 2 == 0 ? LiveTranscriptChannel.System : LiveTranscriptChannel.Microphone,
            index * 16000L, index * 16000L + 8000, $"{SampleLines[index % SampleLines.Length]} ({index + 1})"))],
        lines == 0 ? "" : "Synthetic words still being",
        "", 0, 0, 0, 0);
}
#endif
