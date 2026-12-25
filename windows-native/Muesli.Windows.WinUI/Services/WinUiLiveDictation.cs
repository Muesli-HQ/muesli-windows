using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// macOS BufferedDictationContext with beginBufferedDictationIfNeeded/completeBufferedDictationCapture
/// (MuesliController.swift, 2f10b23d): one hands-free dictation's live session, cursor target and
/// preview delivery. Without a safe target the dictation keeps the normal paste-on-stop path.
/// </summary>
internal sealed class WinUiLiveDictation(
    Action<string> setStatus,
    Action<string> log,
    NativeTranscriptionClient transcription,
    Func<string, bool, string> prepareAppendedText)
{
    private readonly object _gate = new();
    private BufferedDictationPreviewDelivery? _delivery;
    private bool _stopped;
    private volatile bool _transcriptionFailed;
    private BufferedAppendOnlyText? _appended;

    public BufferedDictationCaptureAudio Audio { get; } = new();
    public BufferedTranscriptionSession? Session { get; private set; }
    public ILiveDictationTarget? Target { get; private set; }

    /// <summary>Capture runs concurrently with recording; <see cref="Audio"/> holds the first PCM meanwhile.</summary>
    /// <param name="fallback">Starts normal chunked recognition when there is no live target.</param>
    public void BeginCapture(IntPtr window, Func<Action<float[]>> fallback) => _ = Task.Run(async () =>
    {
        ILiveDictationTarget? target = null;
        try
        {
            target = (ILiveDictationTarget?)await UiaLiveDictationTarget.CaptureAsync(window, reason => log($"buffered_target:{reason}"))
                ?? UiaLiveDictationTarget.CaptureAppendOnly(window, reason => log($"buffered_target:{reason}"));
        }
        catch (Exception exception) { log($"buffered_target:capture_failed:{exception.GetType().Name}"); }
        lock (_gate)
        {
            if (_stopped) { target?.Cancel(); return; }
            if (target is null)
            {
                FallBack(fallback);
                setStatus("Live updates unavailable here; text will paste when you stop");
                return;
            }
            Complete(target, fallback);
        }
    });

    private void FallBack(Func<Action<float[]>> fallback)
    {
        if (!Audio.Attach(fallback())) Audio.Detach();
    }

    internal void Complete(ILiveDictationTarget target, Func<Action<float[]>> fallback)
    {
        target.OnSuspended = ShowInsertionStopped;
        _appended = target is AppendOnlyLiveDictationTarget ? new BufferedAppendOnlyText(prepareAppendedText) : null;
        var delivery = new BufferedDictationPreviewDelivery(
            update => target.UpdateAsync(update.CommittedText, update.Tail),
            (update, accepted) =>
            {
                log($"buffered_preview revision={update.Revision} committed={update.CommittedText.Length} draft={update.Tail.Length} accepted={accepted}");
                // Delivery closes itself; recognition keeps decoding for history.
                if (!accepted && target.IsSuspended) ShowInsertionStopped();
            },
            _appended is null ? null : _appended.Advance);
        try
        {
            var model = transcription.SelectedModel;
            var kind = model.Kind;
            // Sherpa Whisper has no word timings; whisper.cpp supplies them for Large Turbo once its model is
            // downloaded. Until then (and for other Whisper sizes) Whisper streams untimed continuity chunks.
            var whisperCpp = WhisperCppPreviewDecoder.Supports(model) && WhisperCppPreviewDecoder.IsAvailable;
            if (WhisperCppPreviewDecoder.Supports(model) && WhisperCppPreviewDecoder.StartDownload(message => log($"buffered_{message}")))
                setStatus($"Downloading live Whisper model ({WhisperCppPreviewDecoder.SizeLabel}) · live text is basic until it finishes");
            var language = TranscriptionLanguageSelection.Resolve(model);
            log($"buffered_decoder:{(BufferedLiveDictationSupport.HasWordTimings(kind) ? "sherpa_timed" : whisperCpp ? "whisper_cpp_timed" : "untimed")}");
            var session = new BufferedTranscriptionSession(
                kind == NativeAsrModelKind.Whisper ? BufferedTranscriptionSession.Configuration.Whisper : null,
                decode: BufferedLiveDictationSupport.HasWordTimings(kind)
                    ? (samples, token) => transcription.TranscribePreviewAsync(samples, true, token)
                    : whisperCpp
                        ? (samples, token) => WhisperCppPreviewDecoder.DecodeAsync(samples, language, token)
                        : null,
                decodeWithoutTimings: async (samples, token) =>
                    (await transcription.TranscribePreviewAsync(samples, false, token)).Text,
                onUpdate: update => { if (!_stopped) delivery.Offer(update); },
                onFailure: exception =>
                {
                    if (_stopped) return;
                    log($"buffered_preview_failed:{(exception as BufferedTranscriptionSession.SessionFailure)?.Category ?? exception.GetType().Name}");
                    // Keep the target lease for the recovery path; a failed preview never triggers a second paste.
                    _transcriptionFailed = true;
                    setStatus(BufferedDictationInsertionStop.TranscriptionFailed.Detail());
                },
                onDiagnostic: diagnostic => log($"buffered_{diagnostic}"));
            Session = session;
            Target = target;
            _delivery = delivery;
            if (!Audio.Attach(session.Enqueue))
            {
                CancelCore();
                Session = null;
                Target = null;
                _delivery = null;
                setStatus("Live updates unavailable; text will paste when you stop");
                return;
            }
            log("buffered_preview_started");
        }
        catch (Exception exception)
        {
            log($"buffered_preview_start_failed:{exception.GetType().Name}");
            FallBack(fallback);
            target.Cancel();
            Session = null;
            Target = null;
            setStatus("Live updates unavailable; text will paste when you stop");
        }
    }

    private void ShowInsertionStopped()
    {
        // A later focus loss must not replace the inference failure, which promises less.
        if (!_stopped && !_transcriptionFailed) setStatus(BufferedDictationInsertionStop.CursorOwnershipLost.Detail());
    }

    /// <summary>
    /// macOS finishStandardDictationStop: close live delivery; recognition drains the tail at stop.
    /// True when this dictation owns a live target, so it must not fall back to a normal paste.
    /// </summary>
    public bool Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            _delivery?.Close();
            if (Session is { } session)
            {
                var diagnostics = session.Diagnostics;
                log($"buffered_preview_stop samples={diagnostics.ReceivedSamples} decodes={diagnostics.DecodeCount} revisions={diagnostics.Revision} closed={diagnostics.Closed}");
            }
            // No session: Audio may feed the rolling fallback, which needs the tail until capture stops.
            return Session is not null && Target is not null;
        }
    }

    public Task<TranscriptionResult> TranscribeAsync(string wavPath, CancellationToken cancellationToken) =>
        BufferedDictationFinalizer.TranscribeOrRepeatAsync(
            Session!,
            BufferedDictationFinalizer.RecordedSampleCount(wavPath),
            text => Task.FromResult(new TranscriptionResult(text, "ASR during capture: live dictation")),
            () => transcription.TranscribeFileAsync("Dictation", wavPath, null, cancellationToken, timeWords: false),
            decision => log($"buffered_finalizer {decision}"),
            cancellationToken: cancellationToken);

    public Task<bool> FinishAsync(string cleanedText, string transcript)
    {
        var target = Target!;
        var finished = _appended is not null && target.HasAttemptedWrite ? _appended.Finish(transcript) : cleanedText;
        if (finished is not null) return target.FinishAsync(finished + DictationPasteSpacing.TrailingSeparator(finished));
        log("buffered_final:end_does_not_join");
        target.Cancel();
        return Task.FromResult(false);
    }

    /// <summary>Cancellation leaves already inserted text in place.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _stopped = true;
            CancelCore();
        }
    }

    private void CancelCore()
    {
        _delivery?.Close();
        Session?.Cancel();
        Target?.Cancel();
        Audio.Detach();
    }
}
