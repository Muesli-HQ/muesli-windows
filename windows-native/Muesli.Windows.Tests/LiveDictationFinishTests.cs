using System.Runtime.InteropServices;
using Muesli.Windows.WinUI.Services;
using SherpaOnnx;

namespace Muesli.Windows.Tests;

public sealed class LiveDictationFinishTests
{
    private const int Second = 16_000;

    [Fact]
    public async Task ACompleteLiveTranscriptIsUsedAsItIs()
    {
        var session = Session((_, _) => Task.FromResult(BufferedTranscriptionWindow.Aligned("hello", [new("hello", 0, 0.5)])));
        session.Enqueue(Audio(Second));

        Assert.Equal("hello", await Finish(session, Second));
    }

    [Fact]
    public async Task ALiveTranscriptThatSwitchedToPiecesIsReplacedByTheWholeRecording()
    {
        var session = Session((_, _) => throw new BufferedTranscriptionPreviewDeferral(BufferedTranscriptionPreviewDeferral.MissingWordTimings));
        session.Enqueue(Audio(2 * Second));
        await Task.Run(async () => { while (session.Diagnostics.DecodeCount < 1) await Task.Delay(5); }).WaitAsync(TimeSpan.FromSeconds(10));
        session.Enqueue(Audio(2 * Second));

        Assert.Equal("whole recording", await Finish(session, 4 * Second));
        Assert.True(session.SwitchedToPieces);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(1)]
    public async Task AnIncompleteLiveTranscriptIsReplacedByTheWholeRecording(int recordedSeconds)
    {
        var decisions = new List<string>();
        var session = Session((_, _) => throw new InvalidOperationException("decoder stopped"));
        session.Enqueue(Audio(Second));

        Assert.Equal("whole recording", await Finish(session, recordedSeconds * Second, decisions));
        Assert.StartsWith("whole_recording:", decisions[^1]);
    }

    [Fact]
    public async Task CancellingStillCancels()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var session = Session((_, _) => Task.FromResult(BufferedTranscriptionWindow.Aligned("hello", [new("hello", 0, 0.5)])));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BufferedDictationFinalizer.TranscribeOrRepeatAsync(
            session, Second, Task.FromResult, () => Task.FromResult("whole recording"), cancellationToken: cancelled.Token));
    }

    [Fact]
    public void ATextFieldFoundTooLateLeavesTheDictationToNormalPasting()
    {
        var statuses = new List<string>();
        using var transcription = new NativeTranscriptionClient(TranscriptionModelCatalog.DefaultModelId);
        var live = new WinUiLiveDictation(statuses.Add, _ => { }, transcription, (text, _) => text);
        live.Audio.Append(Audio(4 * Second));

        live.Complete(new AppendOnlyLiveDictationTarget(() => true, _ => true), () => _ => { });

        Assert.False(live.Stop());
        Assert.Null(live.Session);
        Assert.Null(live.Target);
        Assert.Contains("text will paste when you stop", statuses[^1]);
    }

    [Fact]
    public void WordTimesIgnoreTheUnusableDurationsOfTheRecognizer()
    {
        using var native = new NativeResult(["▁Good", "▁mor", "ning"], [0.2f, 0.6f, 0.8f]);
        Assert.All(native.Read().Durations, duration => Assert.True(duration > 1e30));

        var window = BufferedPreviewWindows.FromSherpa(native.Read(), requiresWordTimings: true);

        Assert.Equal(["Good", "morning"], window.Words.Select(word => word.Text.Trim()));
        Assert.Equal([0.2, 0.8], window.Words.Select(word => Math.Round(word.End, 3)));
    }

    [Theory]
    [InlineData(NativeAsrModelKind.SenseVoice, true)]
    [InlineData(NativeAsrModelKind.Whisper, true)]
    [InlineData(NativeAsrModelKind.CohereNano, false)]
    public void SenseVoiceOffersLiveTextWithoutWordTimes(NativeAsrModelKind kind, bool supported)
    {
        Assert.Equal(supported, BufferedLiveDictationSupport.Supports(kind));
        Assert.False(BufferedLiveDictationSupport.HasWordTimings(kind));
    }

    [Theory]
    [InlineData(true, "Kept shorter text.")]
    [InlineData(false, "the whole dictation")]
    public void ACleanupReplyThatWasCutOffIsNotUsed(bool finished, string expected) =>
        Assert.Equal(expected, NativeTextCleanupService.FinishedReplyOr("the whole dictation", " Kept shorter text. ", finished));

    private static BufferedTranscriptionSession Session(Func<float[], CancellationToken, Task<BufferedTranscriptionWindow>> decode) => new(
        decode: decode,
        decodeWithoutTimings: (_, _) => Task.FromResult("piece"),
        onUpdate: _ => { },
        onFailure: _ => { });

    private static Task<string> Finish(BufferedTranscriptionSession session, int recordedSamples, List<string>? decisions = null) =>
        BufferedDictationFinalizer.TranscribeOrRepeatAsync(
            session, recordedSamples, Task.FromResult, () => Task.FromResult("whole recording"), decision => decisions?.Add(decision));

    private static float[] Audio(int samples) => Enumerable.Repeat(0.2f, samples).ToArray();

    private sealed class NativeResult : IDisposable
    {
        private const float AddressReadAsSeconds = 1.6e38f;
        private readonly List<nint> _memory = [];
        private readonly nint _result;

        public NativeResult(string[] tokens, float[] timestamps)
        {
            _result = Allocate(16 * nint.Size);
            Marshal.WriteIntPtr(_result, 0, Bytes(Encoding.UTF8.GetBytes(string.Concat(tokens).Replace('▁', ' ').Trim() + "\0")));
            Marshal.WriteIntPtr(_result, 8, Floats(timestamps));
            Marshal.WriteInt32(_result, 16, tokens.Length);
            Marshal.WriteIntPtr(_result, 24, Bytes([.. tokens.SelectMany(token => Encoding.UTF8.GetBytes(token + "\0"))]));
            Marshal.WriteIntPtr(_result, 32, Floats([.. tokens.Select(_ => AddressReadAsSeconds)]));
        }

        public OfflineRecognizerResult Read() => new(_result);

        public void Dispose()
        {
            foreach (var memory in _memory) Marshal.FreeHGlobal(memory);
        }

        private nint Bytes(byte[] content)
        {
            var memory = Allocate(content.Length);
            Marshal.Copy(content, 0, memory, content.Length);
            return memory;
        }

        private nint Floats(float[] values) => Bytes(MemoryMarshal.AsBytes<float>(values).ToArray());

        private nint Allocate(int bytes)
        {
            var memory = Marshal.AllocHGlobal(bytes);
            Marshal.Copy(new byte[bytes], 0, memory, bytes);
            _memory.Add(memory);
            return memory;
        }
    }
}
