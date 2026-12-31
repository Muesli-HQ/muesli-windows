using System.Collections.Concurrent;
using System.IO;

namespace Muesli.Windows.Services;

/// <summary>
/// MTG-03 service slice: explicit transcript save/cancel with optimistic backup, and candidate-based
/// retranscription so failure or cancellation cannot destroy the prior transcript. The composition
/// root owns this service and the UI prompts for re-summarization when generated notes go stale.
/// </summary>
public sealed class TranscriptEditService : IDisposable
{
    public static readonly TimeSpan DefaultRetranscribeTimeout = TimeSpan.FromMinutes(10);

    private readonly ITranscriptMeetingStore _store;
    private readonly RetranscriptionCandidateStore _candidates;
    private readonly IMeetingRetranscriptionAsr? _asr;
    private readonly ITranscriptEditDiagnostics? _log;
    private readonly TimeProvider _time;
    private readonly TimeSpan _retranscribeTimeout;
    private readonly CaptureStorageService? _captureStorage;
    private readonly ConcurrentDictionary<string, InFlightRetranscribe> _flights = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TranscriptEditSession> _edits = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, object> MeetingMutationGates = new(StringComparer.Ordinal);
    private bool _disposed;

    public TranscriptEditService(
        ITranscriptMeetingStore store,
        RetranscriptionCandidateStore candidates,
        IMeetingRetranscriptionAsr? asr = null,
        ITranscriptEditDiagnostics? diagnostics = null,
        TimeProvider? time = null,
        TimeSpan? retranscribeTimeout = null,
        CaptureStorageService? captureStorage = null)
    {
        _store = store;
        _candidates = candidates;
        _asr = asr;
        _log = diagnostics;
        _time = time ?? TimeProvider.System;
        _retranscribeTimeout = retranscribeTimeout is { } timeout && timeout > TimeSpan.Zero
            ? timeout
            : DefaultRetranscribeTimeout;
        _captureStorage = captureStorage;
    }

    public TranscriptEditResult BeginTranscriptEdit(string meetingId)
    {
        ThrowIfDisposed();
        if (_flights.ContainsKey(meetingId) || IsScratchBusy(meetingId))
        {
            return EditBusy(meetingId, "Transcript editing is unavailable while a retranscription candidate is in progress or waiting to be accepted.");
        }

        var meeting = _store.Find(meetingId);
        if (meeting is null)
        {
            return EditNotFound(meetingId);
        }

        var session = new TranscriptEditSession
        {
            MeetingId = meeting.Id,
            OriginalTranscript = meeting.Transcript ?? "",
            HadGeneratedNotes = HasGeneratedNotes(meeting),
            ManualNotesSnapshot = meeting.ManualNotes ?? "",
            TitleIsManual = meeting.TitleIsManual,
            TitleSnapshot = meeting.Title ?? "",
            AliasesSnapshot = CloneAliases(meeting)
        };
        _edits[meetingId] = session;
        _log?.Info($"Transcript edit began. meetingId={meetingId}; backupChars={session.OriginalTranscript.Length}; generatedNotesPresent={session.HadGeneratedNotes}");
        return new TranscriptEditResult
        {
            Succeeded = true,
            Outcome = TranscriptEditOutcome.Unchanged,
            Status = "Editing transcript. Save to keep changes, or cancel to restore the previous transcript.",
            Meeting = Clone(meeting),
            Session = session
        };
    }

    public TranscriptEditResult SaveTranscriptEdit(TranscriptEditSession session, string editedTranscript)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(session);

        // The transcript and the reminder that its notes are out of date change together. Notes
        // generated from the earlier transcript cannot be saved between the two.
        lock (MeetingMutationGate(session.MeetingId))
        {
            return SaveTranscriptEditUnderGate(session, editedTranscript);
        }
    }

    private TranscriptEditResult SaveTranscriptEditUnderGate(TranscriptEditSession session, string editedTranscript)
    {
        var meeting = _store.Find(session.MeetingId);
        if (meeting is null)
        {
            _edits.TryRemove(session.MeetingId, out _);
            return EditNotFound(session.MeetingId);
        }

        if (_flights.ContainsKey(session.MeetingId) || IsScratchBusy(session.MeetingId))
        {
            return EditBusy(session.MeetingId, "Cannot save a transcript edit while a retranscription candidate is in progress or waiting to be accepted.", Clone(meeting));
        }

        var backup = session.OriginalTranscript ?? "";
        var edited = editedTranscript ?? "";
        // The editor shows speaker names in place of labels and may use other line endings. Saving
        // that text untouched is not an edit, so it neither rewrites the transcript nor dates the notes.
        if (SameTranscript(backup, edited) ||
            SameTranscript(SpeakerAliasService.Apply(backup, session.AliasesSnapshot), edited))
        {
            _edits.TryRemove(session.MeetingId, out _);
            return new TranscriptEditResult
            {
                Succeeded = true,
                AppliedToMeeting = false,
                Outcome = TranscriptEditOutcome.Unchanged,
                Status = "Transcript unchanged.",
                Meeting = Clone(meeting),
                Session = session
            };
        }

        var original = Clone(meeting);
        var updated = WithTranscript(meeting, edited);
        var requestsResummary = HasGeneratedNotes(meeting);
        var reminder = requestsResummary ? MarkStaleBeforeSave(session.MeetingId, "transcript-edit") : null;
        try
        {
            _store.Save(updated);
        }
        catch (Exception exception)
        {
            var restored = TryRestore(original);
            if (restored) UndoStaleMark(session.MeetingId, reminder);
            _log?.Error(
                $"Transcript save failed. meetingId={session.MeetingId}; restoredFromBackup={restored}",
                exception);
            return new TranscriptEditResult
            {
                Succeeded = false,
                AppliedToMeeting = false,
                Outcome = TranscriptEditOutcome.SaveFailed,
                Status = restored
                    ? "Transcript could not be saved. The previous transcript was restored."
                    : "Transcript could not be saved, and the previous transcript could not be rewritten. The on-disk meeting may be inconsistent.",
                Error = HonestException(exception),
                Meeting = restored ? Clone(original) : _store.Find(session.MeetingId) ?? Clone(original),
                Session = session,
                RestoredFromBackup = restored
            };
        }

        _edits.TryRemove(session.MeetingId, out _);
        _log?.Info(
            $"Transcript edit saved. meetingId={session.MeetingId}; fingerprint={AppLogService.SensitiveTextFingerprint(edited)}; requestsResummary={requestsResummary}; titleOwned={updated.TitleIsManual}");
        return new TranscriptEditResult
        {
            Succeeded = true,
            AppliedToMeeting = true,
            Outcome = TranscriptEditOutcome.Saved,
            Status = requestsResummary
                ? "Transcript saved. Generated notes may no longer match. Re-summarize to update them. Your written notes were not changed."
                : "Transcript saved.",
            Meeting = Clone(updated),
            Session = session,
            GeneratedNotesStale = requestsResummary,
            RequestsResummary = requestsResummary
        };
    }

    public TranscriptEditResult CancelTranscriptEdit(TranscriptEditSession session)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(session);

        _edits.TryRemove(session.MeetingId, out _);
        var meeting = _store.Find(session.MeetingId);
        if (meeting is null)
        {
            return EditNotFound(session.MeetingId);
        }

        var restored = WithTranscript(meeting, session.OriginalTranscript ?? "");
        if (!string.Equals(meeting.Transcript, session.OriginalTranscript, StringComparison.Ordinal))
        {
            // Cancel restores the backup even if a racing writer changed the store. Failure here
            // still reports cancellation rather than success.
            try
            {
                _store.Save(restored);
            }
            catch (Exception exception)
            {
                _log?.Error($"Transcript edit cancel could not rewrite the backup. meetingId={session.MeetingId}", exception);
                return new TranscriptEditResult
                {
                    Succeeded = false,
                    Outcome = TranscriptEditOutcome.Cancelled,
                    Status = "Transcript edit cancelled, but the previous transcript could not be rewritten.",
                    Error = HonestException(exception),
                    Meeting = Clone(meeting),
                    Session = session
                };
            }
        }

        _log?.Info($"Transcript edit cancelled. meetingId={session.MeetingId}");
        return new TranscriptEditResult
        {
            Succeeded = false,
            AppliedToMeeting = false,
            Outcome = TranscriptEditOutcome.Cancelled,
            Status = "Transcript edit cancelled. The previous transcript was restored.",
            Meeting = Clone(restored),
            Session = session
        };
    }

    public bool IsGeneratedNotesStale(string meetingId) => _candidates.IsGeneratedNotesStale(meetingId);

    public void ClearGeneratedNotesStale(string meetingId) => _candidates.ClearGeneratedNotesStale(meetingId);

    /// <summary>
    /// Saves regenerated notes and clears the out-of-date reminder, but only while the meeting still
    /// has the transcript and notes that <paramref name="source"/> had when generation started.
    /// Otherwise the result is discarded: a newer edit wins and the reminder stays. Written notes, a
    /// title the user chose and the folder come from the stored meeting. Usable after disposal,
    /// because generation can finish after its page has closed.
    /// </summary>
    /// <param name="save">Writes the meeting; false when it no longer exists.</param>
    public NotesRefreshOutcome CommitRegeneratedNotes(
        PersistedMeeting source,
        string notes,
        string templateName,
        string? title,
        Func<PersistedMeeting, bool> save,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(save);
        if (string.IsNullOrWhiteSpace(notes)) return NotesRefreshOutcome.NoNotes;

        lock (MeetingMutationGate(source.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_store.Find(source.Id) is not { } latest) return NotesRefreshOutcome.MeetingNotFound;
            if (!string.Equals(latest.Transcript ?? "", source.Transcript ?? "", StringComparison.Ordinal) ||
                !string.Equals(latest.Summary ?? "", source.Summary ?? "", StringComparison.Ordinal))
            {
                _log?.Info($"Regenerated notes discarded because the meeting changed meanwhile. meetingId={source.Id}");
                return NotesRefreshOutcome.MeetingChanged;
            }

            if (!save(MeetingNotesComposer.ApplyResummarization(latest, notes, templateName, title)))
            {
                return NotesRefreshOutcome.MeetingNotFound;
            }

            try
            {
                _candidates.ClearGeneratedNotesStale(source.Id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The notes are saved. The reminder stays until the next successful refresh.
                _log?.Error($"Regenerated notes were saved, but their reminder could not be cleared. meetingId={source.Id}", exception);
            }

            return NotesRefreshOutcome.Saved;
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> while no transcript edit, accepted candidate or regenerated
    /// notes can be saved for this meeting. For writers that save notes without this service.
    /// </summary>
    public static void RunExclusive(string meetingId, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (MeetingMutationGate(meetingId)) action();
    }

    public RetranscriptionCandidate? GetPendingCandidate(string meetingId)
    {
        var scratch = _candidates.TryLoad(meetingId);
        return scratch is null || !IsActiveCandidate(scratch) ? null : ToCandidate(scratch);
    }

    public async Task<RetranscriptionResult> RetranscribeAsync(
        string meetingId,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_asr is null)
        {
            return RetranscribeClosed(
                RetranscriptionOutcome.EngineMissing,
                "Re-transcription is unavailable because no speech engine is configured. The original transcript was not changed.",
                _store.Find(meetingId));
        }

        if (_edits.ContainsKey(meetingId))
        {
            return RetranscribeClosed(
                RetranscriptionOutcome.Busy,
                "Re-transcription is unavailable while the transcript is being edited. The original transcript was not changed.",
                _store.Find(meetingId));
        }

        var meeting = _store.Find(meetingId);
        if (meeting is null)
        {
            return RetranscribeClosed(
                RetranscriptionOutcome.MeetingNotFound,
                "That meeting could not be found. No transcript was changed.");
        }

        var original = Clone(meeting);
        if (_flights.ContainsKey(meetingId) || IsScratchBusy(meetingId))
        {
            return RetranscribeClosed(
                RetranscriptionOutcome.Busy,
                "A retranscription candidate is already in progress or waiting to be accepted. The original transcript was not changed.",
                original);
        }

        var audio = ResolveRetainedAudio(meeting);
        if (audio.Kind == AudioResolveKind.Missing)
        {
            _log?.Info($"Retranscribe failed closed. meetingId={meetingId}; reason=missing-audio");
            return RetranscribeClosed(
                RetranscriptionOutcome.MissingAudio,
                "Re-transcription failed: the retained recording is missing. The original transcript was not changed.",
                original,
                "missing-audio");
        }

        if (audio.Kind == AudioResolveKind.Corrupt)
        {
            _log?.Info($"Retranscribe failed closed. meetingId={meetingId}; reason=corrupt-audio; bytes={audio.ByteLength}");
            return RetranscribeClosed(
                RetranscriptionOutcome.CorruptAudio,
                "Re-transcription failed: the retained recording is unreadable. The original transcript was not changed.",
                original,
                "corrupt-audio");
        }

        var now = _time.GetUtcNow();
        var candidateId = Guid.NewGuid().ToString("N");
        var scratch = new RetranscriptionScratchState
        {
            MeetingId = meetingId,
            CandidateId = candidateId,
            Status = nameof(RetranscriptionCandidateStatus.InFlight),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            AudioFileName = audio.FileName,
            AudioByteLength = audio.ByteLength
        };

        using var flightCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        flightCts.CancelAfter(_retranscribeTimeout);
        var flight = new InFlightRetranscribe(candidateId, flightCts);
        Exception? admissionException = null;
        var admitted = false;
        lock (MeetingMutationGate(meetingId))
        {
            // The preflight above is only a fast path. A second service instance has its own
            // flight dictionary, so the shared scratch state must be rechecked while holding the
            // process-wide meeting gate before this flight can overwrite it.
            if (!_flights.ContainsKey(meetingId) && !IsScratchBusy(meetingId) && _flights.TryAdd(meetingId, flight))
            {
                admitted = true;
                try
                {
                    // Admission owns the per-meeting flight before the shared candidate path is
                    // touched. A recovery/delete cannot interleave between these two writes.
                    _candidates.Save(scratch);
                }
                catch (Exception exception)
                {
                    admissionException = exception;
                    RemoveFlight(meetingId, flight);
                }
            }
        }

        if (!admitted)
        {
            return RetranscribeClosed(
                RetranscriptionOutcome.Busy,
                "A retranscription candidate is already in progress. The original transcript was not changed.",
                original);
        }

        if (admissionException is not null)
        {
            _log?.Error($"Retranscribe could not write in-flight scratch. meetingId={meetingId}", admissionException);
            return RetranscribeClosed(
                RetranscriptionOutcome.PersistFailed,
                "Re-transcription could not start because candidate scratch could not be written. The original transcript was not changed.",
                original,
                HonestException(admissionException));
        }

        try
        {
            _log?.Info(
                $"Retranscribe started. meetingId={meetingId}; candidate={candidateId}; audioFile={audio.FileName}; bytes={audio.ByteLength}");
            TranscriptionResult asrResult;
            try
            {
                asrResult = await _asr.TranscribeOwnedAudioAsync(audio.Path!, progress, flightCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var current = _candidates.TryLoad(meetingId);
                var abandoned = current is null ||
                    !string.Equals(current.CandidateId, candidateId, StringComparison.Ordinal) ||
                    !string.Equals(current.Status, nameof(RetranscriptionCandidateStatus.InFlight), StringComparison.Ordinal);
                AssertOriginalIntact(meetingId, original, flight);
                if (cancellationToken.IsCancellationRequested)
                {
                    AbandonScratch(meetingId, candidateId, "cancelled");
                    _log?.Info($"Retranscribe cancelled. meetingId={meetingId}; candidate={candidateId}");
                    return RetranscribeClosed(
                        RetranscriptionOutcome.Cancelled,
                        "Re-transcription cancelled. The original transcript was not changed.",
                        original,
                        "cancelled");
                }

                if (abandoned)
                {
                    _log?.Info($"Retranscribe discarded after in-flight recovery. meetingId={meetingId}; candidate={candidateId}");
                    return RetranscribeClosed(
                        RetranscriptionOutcome.RecoveredInFlight,
                        "An in-progress retranscription was interrupted and was not completed. The original transcript was not changed.",
                        original,
                        "recovered-in-flight");
                }

                AbandonScratch(meetingId, candidateId, "timeout");
                _log?.Info($"Retranscribe timed out. meetingId={meetingId}; candidate={candidateId}");
                return RetranscribeClosed(
                    RetranscriptionOutcome.TimedOut,
                    "Re-transcription timed out. The original transcript was not changed.",
                    original,
                    "timeout");
            }
            catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or IOException)
            {
                AssertOriginalIntact(meetingId, original, flight);
                AbandonScratch(meetingId, candidateId, "corrupt-audio");
                _log?.Error($"Retranscribe audio could not be decoded. meetingId={meetingId}; candidate={candidateId}", exception);
                return RetranscribeClosed(
                    RetranscriptionOutcome.CorruptAudio,
                    "Re-transcription failed: the retained recording is unreadable. The original transcript was not changed.",
                    original,
                    HonestException(exception));
            }
            catch (Exception exception)
            {
                AssertOriginalIntact(meetingId, original, flight);
                AbandonScratch(meetingId, candidateId, "asr-failed");
                _log?.Error($"Retranscribe ASR failed. meetingId={meetingId}; candidate={candidateId}", exception);
                return RetranscribeClosed(
                    RetranscriptionOutcome.AsrFailed,
                    "Re-transcription failed. The original transcript was not changed.",
                    original,
                    HonestException(exception));
            }

            var scratchAfterAsr = _candidates.TryLoad(meetingId);
            if (scratchAfterAsr is null ||
                !string.Equals(scratchAfterAsr.CandidateId, candidateId, StringComparison.Ordinal) ||
                !string.Equals(scratchAfterAsr.Status, nameof(RetranscriptionCandidateStatus.InFlight), StringComparison.Ordinal))
            {
                AssertOriginalIntact(meetingId, original, flight);
                _log?.Info($"Retranscribe result discarded after recovery. meetingId={meetingId}; candidate={candidateId}");
                return RetranscribeClosed(
                    RetranscriptionOutcome.RecoveredInFlight,
                    "Re-transcription was interrupted. The original transcript was not changed.",
                    original,
                    "abandoned-after-recovery");
            }

            var transcript = asrResult.Text?.Trim() ?? "";
            if (transcript.Length == 0)
            {
                AssertOriginalIntact(meetingId, original, flight);
                AbandonScratch(meetingId, candidateId, "empty-transcript");
                _log?.Info($"Retranscribe produced an empty transcript. meetingId={meetingId}; candidate={candidateId}");
                return RetranscribeClosed(
                    RetranscriptionOutcome.EmptyTranscript,
                    "Re-transcription produced no text. The original transcript was not changed.",
                    original,
                    "empty-transcript");
            }

            var ready = scratchAfterAsr with
            {
                Status = nameof(RetranscriptionCandidateStatus.Ready),
                Transcript = transcript,
                TranscriptFingerprint = AppLogService.SensitiveTextFingerprint(transcript),
                UpdatedAtUtc = _time.GetUtcNow(),
                DurationMs = asrResult.DurationMs
            };

            var persisted = false;
            try
            {
                lock (MeetingMutationGate(meetingId))
                {
                    if (OwnsCandidate(meetingId, flight))
                    {
                        _candidates.Save(ready);
                        persisted = true;
                    }
                }
            }
            catch (Exception exception)
            {
                AssertOriginalIntact(meetingId, original, flight);
                AbandonScratch(meetingId, candidateId, "persist-failed");
                _log?.Error($"Retranscribe could not persist the candidate. meetingId={meetingId}; candidate={candidateId}", exception);
                return RetranscribeClosed(
                    RetranscriptionOutcome.PersistFailed,
                    "Re-transcription finished, but the candidate could not be saved. The original transcript was not changed.",
                    original,
                    HonestException(exception));
            }

            if (!persisted)
            {
                AssertOriginalIntact(meetingId, original, flight);
                AbandonScratch(meetingId, candidateId, "abandoned-before-persist");
                _log?.Info($"Retranscribe result discarded before candidate persistence. meetingId={meetingId}; candidate={candidateId}");
                return RetranscribeClosed(
                    RetranscriptionOutcome.RecoveredInFlight,
                    "Re-transcription was interrupted. The original transcript was not changed.",
                    original,
                    "abandoned-before-persist");
            }

            _log?.Info(
                $"Retranscribe candidate ready. meetingId={meetingId}; candidate={candidateId}; fingerprint={ready.TranscriptFingerprint}; durationMs={ready.DurationMs}");

            // Acceptance/recovery can retire the candidate after the integrity assertion but
            // before this method returns. Revalidate while holding the mutation gate so the
            // ownership decision and CandidateReady result cannot be separated by retirement.
            InFlightRetranscribe? retiredFlight = null;
            lock (MeetingMutationGate(meetingId))
            {
                if (OwnsCandidate(meetingId, flight))
                {
                    return new RetranscriptionResult
                    {
                        Succeeded = true,
                        AppliedToMeeting = false,
                        Outcome = RetranscriptionOutcome.CandidateReady,
                        Status = "Re-transcription produced a candidate. Accept it to replace the current transcript, or reject it to keep the original.",
                        Meeting = Clone(original),
                        Candidate = ToCandidate(ready)
                    };
                }

                // Remove only this exact same-service flight while the gate is held. Cancellation
                // happens after releasing the gate so a non-cooperative ASR cannot deadlock a
                // newer admission.
                retiredFlight = RemoveExactFlight(meetingId, flight);
            }

            CancelFlight(retiredFlight);
            _log?.Info($"Retranscribe result discarded after candidate retirement. meetingId={meetingId}; candidate={candidateId}");
            return RetranscribeClosed(
                RetranscriptionOutcome.RecoveredInFlight,
                "Re-transcription was interrupted. The original transcript was not changed.",
                original,
                "candidate-retired-before-return");
        }
        finally
        {
            // Recovery/deletion can deliberately remove this flight and admit a newer one while
            // the old ASR call is still unwinding. Remove only this exact flight so its teardown
            // cannot clear the newer admission.
            RemoveFlight(meetingId, flight);
        }
    }

    public RetranscriptionResult AcceptCandidate(string meetingId, string candidateId)
    {
        ThrowIfDisposed();
        lock (MeetingMutationGate(meetingId))
        {
            var meeting = _store.Find(meetingId);
            if (meeting is null)
            {
                return RetranscribeClosed(
                    RetranscriptionOutcome.MeetingNotFound,
                    "That meeting could not be found. No transcript was changed.");
            }

            var original = Clone(meeting);
            var scratch = _candidates.TryLoad(meetingId);
            if (scratch is null ||
                !string.Equals(scratch.CandidateId, candidateId, StringComparison.Ordinal) ||
                !string.Equals(scratch.Status, nameof(RetranscriptionCandidateStatus.Ready), StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(scratch.Transcript))
            {
                return RetranscribeClosed(
                    RetranscriptionOutcome.NoCandidate,
                    "There is no ready retranscription candidate to accept. The original transcript was not changed.",
                    original);
            }

            var updated = WithTranscript(meeting, scratch.Transcript);
            var retired = scratch with
            {
                Status = nameof(RetranscriptionCandidateStatus.Abandoned),
                Error = "accepted",
                UpdatedAtUtc = _time.GetUtcNow()
            };

            // Retire the candidate before changing the meeting. This is the durable acceptance
            // boundary: any old ASR continuation (including one in another service instance)
            // will fail OwnsCandidate and cannot restore its pre-acceptance transcript.
            try
            {
                _candidates.Save(retired);
            }
            catch (Exception exception)
            {
                _log?.Error($"Accepting a retranscription candidate could not retire its scratch. meetingId={meetingId}", exception);
                return RetranscribeClosed(
                    RetranscriptionOutcome.PersistFailed,
                    "The candidate could not be retired safely. The original transcript was not changed.",
                    original,
                    HonestException(exception));
            }

            if (_flights.TryGetValue(meetingId, out var activeFlight) &&
                string.Equals(activeFlight.CandidateId, candidateId, StringComparison.Ordinal))
            {
                RemoveFlight(meetingId, activeFlight);
            }

            var requestsResummary = HasGeneratedNotes(original);
            var reminder = requestsResummary ? MarkStaleBeforeSave(meetingId, "retranscribe-accepted") : null;
            try
            {
                _store.Save(updated);
            }
            catch (Exception exception)
            {
                var restored = TryRestore(original);
                if (restored) UndoStaleMark(meetingId, reminder);
                var candidateRestored = TryRestoreCandidateScratch(scratch);
                _log?.Error($"Accepting a retranscription candidate failed. meetingId={meetingId}; restoredFromBackup={restored}", exception);
                return new RetranscriptionResult
                {
                    Succeeded = false,
                    AppliedToMeeting = false,
                    Outcome = RetranscriptionOutcome.PersistFailed,
                    Status = restored
                        ? candidateRestored
                            ? "The candidate could not be saved. The original transcript was restored."
                            : "The candidate could not be saved. The original transcript was restored, but the candidate could not be restored for retry."
                        : "The candidate could not be saved, and the original transcript could not be rewritten.",
                    Error = HonestException(exception),
                    Meeting = restored ? Clone(original) : _store.Find(meetingId) ?? Clone(original)
                };
            }

            var cleanupException = reminder?.Failure;
            try
            {
                _candidates.Delete(meetingId);
            }
            catch (Exception exception)
            {
                cleanupException = exception;
                _log?.Error($"Accepted retranscription candidate cleanup failed. meetingId={meetingId}", exception);
            }

            var cleanupIncomplete = cleanupException is not null;

            _log?.Info(
                $"Retranscribe candidate accepted. meetingId={meetingId}; candidate={candidateId}; fingerprint={scratch.TranscriptFingerprint}; requestsResummary={requestsResummary}; cleanupIncomplete={cleanupIncomplete}; titleOwned={updated.TitleIsManual}");
            return new RetranscriptionResult
            {
                Succeeded = true,
                AppliedToMeeting = true,
                Outcome = RetranscriptionOutcome.Accepted,
                Status = cleanupIncomplete
                    ? "Candidate accepted, but cleanup could not be completed. The accepted transcript was kept; cleanup can be retried later."
                    : requestsResummary
                        ? "Candidate accepted. Generated notes may no longer match. Re-summarize to update them. Your written notes were not changed."
                        : "Candidate accepted. The previous transcript was replaced.",
                Error = cleanupIncomplete ? "candidate-cleanup-failed" : null,
                Meeting = Clone(updated),
                Candidate = ToCandidate(scratch with { Status = nameof(RetranscriptionCandidateStatus.Ready) }),
                GeneratedNotesStale = requestsResummary,
                RequestsResummary = requestsResummary,
                TitleRemainsUserOwned = original.TitleIsManual && updated.TitleIsManual
            };
        }
    }

    public RetranscriptionResult RejectCandidate(string meetingId, string candidateId)
    {
        ThrowIfDisposed();
        lock (MeetingMutationGate(meetingId))
        {
            var meeting = _store.Find(meetingId);
            if (meeting is null)
            {
                return RetranscribeClosed(
                    RetranscriptionOutcome.MeetingNotFound,
                    "That meeting could not be found. No transcript was changed.");
            }

            var original = Clone(meeting);
            var scratch = _candidates.TryLoad(meetingId);
            if (scratch is null || !string.Equals(scratch.CandidateId, candidateId, StringComparison.Ordinal))
            {
                return RetranscribeClosed(
                    RetranscriptionOutcome.NoCandidate,
                    "There is no retranscription candidate to reject. The original transcript was not changed.",
                    original);
            }

            _candidates.Delete(meetingId);
            AssertOriginalIntact(meetingId, original);
            _log?.Info($"Retranscribe candidate rejected. meetingId={meetingId}; candidate={candidateId}");
            return new RetranscriptionResult
            {
                Succeeded = true,
                AppliedToMeeting = false,
                Outcome = RetranscriptionOutcome.Rejected,
                Status = "Candidate rejected. The original transcript was kept.",
                Meeting = Clone(original)
            };
        }
    }

    /// <summary>
    /// Recovers an in-flight candidate after a crash or restart. A ready candidate is left for the
    /// user to accept or reject. An in-flight candidate is abandoned and is never treated as success.
    /// </summary>
    public RetranscriptionResult RecoverInFlight(string meetingId)
    {
        ThrowIfDisposed();
        var expected = _candidates.TryLoad(meetingId);
        if (expected is null)
        {
            // A caller that observed no candidate must not recover a candidate admitted after
            // that observation. Return the no-candidate result instead of treating the later
            // admission as the caller's recovery target.
            return RetranscribeClosed(
                RetranscriptionOutcome.NoCandidate,
                "No retranscription candidate needed recovery.",
                _store.Find(meetingId));
        }

        _log?.Info($"Preparing retranscription recovery. meetingId={meetingId}; candidate={expected.CandidateId}");
        return RecoverInFlightCore(meetingId, expected.CandidateId);
    }

    private RetranscriptionResult RecoverInFlightCore(string meetingId, string expectedCandidateId)
    {
        ThrowIfDisposed();
        var meeting = _store.Find(meetingId);
        var original = meeting is null ? null : Clone(meeting);
        InFlightRetranscribe? flightToCancel = null;
        RetranscriptionScratchState scratch;
        lock (MeetingMutationGate(meetingId))
        {
            var loaded = _candidates.TryLoad(meetingId);
            if (loaded is null)
            {
                return RetranscribeClosed(
                    RetranscriptionOutcome.NoCandidate,
                    "No retranscription candidate needed recovery.",
                    original);
            }

            scratch = loaded;
            if (!string.Equals(scratch.CandidateId, expectedCandidateId, StringComparison.Ordinal))
            {
                // RecoverAbandonedFlights captured an older candidate while it was enumerating
                // scratch. Admission may have replaced it before this gate was acquired. Never
                // apply the old recovery decision to the newer candidate.
                return RetranscribeClosed(
                    RetranscriptionOutcome.NoCandidate,
                    "The retranscription candidate changed before recovery. No candidate was changed.",
                    original,
                    "candidate-changed-before-recovery");
            }

            if (string.Equals(scratch.Status, nameof(RetranscriptionCandidateStatus.Ready), StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(scratch.Transcript))
            {
                _log?.Info($"Recovered a ready retranscription candidate. meetingId={meetingId}; candidate={scratch.CandidateId}");
                return new RetranscriptionResult
                {
                    Succeeded = true,
                    AppliedToMeeting = false,
                    Outcome = RetranscriptionOutcome.CandidateReady,
                    Status = "A retranscription candidate was recovered and is waiting to be accepted or rejected. The original transcript was not changed.",
                    Meeting = original,
                    Candidate = ToCandidate(scratch)
                };
            }

            // Validate and delete the exact scratch while admission/recovery are serialized. If
            // this instance's old flight has already been replaced, do not remove the replacement.
            AbandonScratch(meetingId, scratch.CandidateId, "recovered-in-flight");
            if (_flights.TryGetValue(meetingId, out var active) &&
                string.Equals(active.CandidateId, scratch.CandidateId, StringComparison.Ordinal) &&
                RemoveFlight(meetingId, active))
            {
                flightToCancel = active;
            }
        }

        if (flightToCancel is not null)
        {
            try
            {
                flightToCancel.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The live flight is already tearing down.
            }
        }

        _log?.Info($"Abandoned an in-flight retranscription candidate. meetingId={meetingId}; candidate={scratch.CandidateId}");
        return RetranscribeClosed(
            RetranscriptionOutcome.RecoveredInFlight,
            "An in-progress retranscription was interrupted and was not completed. The original transcript was not changed.",
            original,
            "recovered-in-flight");
    }

    public IReadOnlyList<RetranscriptionResult> RecoverAbandonedFlights()
    {
        var results = new List<RetranscriptionResult>();
        foreach (var meetingId in _candidates.ListMeetingIds())
        {
            // Capture the identity before entering recovery. The candidate can be replaced by
            // another service instance after this read; RecoverInFlightCore rechecks this exact
            // identity under the shared meeting gate before deleting anything.
            var expected = _candidates.TryLoad(meetingId);
            if (expected is null)
            {
                results.Add(RetranscribeClosed(
                    RetranscriptionOutcome.NoCandidate,
                    "No retranscription candidate needed recovery.",
                    _store.Find(meetingId)));
                continue;
            }

            _log?.Info($"Preparing retranscription recovery. meetingId={meetingId}; candidate={expected.CandidateId}");
            results.Add(RecoverInFlightCore(meetingId, expected.CandidateId));
        }

        return results;
    }

    public void DeleteMeetingScratch(string meetingId)
    {
        ThrowIfDisposed();
        InFlightRetranscribe? flight = null;
        lock (MeetingMutationGate(meetingId))
        {
            if (_flights.TryGetValue(meetingId, out var active) && RemoveFlight(meetingId, active))
            {
                flight = active;
            }

            _edits.TryRemove(meetingId, out _);
            _candidates.DeleteAllForMeeting(meetingId);
        }

        if (flight is not null)
        {
            try
            {
                flight.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _log?.Info($"Retranscribe scratch deleted. meetingId={meetingId}");
    }

    public static bool CanRetranscribe(PersistedMeeting meeting, CaptureStorageService? captureStorage = null) =>
        ResolveRetainedAudio(meeting, captureStorage).Kind == AudioResolveKind.Ok;

    /// <summary>Why this meeting cannot be transcribed again, in words for the user, or null when it can.</summary>
    public static string? WhyCannotRetranscribe(PersistedMeeting meeting, CaptureStorageService? captureStorage = null)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        var audio = ResolveRetainedAudio(meeting, captureStorage);
        if (audio.Kind == AudioResolveKind.Ok) return null;
        if (audio.Kind == AudioResolveKind.Corrupt)
            return "Re-transcription is unavailable because the saved recording is empty.";
        // A file name here is audio Muesli recorded and kept, never an imported original.
        if (audio.FileName is not null)
            return "Re-transcription is unavailable because the saved recording is missing.";
        if (string.Equals(meeting.SystemCaptureMode, "imported-media", StringComparison.Ordinal))
            return "Re-transcription is unavailable because Muesli does not keep a copy of imported files. Import the file again to transcribe it again.";
        return "Re-transcription is unavailable because this meeting has no saved recording.";
    }

    /// <summary>The same words, whatever the line endings and the space around them.</summary>
    public static bool SameTranscript(string? first, string? second) =>
        string.Equals(
            (first ?? "").ReplaceLineEndings("\n").Trim(),
            (second ?? "").ReplaceLineEndings("\n").Trim(),
            StringComparison.Ordinal);

    public void Dispose()
    {
        _disposed = true;
        foreach (var pair in _flights)
        {
            try
            {
                pair.Value.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _flights.Clear();
        _edits.Clear();
    }

    private bool TryRestore(PersistedMeeting original)
    {
        try
        {
            _store.Save(original);
            return true;
        }
        catch (Exception exception)
        {
            _log?.Error($"Optimistic transcript backup restore failed. meetingId={original.Id}", exception);
            return false;
        }
    }

    /// <summary>
    /// Sets the reminder before the transcript is written, so a crash between the two shows it once
    /// too often rather than never. A reminder that cannot be written does not cost the user the edit.
    /// </summary>
    private StaleMark MarkStaleBeforeSave(string meetingId, string reason)
    {
        var existed = false;
        try
        {
            existed = _candidates.IsGeneratedNotesStale(meetingId);
            _candidates.SetGeneratedNotesStale(meetingId, reason, _time.GetUtcNow());
            return new StaleMark(existed, null);
        }
        catch (Exception exception)
        {
            _log?.Error($"The out-of-date notes reminder could not be saved. meetingId={meetingId}; reason={reason}", exception);
            return new StaleMark(existed, exception);
        }
    }

    /// <summary>The transcript was not changed after all: removes a reminder this save had added.</summary>
    private void UndoStaleMark(string meetingId, StaleMark? mark)
    {
        if (mark is null || mark.Existed) return;
        try
        {
            _candidates.ClearGeneratedNotesStale(meetingId);
        }
        catch (Exception exception)
        {
            _log?.Error($"The out-of-date notes reminder could not be removed. meetingId={meetingId}", exception);
        }
    }

    private void AbandonScratch(string meetingId, string candidateId, string reason)
    {
        lock (MeetingMutationGate(meetingId))
        {
            var existing = _candidates.TryLoad(meetingId);
            if (existing is null || !string.Equals(existing.CandidateId, candidateId, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                _candidates.Delete(meetingId);
            }
            catch (Exception exception)
            {
                _log?.Error($"Could not delete abandoned retranscription scratch. meetingId={meetingId}; reason={reason}", exception);
            }
        }
    }

    private bool TryRestoreCandidateScratch(RetranscriptionScratchState scratch)
    {
        try
        {
            _candidates.Save(scratch);
            return true;
        }
        catch (Exception exception)
        {
            _log?.Error($"Candidate rollback after acceptance failure failed. meetingId={scratch.MeetingId}", exception);
            return false;
        }
    }

    private bool RemoveFlight(string meetingId, InFlightRetranscribe flight)
    {
        lock (MeetingMutationGate(meetingId))
        {
            return ((ICollection<KeyValuePair<string, InFlightRetranscribe>>)_flights)
                .Remove(new KeyValuePair<string, InFlightRetranscribe>(meetingId, flight));
        }
    }

    private InFlightRetranscribe? RemoveExactFlight(string meetingId, InFlightRetranscribe flight)
    {
        lock (MeetingMutationGate(meetingId))
        {
            if (!_flights.TryGetValue(meetingId, out var active) ||
                !ReferenceEquals(active, flight) ||
                !RemoveFlight(meetingId, flight))
            {
                return null;
            }

            return flight;
        }
    }

    private void AssertOriginalIntact(
        string meetingId,
        PersistedMeeting original,
        InFlightRetranscribe? owner = null)
    {
        lock (MeetingMutationGate(meetingId))
        {
            var current = _store.Find(meetingId);
            if (current is null ||
                string.Equals(current.Transcript, original.Transcript, StringComparison.Ordinal))
            {
                return;
            }

            // An abandoned continuation must never restore its snapshot over a transcript that
            // belongs to a newer candidate. The exact flight identity handles recovery on this
            // service; the candidate identity handles recovery/acceptance by another instance.
            if (owner is not null && !OwnsCandidate(meetingId, owner))
            {
                _log?.Info($"Skipped stale retranscription restore. meetingId={meetingId}; candidate={owner.CandidateId}");
                return;
            }

            TryRestore(original);
        }
    }

    private bool OwnsCandidate(string meetingId, InFlightRetranscribe owner)
    {
        if (!_flights.TryGetValue(meetingId, out var active) || !ReferenceEquals(active, owner))
        {
            return false;
        }

        var scratch = _candidates.TryLoad(meetingId);
        return scratch is not null &&
               string.Equals(scratch.CandidateId, owner.CandidateId, StringComparison.Ordinal) &&
               IsActiveCandidate(scratch);
    }

    private static void CancelFlight(InFlightRetranscribe? flight)
    {
        if (flight is null)
        {
            return;
        }

        try
        {
            flight.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The flight is already tearing down.
        }
    }

    private static bool IsActiveCandidate(RetranscriptionScratchState scratch) =>
        string.Equals(scratch.Status, nameof(RetranscriptionCandidateStatus.InFlight), StringComparison.Ordinal) ||
        string.Equals(scratch.Status, nameof(RetranscriptionCandidateStatus.Ready), StringComparison.Ordinal);

    private static object MeetingMutationGate(string meetingId) =>
        MeetingMutationGates.GetOrAdd(meetingId, static _ => new object());

    private bool IsScratchBusy(string meetingId)
    {
        var scratch = _candidates.TryLoad(meetingId);
        if (scratch is null)
        {
            return false;
        }

        return IsActiveCandidate(scratch);
    }

    private AudioResolve ResolveRetainedAudio(PersistedMeeting meeting) =>
        ResolveRetainedAudio(meeting, _captureStorage);

    private static AudioResolve ResolveRetainedAudio(PersistedMeeting meeting, CaptureStorageService? captureStorage)
    {
        var candidates = EnumerateAudioPaths(meeting).ToList();
        if (candidates.Count == 0)
        {
            return new AudioResolve(AudioResolveKind.Missing, null, null, 0);
        }

        IEnumerable<string> ordered = candidates;
        if (captureStorage is not null)
        {
            var owned = candidates
                .Where(path => captureStorage.IsOwnedMeetingAudioPath(meeting.Id, path))
                .ToList();
            if (owned.Count == 0)
            {
                // Imported SourcePath values and arbitrary user-selected files are deliberately
                // excluded from production retranscription. Only audio copied into the retained
                // per-meeting capture directory is eligible when the ownership guard is present.
                return new AudioResolve(AudioResolveKind.Missing, null, null, 0);
            }

            ordered = owned;
        }

        string? missingPath = null;
        foreach (var path in ordered)
        {
            if (!File.Exists(path))
            {
                missingPath ??= path;
                continue;
            }

            var info = new FileInfo(path);
            var fileName = info.Name;
            if (info.Length <= 0)
            {
                return new AudioResolve(AudioResolveKind.Corrupt, path, fileName, 0);
            }

            return new AudioResolve(AudioResolveKind.Ok, path, fileName, info.Length);
        }

        return new AudioResolve(AudioResolveKind.Missing, missingPath, missingPath is null ? null : Path.GetFileName(missingPath), 0);
    }

    private static IEnumerable<string> EnumerateAudioPaths(PersistedMeeting meeting)
    {
        if (!string.IsNullOrWhiteSpace(meeting.MicrophoneAudioPath))
        {
            yield return meeting.MicrophoneAudioPath;
        }

        if (!string.IsNullOrWhiteSpace(meeting.SystemAudioPath))
        {
            yield return meeting.SystemAudioPath;
        }

        if (string.IsNullOrWhiteSpace(meeting.SourcePath))
        {
            yield break;
        }

        foreach (var path in meeting.SourcePath.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            yield return path;
        }
    }

    private static PersistedMeeting WithTranscript(PersistedMeeting meeting, string transcript)
    {
        var aliases = CloneAliases(meeting);
        return meeting with
        {
            SchemaVersion = PersistedMeeting.CurrentSchemaVersion,
            Transcript = transcript,
            WordCount = CountWords(transcript) + CountWords(meeting.ManualNotes),
            Title = meeting.Title,
            TitleIsManual = meeting.TitleIsManual,
            ManualNotes = meeting.ManualNotes,
            Summary = meeting.Summary,
            SpeakerAliases = aliases
        };
    }

    private static PersistedMeeting Clone(PersistedMeeting meeting) =>
        meeting with { SpeakerAliases = CloneAliases(meeting) };

    private static Dictionary<string, string> CloneAliases(PersistedMeeting meeting) =>
        meeting.SpeakerAliases is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(meeting.SpeakerAliases, StringComparer.Ordinal);

    private static bool HasGeneratedNotes(PersistedMeeting meeting) =>
        !string.IsNullOrWhiteSpace(meeting.Summary);

    private static int CountWords(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static RetranscriptionCandidate ToCandidate(RetranscriptionScratchState scratch)
    {
        var status = scratch.Status switch
        {
            nameof(RetranscriptionCandidateStatus.Ready) => RetranscriptionCandidateStatus.Ready,
            nameof(RetranscriptionCandidateStatus.Abandoned) => RetranscriptionCandidateStatus.Abandoned,
            _ => RetranscriptionCandidateStatus.InFlight
        };
        return new RetranscriptionCandidate
        {
            CandidateId = scratch.CandidateId,
            MeetingId = scratch.MeetingId,
            Status = status,
            Transcript = scratch.Transcript ?? "",
            CreatedAtUtc = scratch.CreatedAtUtc,
            UpdatedAtUtc = scratch.UpdatedAtUtc,
            DurationMs = scratch.DurationMs,
            Error = scratch.Error
        };
    }

    private static TranscriptEditResult EditNotFound(string meetingId) => new()
    {
        Succeeded = false,
        Outcome = TranscriptEditOutcome.MeetingNotFound,
        Status = "That meeting could not be found. No transcript was changed.",
        Error = "meeting-not-found"
    };

    private static TranscriptEditResult EditBusy(string meetingId, string status, PersistedMeeting? meeting = null)
    {
        _ = meetingId;
        return new TranscriptEditResult
        {
            Succeeded = false,
            Outcome = TranscriptEditOutcome.Busy,
            Status = status,
            Error = "busy",
            Meeting = meeting
        };
    }

    private static RetranscriptionResult RetranscribeClosed(
        RetranscriptionOutcome outcome,
        string status,
        PersistedMeeting? meeting = null,
        string? error = null) => new()
    {
        Succeeded = false,
        AppliedToMeeting = false,
        Outcome = outcome,
        Status = status,
        Error = error,
        Meeting = meeting,
        TitleRemainsUserOwned = meeting?.TitleIsManual == true
    };

    private static string HonestException(Exception exception) =>
        exception switch
        {
            OperationCanceledException => "cancelled",
            TimeoutException => "timeout",
            FileNotFoundException => "missing-audio",
            DirectoryNotFoundException => "missing-audio",
            InvalidDataException => "corrupt-audio",
            EndOfStreamException => "corrupt-audio",
            IOException => "io-failure",
            _ => "asr-failed"
        };

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed record StaleMark(bool Existed, Exception? Failure);

    private sealed record InFlightRetranscribe(string CandidateId, CancellationTokenSource Cancellation);

    private enum AudioResolveKind
    {
        Ok,
        Missing,
        Corrupt
    }

    private sealed record AudioResolve(AudioResolveKind Kind, string? Path, string? FileName, long ByteLength);
}
