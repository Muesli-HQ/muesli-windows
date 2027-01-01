using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

internal enum TranscriptResummaryAction { None, Configure, Regenerate }

/// <summary>
/// Owns the non-visual meeting-document workflows that need a bounded lifetime: playback,
/// transcript editing, safe candidate-based retranscription, summaries, and speaker aliases.
/// </summary>
public sealed class WinUiMeetingDetailContext : IDisposable
{
    private readonly WinUiLibraryContext _library;
    private readonly WinUiSettingsContext _settings;
    private readonly NativeTranscriptionClient _transcription;
    private readonly TranscriptEditService _transcriptEdits;
    private readonly CaptureStorageService _captureStorage;
    private readonly MeetingRecordingPlaybackService _playback = new();
    private readonly AppLogService _log = new();
    private int _disposed;

    public WinUiMeetingDetailContext(WinUiLibraryContext library, WinUiSettingsContext settings)
    {
        _library = library;
        _settings = settings;
        _transcription = new NativeTranscriptionClient(settings.Load().FinalMeetingModelId);
        var candidates = new RetranscriptionCandidateStore(RetranscriptionDirectory(library.Profile));
        _captureStorage = new CaptureStorageService(library.Profile.CaptureDirectory);
        _transcriptEdits = new TranscriptEditService(
            new LibraryTranscriptMeetingStore(library.History),
            candidates,
            new NativeMeetingRetranscriptionAsr(_transcription),
            new AppLogTranscriptEditDiagnostics(_log),
            captureStorage: _captureStorage);
        _playback.StateChanged += (_, args) => PlaybackChanged?.Invoke(this, args);
    }

    /// <summary>Where re-transcription candidates and internal summary freshness markers are kept.</summary>
    internal static string RetranscriptionDirectory(Muesli.Windows.Core.Profiles.IMuesliProfilePaths profile) =>
        Path.Combine(profile.DataDirectory, "retranscription");

    public event EventHandler<MeetingPlaybackStateChangedEventArgs>? PlaybackChanged;

    public MeetingPlaybackState PlaybackState => _playback.State;
    public TimeSpan PlaybackPosition => _playback.Position;
    public TimeSpan PlaybackDuration => _playback.Duration;
    public IReadOnlyList<double> WaveformPeaks => _playback.WaveformPeaks;

    public IReadOnlyList<MeetingPlaybackTrack> GetTracks(PersistedMeeting meeting) =>
        MeetingRecordingPlaybackService.SelectTracks(
            meeting.MicrophoneAudioPath,
            meeting.SystemAudioPath,
            meeting.SourcePath);

    public Task LoadTrackAsync(MeetingPlaybackTrack track, CancellationToken cancellationToken = default) =>
        _playback.LoadAsync(track, cancellationToken);

    public void Play() => _playback.Play();
    public void Pause() => _playback.Pause();
    public void Stop() => _playback.Stop();
    public void Seek(TimeSpan position) => _playback.Seek(position);

    public TranscriptEditResult SaveTranscript(PersistedMeeting meeting, string transcript)
    {
        var begin = _transcriptEdits.BeginTranscriptEdit(meeting.Id);
        if (!begin.Succeeded || begin.Session is null) return begin;
        return _transcriptEdits.SaveTranscriptEdit(begin.Session, transcript ?? "");
    }

    /// <summary>Whether the transcript changed after this meeting's notes were generated.</summary>
    public bool AreNotesStale(string meetingId)
    {
        try { return _transcriptEdits.IsGeneratedNotesStale(meetingId); }
        catch (ArgumentException) { return false; } // An id that cannot name a file has no reminder.
    }

    /// <summary>Why the meeting cannot be transcribed again, or null when it can.</summary>
    public string? WhyCannotRetranscribe(PersistedMeeting meeting) =>
        TranscriptEditService.WhyCannotRetranscribe(meeting, _captureStorage);

    // Windows has always stored manual notes separately. No combined Mac document to migrate.
    internal static bool UsesSeparateNotes(PersistedMeeting meeting) =>
        meeting.SessionState == MeetingSessionState.Completed;

    internal (bool IsReady, string Name, string Disclosure) DescribeNotesProvider()
    {
        var settings = _settings.Load();
        var provider = (settings.MeetingSummaryProvider ?? "").Trim().ToLowerInvariant();
        var remote = SummaryProviderDisclosure.LeavesMachine(
            provider, settings.OllamaEndpoint, settings.LmStudioEndpoint, settings.CustomLlmEndpoint, settings.OllamaModel);
        return (
            !MeetingSummaryService.IsModelProvider(provider) || SummaryProviderReadiness.CanUse(settings, provider),
            SummaryProviderDisclosure.For(provider).DisplayName,
            remote ? SummaryProviderDisclosure.DisclosureFor(
                provider, settings.OllamaEndpoint, settings.LmStudioEndpoint, settings.CustomLlmEndpoint, settings.OllamaModel) : "");
    }

    internal async Task<TranscriptResummaryAction> ConfirmTranscriptResummaryAsync(
        TranscriptEditResult edit, IAppDialogService dialogs, CancellationToken cancellationToken)
    {
        if (!edit.Succeeded || !edit.AppliedToMeeting || !edit.RequestsResummary ||
            edit.Meeting is not { } meeting || !UsesSeparateNotes(meeting))
            return TranscriptResummaryAction.None;

        // Match the macOS structured-notes check. A raw transcript fallback is not a summary.
        var notes = meeting.Summary?.Trim().ReplaceLineEndings("\n");
        if (string.IsNullOrEmpty(notes) || notes.Equals("## Raw Transcript", StringComparison.OrdinalIgnoreCase) ||
            notes.StartsWith("## Raw Transcript\n", StringComparison.OrdinalIgnoreCase))
            return TranscriptResummaryAction.None;

        var provider = DescribeNotesProvider();
        var action = provider.IsReady ? "Re-summarize" : $"Configure {provider.Name} in Settings…";
        var message = provider.IsReady
            ? "Your transcript edits may change the generated notes. Re-summarize now to update them from the edited transcript."
            : $"Your transcript edits were saved. Configure {provider.Name} to regenerate notes. Existing notes are kept.";
        if (provider.IsReady && provider.Disclosure.Length > 0) message += "\n\n" + provider.Disclosure;

        var answer = await dialogs.ConfirmAsync(message, "Re-summarize Notes?", action, "Not Now", cancellationToken);
        if (answer != AppDialogChoice.Primary || cancellationToken.IsCancellationRequested ||
            Volatile.Read(ref _disposed) != 0) return TranscriptResummaryAction.None;
        if (!provider.IsReady) return TranscriptResummaryAction.Configure;

        // A response belongs to the saved edit, not a newer transcript or summary.
        var current = _library.FindMeeting(meeting.Id);
        if (current?.Transcript != meeting.Transcript || current?.Summary != meeting.Summary ||
            provider != DescribeNotesProvider()) return TranscriptResummaryAction.None;
        return TranscriptResummaryAction.Regenerate;
    }

    /// <summary>
    /// Generates notes from the saved transcript and saves them if the meeting is still the one they
    /// were written from. A failed or overtaken run leaves the notes and the internal freshness marker alone.
    /// </summary>
    public async Task<SummaryGenerationResult> GenerateSummaryAsync(
        PersistedMeeting meeting,
        string templateName,
        CancellationToken cancellationToken = default)
    {
#if MUESLI_STORE
        using var activity = StoreUpdates.Policy.TryEnterWork();
        if (activity is null) throw new InvalidOperationException("Microsoft Store update in progress.");
#endif
        // The stored copy, not the page's: it is what the result is checked against before it is saved.
        meeting = _library.FindMeeting(meeting.Id) ?? throw new InvalidOperationException("The meeting no longer exists.");
        var normalized = MeetingSummaryService.NormalizeTemplateName(templateName);
        var settings = _settings.Load() with { MeetingSummaryTemplate = normalized };
        var custom = _library.History.LoadMeetingTemplates().FirstOrDefault(template =>
            string.Equals(template.Name, normalized, StringComparison.OrdinalIgnoreCase));
        if (custom is not null)
        {
            settings = settings with { MeetingSummaryPromptOverride = custom.Prompt };
        }

        var result = await MeetingSummaryService.CreateSummaryResultAsync(
            meeting.Transcript,
            meeting.Title,
            settings,
            cancellationToken,
            manualNotes: meeting.ManualNotes,
            previousMeetingNotes: _library.Predecessor(meeting.Id) is { } predecessor ? MeetingContinuation.CarriedNotes(predecessor) : null);
        // Out-of-date notes from the chosen provider are not replaced by the simpler local ones when
        // that provider fails: the user asked for a refresh of the existing summary.
        if (result.UsedLocalFallback && !string.IsNullOrWhiteSpace(meeting.Summary) && AreNotesStale(meeting.Id))
        {
            throw new InvalidOperationException(
                $"the selected provider was unavailable ({result.SafeFailureReason ?? "provider-error"}). Your existing notes were kept.");
        }
        var generatedTitle = await MeetingSummaryService.CreateTitleAsync(meeting, settings, cancellationToken);
        var outcome = _transcriptEdits.CommitRegeneratedNotes(
            meeting, result.Summary, normalized, generatedTitle, updated => _library.UpdateMeeting(updated), cancellationToken);
        return outcome switch
        {
            NotesRefreshOutcome.Saved => result,
            NotesRefreshOutcome.MeetingChanged => throw new InvalidOperationException(
                "the meeting changed while they were being written. The newer text was kept. Generate the notes again to include it."),
            NotesRefreshOutcome.NoNotes => throw new InvalidOperationException("the provider returned no text. Your existing notes were kept."),
            _ => throw new InvalidOperationException("The meeting no longer exists.")
        };
    }

    public async Task<RetranscriptionResult> RetranscribeAsync(
        string meetingId,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
#if MUESLI_STORE
        using var activity = StoreUpdates.Policy.TryEnterWork();
        if (activity is null) throw new InvalidOperationException("Microsoft Store update in progress.");
#endif
        await _transcription.SwitchModelAsync(_settings.Load().FinalMeetingModelId, cancellationToken);
        return await _transcriptEdits.RetranscribeAsync(meetingId, progress, cancellationToken);
    }

    public RetranscriptionResult? RecoverCandidate(string meetingId)
    {
        var candidate = _transcriptEdits.GetPendingCandidate(meetingId);
        return candidate is null ? null : _transcriptEdits.RecoverInFlight(meetingId);
    }

    public RetranscriptionResult AcceptCandidate(string meetingId, string candidateId) =>
        _transcriptEdits.AcceptCandidate(meetingId, candidateId);

    public RetranscriptionResult RejectCandidate(string meetingId, string candidateId) =>
        _transcriptEdits.RejectCandidate(meetingId, candidateId);

    public PersistedMeeting SaveSpeakerAlias(PersistedMeeting meeting, string source, string replacement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(replacement);
        var aliases = new Dictionary<string, string>(meeting.SpeakerAliases, StringComparer.Ordinal)
        {
            [source.Trim()] = replacement.Trim()
        };
        var updated = meeting with { SpeakerAliases = aliases };
        if (!_library.UpdateMeeting(updated))
        {
            throw new InvalidOperationException("The meeting no longer exists.");
        }
        return updated;
    }

    public PersistedMeeting DeleteSpeakerAlias(PersistedMeeting meeting, string source)
    {
        var aliases = new Dictionary<string, string>(meeting.SpeakerAliases, StringComparer.Ordinal);
        aliases.Remove(source);
        var updated = meeting with { SpeakerAliases = aliases };
        if (!_library.UpdateMeeting(updated))
        {
            throw new InvalidOperationException("The meeting no longer exists.");
        }
        return updated;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _playback.Dispose();
        _transcriptEdits.Dispose();
        _transcription.Dispose();
    }
}
