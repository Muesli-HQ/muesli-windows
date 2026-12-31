using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

/// <summary>
/// A held dictation must have the transcript of the ordinary decode of its recording. The
/// recognizer here answers with a digest of the exact samples it is given, so equal text means the
/// same audio, cut in the same places.
/// </summary>
public sealed class HeldDictationDecodingTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly TestDirectory _directory = new();
    private readonly List<string> _decoded = [];
    private int _wholeDecodes;
    private Task _decodeGate = Task.CompletedTask;
    private bool _decodingFails;

    public void Dispose() => _directory.Dispose();

    private int Decoded { get { lock (_decoded) return _decoded.Count; } }

    private HeldDictationTranscriber Create() => new(
        async wav =>
        {
            using var reader = new WaveFileReader(new MemoryStream(wav));
            var text = Digest(SpeechAudio.ReadWav(reader, out _));
            lock (_decoded) _decoded.Add(text);
            await _decodeGate;
            return _decodingFails ? throw new InvalidOperationException("synthetic decode failure") : new TranscriptionResult($" {text} ");
        },
        path =>
        {
            _wholeDecodes++;
            return Task.FromResult(Batch(path));
        });

    private static string Digest(ReadOnlySpan<float> samples) =>
        $"{samples.Length}-{Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(samples)))[..8]}";

    /// <summary>What NativeOfflineAsrClient does with a file for Cohere Transcribe 2.</summary>
    private static TranscriptionResult Batch(string path)
    {
        var samples = SpeechAudio.ReadFile(path, out var durationMs, out _);
        var texts = new List<string>();
        int length;
        for (var offset = 0; offset < samples.Length; offset += length)
        {
            length = NativeOfflineAsrClient.QuietChunkLength(samples.AsSpan(offset), NativeOfflineAsrClient.MaxChunkSamples);
            texts.Add(Digest(samples.AsSpan(offset, length)));
        }
        return new TranscriptionResult(string.Join(" ", texts), "original diagnostic", durationMs);
    }

    private static WaveFormat Format(string name) => name switch
    {
        "16k-mono" => new WaveFormat(16_000, 16, 1),
        "44k-mono" => new WaveFormat(44_100, 16, 1),
        _ => WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2)
    };

    /// <summary>Noise whose loudness changes every 100 ms, with a silence every 6 s, or steady noise without any.</summary>
    private string Record(double seconds, string format = "16k-mono", bool pauses = true, double? alteredAt = null)
    {
        var path = _directory.File($"{Guid.NewGuid():N}.wav");
        var random = new Random(7);
        using var writer = new WaveFileWriter(path, Format(format));
        var rate = writer.WaveFormat.SampleRate;
        var level = 0.2;
        for (var frame = 0; frame < (int)(seconds * rate); frame++)
        {
            if (pauses && frame % (rate / 10) == 0) level = frame % (rate * 6) >= rate * 5 ? 0 : 0.05 + random.NextDouble() * 0.3;
            for (var channel = 0; channel < writer.WaveFormat.Channels; channel++)
            {
                var sample = (float)(level * (random.NextDouble() * 2 - 1));
                // A tenth of a second that never reached the live path as it is in the file.
                if (alteredAt is { } from && frame >= from * rate && frame < (from + 0.1) * rate) sample = 0.5f;
                writer.WriteSample(sample);
            }
        }
        return path;
    }

    /// <summary>Delivers part of a recording in 100 ms packets, all in the same buffer as a capture device does.</summary>
    private static void Speak(HeldDictationTranscriber held, string path, double from, double to)
    {
        using var reader = new WaveFileReader(path);
        var format = reader.WaveFormat;
        var buffer = new byte[format.SampleRate / 10 * format.BlockAlign];
        reader.Position = (long)(from * format.SampleRate) * format.BlockAlign;
        var end = Math.Min(reader.Length, (long)(to * format.SampleRate) * format.BlockAlign);
        while (reader.Position < end)
            held.Feed(buffer, reader.Read(buffer, 0, (int)Math.Min(buffer.Length, end - reader.Position)), format);
    }

    /// <summary>Speaks 64 s, waiting for each of the two pieces that can be cut from it.</summary>
    private async Task SpeakTwoPiecesAsync(HeldDictationTranscriber held, string path)
    {
        Speak(held, path, 0, 28);
        await UntilAsync(() => Decoded >= 1);
        Speak(held, path, 28, 53);
        await UntilAsync(() => Decoded >= 2);
        Speak(held, path, 53, 64);
    }

    internal static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting.");
            await Task.Delay(5);
        }
    }

    [Theory]
    [InlineData(4, "16k-mono")]
    [InlineData(21.64, "16k-mono")] // A pause inside a sentence was once cut here, which changed a word.
    [InlineData(21.64, "48k-stereo")]
    [InlineData(25, "16k-mono")] // The longest recording decoded in one pass.
    public async Task UpTo25SecondsIsTheOriginalSingleDecodeWhateverThePauses(double seconds, string format)
    {
        var original = new TranscriptionResult(" Untouched. ", "original diagnostic");
        var pieces = 0;
        var held = new HeldDictationTranscriber(
            _ => { pieces++; return Task.FromResult(new TranscriptionResult("piece")); },
            _ => Task.FromResult(original));
        var recording = Record(seconds, format);
        Speak(held, recording, 0, seconds);

        Assert.Same(original, await held.FinishAsync(recording).WaitAsync(Timeout));
        Assert.Equal(0, pieces);
    }

    [Theory]
    [InlineData("16k-mono", true)]
    [InlineData("16k-mono", false)]
    [InlineData("44k-mono", true)]
    [InlineData("48k-stereo", true)]
    [InlineData("48k-stereo", false)]
    public async Task LongerRecordingsAreCutWhereTheFileWouldBe(string format, bool pauses)
    {
        var held = Create();
        var recording = Record(64, format, pauses);
        await SpeakTwoPiecesAsync(held, recording); // Both decoded before the release.

        var result = await held.FinishAsync(recording).WaitAsync(Timeout);

        var batch = Batch(recording);
        Assert.Equal(batch.Text, result.Text);
        Assert.Equal(batch.DurationMs, result.DurationMs);
        Assert.Equal(batch.Text.Split(' '), _decoded); // Each piece once, in order.
        Assert.StartsWith("ASR during capture: 2 of 2 early pieces used", result.Diagnostic);
        Assert.Equal(0, _wholeDecodes);
    }

    [Fact]
    public async Task WhenRecognitionFallsBehindTheRestWaitsForTheRelease()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _decodeGate = gate.Task;
        var held = Create();
        var recording = Record(150, pauses: false);
        Speak(held, recording, 0, 28);
        await UntilAsync(() => Decoded == 1);
        Speak(held, recording, 28, 150); // Neither blocks nor keeps all of it.

        var finish = held.FinishAsync(recording);
        gate.SetResult();
        var result = await finish.WaitAsync(Timeout);

        Assert.Equal(Batch(recording).Text, result.Text);
        Assert.Matches("^ASR during capture: ([12]) of \\1 early pieces used", result.Diagnostic);
        Assert.Equal(0, _wholeDecodes);
    }

    [Theory]
    [InlineData(3, "Rolling fallback: early-pieces-unused", 1)]
    [InlineData(30, "ASR during capture: 1 of 2 early pieces used", 0)]
    public async Task APieceTheFileDoesNotConfirmIsNotUsed(double alteredAt, string diagnostic, int wholeDecodes)
    {
        var held = Create();
        await SpeakTwoPiecesAsync(held, Record(64));
        var recording = Record(64, alteredAt: alteredAt);

        var result = await held.FinishAsync(recording).WaitAsync(Timeout);

        Assert.Equal(Batch(recording).Text, result.Text);
        Assert.StartsWith(diagnostic, result.Diagnostic);
        Assert.Equal(wholeDecodes, _wholeDecodes);
    }

    [Fact]
    public async Task AfterAnotherMicrophoneTakesOverTheRestIsDecodedFromTheFile()
    {
        var held = Create();
        var recording = Record(64);
        Speak(held, recording, 0, 28);
        await UntilAsync(() => Decoded == 1);
        Speak(held, Record(30, "48k-stereo"), 0, 30);

        var result = await held.FinishAsync(recording).WaitAsync(Timeout);

        Assert.Equal(Batch(recording).Text, result.Text);
        Assert.StartsWith("ASR during capture: 1 of 1", result.Diagnostic);
    }

    [Fact]
    public async Task AFailedEarlyDecodeMeansTheOrdinaryDecode()
    {
        _decodingFails = true;
        var held = Create();
        var recording = Record(40);
        Speak(held, recording, 0, 28);
        await UntilAsync(() => Decoded == 1);
        Speak(held, recording, 28, 40);

        var result = await held.FinishAsync(recording).WaitAsync(Timeout);

        Assert.Equal(Batch(recording).Text, result.Text);
        Assert.Equal(1, _wholeDecodes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingStartsNoFurtherDecode(bool afterRelease)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _decodeGate = gate.Task;
        var held = Create();
        var recording = Record(64);
        Speak(held, recording, 0, 28);
        await UntilAsync(() => Decoded == 1);
        Speak(held, recording, 28, 53); // A second piece may be waiting behind the first.

        var finish = afterRelease ? held.FinishAsync(recording) : null;
        var discarded = held.DiscardAsync();
        Assert.False(discarded.IsCompleted); // The running decode cannot be interrupted.
        gate.SetResult();
        await discarded.WaitAsync(Timeout);

        if (finish is not null) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finish.WaitAsync(Timeout));
        Assert.Equal(1, Decoded);
        Assert.Equal(0, _wholeDecodes);
    }
}

/// <summary>Which dictations the coordinator starts on early, and how one is cancelled.</summary>
[Collection(TimingSensitiveCollection.Name)]
public sealed class HeldDictationCoordinatorTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly TestDirectory _directory = new();
    private readonly string? _previousRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
    private readonly Recognizer _recognizer = new();
    private double _secondsToSpeak = 28;

    public HeldDictationCoordinatorTests() =>
        // The coordinator's log stays in the test folder.
        Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", _directory.File("profile"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", _previousRoot);
        _directory.Dispose();
    }

    private DictationCoordinator Create(ulong freeMiB = 8192, string model = TranscriptionModelCatalog.RecommendedModelId) => new(
        new NativeTranscriptionClient(TranscriptionModelCatalog.GetRequired(model), _recognizer, _ => true),
        new SoundFeedbackService(new SilentPlayer(), () => default),
        new AudioCaptureService(_directory.File("captures")) { SyntheticSource = () => new Speech(_secondsToSpeak) })
    {
        ReadAvailableMemory = () => freeMiB * 1048576
    };

    private static async Task<TranscriptionResult> StopAsync(DictationCoordinator coordinator, CancellationToken cancellation = default)
    {
        await Task.Delay(HotkeyTriggerTiming.ShortDiscardMilliseconds + 100, CancellationToken.None);
        return (await coordinator.StopAsync("test", cancellation, keepLatestDictationAlias: false)).Transcription;
    }

    [Fact]
    public async Task AHeldDictationWithCohereTranscribe2StartsDecodingWhileRecording()
    {
        using var coordinator = Create();
        await coordinator.StartAsync("", DictationSessionKind.Interactive, decodeWhileHeld: true);
        await _recognizer.PieceStarted.Task.WaitAsync(Timeout); // Still recording.

        var result = await StopAsync(coordinator);

        // Used only because the real recording holds exactly the audio that was decoded early.
        Assert.StartsWith("ASR during capture: 1 of 1 early pieces used", result.Diagnostic);
        Assert.Equal("Piece 1. Piece 2.", result.Text);
        Assert.Equal(0, _recognizer.WholeDecodes);
    }

    [Theory]
    [InlineData("not-opted-in")] // The dashboard, the tray and every other caller.
    [InlineData("auxiliary")] // Computer Use commands and the setup test.
    [InlineData("hosted")]
    [InlineData("other-model")] // May run on a GPU, and is not cut at quiet moments.
    [InlineData("short")]
    public async Task EveryOtherDictationIsDecodedOnceFromTheRecording(string reason)
    {
        if (reason == "short") _secondsToSpeak = 21.64;
        using var coordinator = Create(model: reason == "other-model"
            ? TranscriptionModelCatalog.DefaultModelId
            : TranscriptionModelCatalog.RecommendedModelId);
        if (reason == "hosted") coordinator.AttachHostedSession(new Hosted());

        await coordinator.StartAsync(
            "",
            reason == "auxiliary" ? DictationSessionKind.Auxiliary : DictationSessionKind.Interactive,
            decodeWhileHeld: reason != "not-opted-in");
        var result = await StopAsync(coordinator);

        Assert.Equal(0, _recognizer.Pieces);
        Assert.Equal(reason == "hosted" ? 0 : 1, _recognizer.WholeDecodes);
        Assert.Equal(reason == "hosted" ? "Hosted." : "Whole.", result.Text);
    }

    [Theory]
    [InlineData(true, 8192)] // Hands-free.
    [InlineData(false, 400)] // Little memory free.
    public async Task HandsFreeAndLowMemoryKeepTheirOwnDecoding(bool handsFree, int freeMiB)
    {
        using var coordinator = Create((ulong)freeMiB);
        // Loading the real detector could download it.
        typeof(DictationCoordinator).GetField("_pauseDetectorTask", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(coordinator, Task.FromResult<ILiveVad>(new HearsNothing()));

        await coordinator.StartAsync("", DictationSessionKind.Interactive, decodeDuringCapture: handsFree, decodeWhileHeld: true);
        var result = await StopAsync(coordinator);

        // Their own limit is 30 s, so 28 s without a detected pause is one decode.
        Assert.StartsWith("Rolling fallback: short-recording", result.Diagnostic);
        Assert.Equal(0, _recognizer.Pieces);
    }

    [Fact]
    public async Task CancellingDoesNotHoldUpTheNextDictationAndClosingWaitsForTheDecode()
    {
        var blocked = _recognizer.Blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = Create();
        await coordinator.StartAsync("", DictationSessionKind.Interactive, decodeWhileHeld: true);
        await _recognizer.PieceStarted.Task.WaitAsync(Timeout);

        // Neither can interrupt the native decode, and neither waits for it.
        await coordinator.CancelAsync().WaitAsync(Timeout);
        _secondsToSpeak = 0; // Has nothing of its own to decode.
        await coordinator.StartAsync("", DictationSessionKind.Interactive, decodeWhileHeld: true).WaitAsync(Timeout);
        Assert.True(coordinator.IsRecording);
        await coordinator.CancelAsync().WaitAsync(Timeout);

        var closed = Task.Run(coordinator.Dispose);
        await Task.Delay(200);
        Assert.False(closed.IsCompleted);
        Assert.False(_recognizer.Disposed);
        blocked.SetResult();
        await closed.WaitAsync(Timeout);
        Assert.True(_recognizer.Disposed);
        Assert.Equal(1, _recognizer.Pieces);
        Assert.Equal(0, _recognizer.WholeDecodes);
    }

    [Fact]
    public async Task EscapeAfterTheReleaseAbandonsTheRestOfTheDecoding()
    {
        var blocked = _recognizer.Blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = Create();
        await coordinator.StartAsync("", DictationSessionKind.Interactive, decodeWhileHeld: true);
        await _recognizer.PieceStarted.Task.WaitAsync(Timeout);
        using var escape = new CancellationTokenSource();
        var stop = StopAsync(coordinator, escape.Token);
        await HeldDictationDecodingTests.UntilAsync(() => coordinator.IsTranscribing);

        escape.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(Timeout));
        blocked.SetResult();

        // The recording is deleted once the abandoned work has let go of it.
        await HeldDictationDecodingTests.UntilAsync(() => Directory.GetFiles(_directory.File("captures"), "*.wav").Length == 0);
        Assert.Equal(1, _recognizer.Pieces);
        Assert.Equal(0, _recognizer.WholeDecodes);
    }

    [Fact]
    public void OnlyTheHeldShortcutOptsInAndNotDuringAMeeting()
    {
        var context = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.WinUI", "Services", "WinUiDictationContext.cs"));

        Assert.Equal(2, context.Split("decodeWhileHeld: true").Length);
        var heldStart = context[context.IndexOf("case DictationHotkeyAction.StartRecording:", StringComparison.Ordinal)..];
        Assert.Contains("decodeWhileHeld: true", heldStart[..heldStart.IndexOf("break;", StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.Contains("decodeWhileHeld && _hostedSession is null && !meetingActive", context, StringComparison.Ordinal);
    }

    private sealed class Recognizer : ITranscriptionModelSessionFactory, ITranscriptionModelSession
    {
        private int _pieces;
        private int _wholeDecodes;

        public int Pieces => Volatile.Read(ref _pieces);
        public int WholeDecodes => Volatile.Read(ref _wholeDecodes);
        public bool Disposed { get; private set; }
        public TaskCompletionSource PieceStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Blocked { get; set; }

        public ITranscriptionModelSession Create(TranscriptionModelDefinition model) => this;
        public Task<ModelOperationResult> InitializeAsync() => Task.FromResult(new ModelOperationResult("ready"));

        public async Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords)
        {
            var piece = Interlocked.Increment(ref _pieces);
            PieceStarted.TrySetResult();
            if (Blocked is { } blocked) await blocked.Task;
            return new TranscriptionResult($"Piece {piece}.");
        }

        public Task<TranscriptionResult> TranscribeFileAsync(
            string title,
            string filePath,
            IProgress<TranscriptionProgress>? progress = null,
            CancellationToken cancellationToken = default,
            bool timeWords = true)
        {
            Interlocked.Increment(ref _wholeDecodes);
            return Task.FromResult(new TranscriptionResult("Whole."));
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class HearsNothing : ILiveVad
    {
        public IReadOnlyList<(long StartSample, long EndSample)> Feed(LiveTranscriptChannel channel, float[] samples) => [];
        public IReadOnlyList<(long StartSample, long EndSample)> Finish(LiveTranscriptChannel channel) => [];
        public void Dispose() { }
    }

    private sealed class Hosted : IHostedDictationSession
    {
        public string Provider => DictationProviders.OpenAI;
        public bool AcceptsLiveAudio => false;
        public void Append(float[] samples) { }
        public Task<HostedDictationResult> FinishAsync(string recordedWavPath, CancellationToken cancellationToken) =>
            Task.FromResult(new HostedDictationResult("Hosted.", "synthetic", "synthetic-model", "synthetic"));
        public void Cancel() { }
        public void Dispose() { }
    }

    /// <summary>Delivers all of its audio at once, in 20 ms packets.</summary>
    private sealed class Speech(double seconds) : IWaveIn
    {
        private Task _sending = Task.CompletedTask;

        public WaveFormat WaveFormat { get; set; } = new(16_000, 16, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public void StartRecording() => _sending = Task.Run(() =>
        {
            var packet = new byte[640];
            for (var index = 0; index < packet.Length; index += 2)
                BitConverter.TryWriteBytes(packet.AsSpan(index), (short)(index % 64 < 32 ? 3_000 : -3_000));
            for (var sent = 0; sent < seconds * 50; sent++)
                DataAvailable?.Invoke(this, new WaveInEventArgs(packet, packet.Length));
        });

        public void StopRecording()
        {
            _sending.Wait();
            RecordingStopped?.Invoke(this, new StoppedEventArgs());
        }

        public void Dispose() { }
    }

    private sealed class SilentPlayer : ISystemSoundPlayer
    {
        public void Play(SoundCue cue) { }
    }
}
