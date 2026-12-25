using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingRetranscriptionTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 9, 0, 0);

    [Fact]
    public async Task BothSidesOfARecordingAreTranscribedInOrderWithTheirSpeakers()
    {
        var heard = new List<string>();
        var asr = Asr(heard, speakers: [new("speaker_0", 2000, 4000), new("speaker_1", 6000, 8000)]);

        var result = await asr.TranscribeAsync([new("mic.wav", "system.wav", Start)], null, CancellationToken.None);

        Assert.Equal(["mic.wav", "system.wav"], heard);
        Assert.Equal(
            "[09:00:00] You: Hello from me\n[09:00:02] Speaker 1: Hello from Anna\n[09:00:04] You: Shall we start\n[09:00:06] Speaker 2: Ben agrees",
            result.Text);
        Assert.Null(result.Diagnostic);
    }

    [Fact]
    public async Task AnImportedFileIsFollowedByTheRecordingResumedAfterIt()
    {
        var asr = Asr([], speakers: []);

        var result = await asr.TranscribeAsync(
            [new(null, "system.wav", DateTime.MinValue), new("mic.wav", null, Start)], null, CancellationToken.None);

        Assert.Equal(
            "Hello from Anna Ben agrees" + MeetingContinuation.ResumeSeparator +
            "[You] Hello from me Shall we start",
            result.Text);
    }

    [Fact]
    public async Task ATranscriptWithoutSpeakersIsKeptAndSaysSo()
    {
        var asr = new NativeMeetingRetranscriptionAsr(Track([]), (_, _, _) => throw new InvalidOperationException("no model"));

        var result = await asr.TranscribeAsync([new("mic.wav", "system.wav", Start)], null, CancellationToken.None);

        Assert.Contains("Hello from Anna", result.Text, StringComparison.Ordinal);
        Assert.Contains("Hello from me", result.Text, StringComparison.Ordinal);
        Assert.Equal(NativeMeetingRetranscriptionAsr.SpeakersFailedNotice, result.Diagnostic);
    }

    [Fact]
    public async Task ProgressOnlyRisesOverAllTracks()
    {
        var fractions = new List<double>();
        var asr = Asr([], speakers: [new("speaker_0", 2000, 4000)]);

        await asr.TranscribeAsync(
            [new("mic.wav", "system.wav", Start)], new Collect(fractions), CancellationToken.None);

        Assert.NotEmpty(fractions);
        Assert.Equal(fractions.Order(), fractions);
        Assert.InRange(fractions[^1], 0.6, 1);
    }

    [Fact]
    public async Task AMissingSideIsReportedInsteadOfLosingItsWords()
    {
        using var directory = new TestDirectory();
        var microphone = directory.File("mic.wav");
        File.WriteAllBytes(microphone, [1, 2, 3]);
        var meeting = new PersistedMeeting
        {
            Id = "meet_1", CreatedAt = Start, Transcript = "[09:00:00] You: hi\n[09:00:02] Speaker 1: hello",
            MicrophoneAudioPath = microphone, SystemAudioPath = directory.File("gone.wav")
        };
        var store = new OneMeeting(meeting);
        using var service = new TranscriptEditService(
            store, new RetranscriptionCandidateStore(directory.File("scratch")), Asr([], speakers: []));

        var result = await service.RetranscribeAsync("meet_1");

        Assert.False(TranscriptEditService.CanRetranscribe(meeting, null));
        Assert.False(result.Succeeded);
        Assert.Equal(meeting.Transcript, store.Current.Transcript);
    }

    [Fact]
    public void NewSpeakerNumbersKeepTheNamesTheyHadBefore()
    {
        const string before = "[09:00:00] Speaker 1: a long opening from Anna\n[09:00:10] Speaker 2: a long answer from Ben\n[09:00:20] Speaker 1: Anna again";
        const string after = "[09:00:00] Speaker 2: a long opening from Anna\n[09:00:10] Speaker 1: a long answer from Ben\n[09:00:15] Speaker 3: hm\n[09:00:21] Speaker 2: Anna again";

        Assert.Equal(
            "[09:00:00] Speaker 1: a long opening from Anna\n[09:00:10] Speaker 2: a long answer from Ben\n[09:00:15] Speaker 3: hm\n[09:00:21] Speaker 1: Anna again",
            SpeakerLabelContinuity.KeepLabels(after, before));
    }

    [Fact]
    public void AFullStopHeardAfterAPauseStaysWithItsSentence()
    {
        var segments = ParakeetTimestampSegmenter.Build(
            "system", "until then. Renting works", [" until", " then", ".", " Renting", " works"], [0.5f, 0.8f, 6f, 6.1f, 6.4f], null, 8000).Segments;

        Assert.Equal(["until then.", "Renting works"], segments.Select(segment => segment.Text));
        Assert.True(segments[0].EndMs < 4000);
    }

    [Fact]
    public async Task ClosingTheClientDoesNotWaitForTheThreadThatStartedTheWork()
    {
        var finish = new TaskCompletionSource<TranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new NativeTranscriptionClient(TranscriptionModelCatalog.Models[0], new SlowSessions(finish.Task), isReady: _ => true);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverPumps());
            _ = client.TranscribeFileAsync("meeting", "a.wav");
            finish.SetResult(new TranscriptionResult("done"));
            client.Dispose();
            closed.SetResult();
        }) { IsBackground = true };

        window.Start();

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static NativeMeetingRetranscriptionAsr Asr(List<string> heard, IReadOnlyList<DiarizedSegment> speakers) =>
        new(Track(heard), (_, progress, _) =>
        {
            progress.Report(0.5);
            return Task.FromResult(speakers);
        });

    private static NativeMeetingRetranscriptionAsr.TranscribeTrack Track(List<string> heard) => (path, progress, _) =>
    {
        heard.Add(path);
        progress.Report(TranscriptionProgress.Decoding(1));
        progress.Report(new TranscriptionProgress(TranscriptionStage.Transcribing, 0.5));
        return Task.FromResult(path == "mic.wav"
            ? Heard("Hello from me", 0, "Shall we start", 4000)
            : Heard("Hello from Anna", 2000, "Ben agrees", 6000));
    };

    private static TranscriptionResult Heard(string first, int firstMs, string second, int secondMs) => new(
        $"{first} {second}", null, 9000,
        [new("1", "", firstMs, firstMs + 1500, first), new("2", "", secondMs, secondMs + 1500, second)]);

    private sealed class Collect(List<double> fractions) : IProgress<TranscriptionProgress>
    {
        public void Report(TranscriptionProgress value) => fractions.Add(value.Fraction ?? 0);
    }

    private sealed class OneMeeting(PersistedMeeting meeting) : ITranscriptMeetingStore
    {
        public PersistedMeeting Current { get; private set; } = meeting;

        public PersistedMeeting? Find(string meetingId) => Current;

        public void Save(PersistedMeeting meeting) => Current = meeting;
    }

    private sealed class NeverPumps : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    private sealed class SlowSessions(Task<TranscriptionResult> result) : ITranscriptionModelSessionFactory, ITranscriptionModelSession
    {
        public ITranscriptionModelSession Create(TranscriptionModelDefinition model) => this;

        public Task<ModelOperationResult> InitializeAsync() => Task.FromResult(new ModelOperationResult("ready"));

        public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords) => result;

        public Task<TranscriptionResult> TranscribeFileAsync(
            string title, string filePath, IProgress<TranscriptionProgress>? progress, CancellationToken cancellationToken, bool timeWords) => result;

        public void Dispose()
        {
        }
    }
}
