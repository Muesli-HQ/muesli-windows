namespace Muesli.Windows.Services;

public sealed class NativeMeetingRetranscriptionAsr : IMeetingRetranscriptionAsr
{
    public const string SpeakersFailedNotice = "Speakers could not be identified, so the new transcript has no speaker names.";
    private const double DecodingShare = 0.1;

    internal delegate Task<TranscriptionResult> TranscribeTrack(
        string path, IProgress<TranscriptionProgress> progress, CancellationToken cancellationToken);

    internal delegate Task<IReadOnlyList<DiarizedSegment>> IdentifySpeakers(
        string path, IProgress<double> progress, CancellationToken cancellationToken);

    private readonly TranscribeTrack _transcribe;
    private readonly IdentifySpeakers _identifySpeakers;
    private readonly Func<bool> _microphoneHearsSeveralPeople;
    private readonly Func<string, string> _correct;
    private readonly ITranscriptEditDiagnostics? _log;

    public NativeMeetingRetranscriptionAsr(
        NativeTranscriptionClient transcription,
        NativeDiarizationClient diarization,
        Func<bool> microphoneHearsSeveralPeople,
        Func<string, string> correct,
        ITranscriptEditDiagnostics? log = null)
        : this(
            (path, progress, cancellationToken) => transcription.TranscribeFileAsync("retranscription", path, progress, cancellationToken),
            async (path, progress, cancellationToken) =>
            {
                using var blocks = new LiveMeetingDiarizationSession(diarization);
                return await blocks.DiarizeFileAsync(path, progress, cancellationToken).ConfigureAwait(false);
            },
            microphoneHearsSeveralPeople,
            correct,
            log)
    {
    }

    internal NativeMeetingRetranscriptionAsr(
        TranscribeTrack transcribe,
        IdentifySpeakers identifySpeakers,
        Func<bool>? microphoneHearsSeveralPeople = null,
        Func<string, string>? correct = null,
        ITranscriptEditDiagnostics? log = null)
    {
        _transcribe = transcribe;
        _identifySpeakers = identifySpeakers;
        _microphoneHearsSeveralPeople = microphoneHearsSeveralPeople ?? (() => false);
        _correct = correct ?? (text => text);
        _log = log;
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        IReadOnlyList<MeetingRecordingTracks> recordings,
        IProgress<TranscriptionProgress>? progress,
        CancellationToken cancellationToken)
    {
        var job = new Job(this, new ThrottledTranscriptionProgress(progress), StepCount(recordings), cancellationToken);
        var transcripts = new List<string>();
        var durationMs = 0L;
        foreach (var recording in recordings)
        {
            var microphone = await job.TranscribeAsync(recording.MicrophonePath).ConfigureAwait(false);
            var system = await job.TranscribeAsync(recording.SystemPath).ConfigureAwait(false);
            var speakers = await job.IdentifyAsync(recording.SystemPath, system).ConfigureAwait(false);
            var roomSpeakers = _microphoneHearsSeveralPeople()
                ? await job.IdentifyAsync(recording.MicrophonePath, microphone).ConfigureAwait(false)
                : null;
            transcripts.Add(recording.MicrophonePath is null && speakers.Count == 0
                ? system.Text
                : TranscriptFormatter.Merge(microphone.Segments ?? [], system.Segments ?? [], speakers, recording.StartedAt, roomSpeakers));
            durationMs += Math.Max(microphone.DurationMs, system.DurationMs);
        }

        var transcript = string.Join(
            MeetingContinuation.ResumeSeparator,
            transcripts.Select(text => text.Trim()).Where(text => text.Length > 0));
        return new TranscriptionResult(_correct(transcript), job.SpeakersFailed ? SpeakersFailedNotice : null, (int)Math.Min(int.MaxValue, durationMs));
    }

    private int StepCount(IReadOnlyList<MeetingRecordingTracks> recordings) => recordings.Sum(recording =>
        (recording.MicrophonePath is null ? 0 : _microphoneHearsSeveralPeople() ? 2 : 1) + (recording.SystemPath is null ? 0 : 2));

    private sealed class Job(
        NativeMeetingRetranscriptionAsr owner, ThrottledTranscriptionProgress progress, int steps, CancellationToken cancellationToken)
    {
        private int _finishedSteps;

        public bool SpeakersFailed { get; private set; }

        public async Task<TranscriptionResult> TranscribeAsync(string? path)
        {
            if (path is null) return new TranscriptionResult("");
            var step = new StepProgress<TranscriptionProgress>(value => Report(
                TranscriptionStage.Transcribing,
                value.Stage == TranscriptionStage.Decoding
                    ? DecodingShare * (value.Fraction ?? 0)
                    : DecodingShare + (1 - DecodingShare) * (value.Fraction ?? 0)));
            var result = await owner._transcribe(path, step, cancellationToken).ConfigureAwait(false);
            _finishedSteps++;
            return TranscriptionEngineArtifactsFilter.Apply(result);
        }

        public async Task<List<DiarizedSegment>> IdentifyAsync(string? path, TranscriptionResult heard)
        {
            if (path is null) return [];
            var step = new StepProgress<double>(fraction => Report(TranscriptionStage.IdentifyingSpeakers, fraction));
            try
            {
                return heard.Segments is not { Count: > 0 }
                    ? []
                    : [.. await owner._identifySpeakers(path, step, cancellationToken).ConfigureAwait(false)];
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                owner._log?.Error("Retranscribe could not identify the speakers.", exception);
                SpeakersFailed = true;
                return [];
            }
            finally
            {
                _finishedSteps++;
            }
        }

        private void Report(TranscriptionStage stage, double fraction) =>
            progress.Report(stage, (_finishedSteps + fraction) / steps);
    }

    private sealed class StepProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
