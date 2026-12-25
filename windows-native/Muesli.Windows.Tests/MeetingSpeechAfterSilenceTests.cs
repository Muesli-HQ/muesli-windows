using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingSpeechAfterSilenceTests
{
    private const int SampleRate = 16000;
    private const int LongestPieceSeconds = 16;

    [Theory]
    [InlineData(0.6)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(40)]
    public async Task EveryTurnReachesTheRecognizerCompleteAfterASilence(double silenceSeconds)
    {
        var turns = new List<(long Start, long End)>();
        var position = SampleRate;
        for (var turn = 0; turn < 12; turn++)
        {
            var end = position + (int)((1.5 + turn) * SampleRate);
            turns.Add((position, end));
            position = end + (int)(silenceSeconds * SampleRate);
        }

        var heard = await HearAsync(turns, position + SampleRate);

        Assert.Equal(turns.Sum(turn => turn.End - turn.Start), heard.Sum(piece => piece.Speech));
        Assert.All(heard, piece => Assert.True(piece.Speech > piece.Total / 2));
    }

    [Fact]
    public async Task SpeechWithoutAPauseIsCutIntoPiecesAndNeverDropped()
    {
        var turn = (Start: (long)SampleRate, End: 60L * SampleRate);

        var heard = await HearAsync([turn], 62 * SampleRate);

        Assert.Equal(turn.End - turn.Start, heard.Sum(piece => piece.Speech));
        Assert.All(heard, piece => Assert.True(piece.Total <= LongestPieceSeconds * SampleRate));
    }

    private static async Task<List<(int Speech, int Total)>> HearAsync(IReadOnlyList<(long Start, long End)> turns, int length)
    {
        var audio = new float[length];
        foreach (var (start, end) in turns) Array.Fill(audio, 0.5f, (int)start, (int)(end - start));
        var heard = new List<(int Speech, int Total)>();
        var transcriber = new MeetingRollingTranscriber(wav =>
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(wav.AsSpan(44));
            var speech = 0;
            foreach (var sample in samples) if (sample > 1000) speech++;
            heard.Add((speech, samples.Length));
            return Task.FromResult(new TranscriptionResult("words"));
        }, vad: new TurnVad(turns));
        for (var at = 0; at < audio.Length; at += 1600)
        {
            transcriber.Feed(new(LiveTranscriptChannel.Microphone, audio[at..Math.Min(audio.Length, at + 1600)], at));
            await Task.Yield();
        }
        await transcriber.FinishAsync();
        return heard;
    }

    private sealed class TurnVad(IReadOnlyList<(long Start, long End)> turns) : ILiveVad
    {
        private const int SpeechBeforeTrigger = SampleRate / 4;
        private const int SilenceBeforeEnd = SampleRate / 2;
        private long _position;
        private int _next;

        public bool IsSpeaking(LiveTranscriptChannel channel) =>
            turns.Any(turn => _position >= turn.Start + SpeechBeforeTrigger && _position < turn.End + SilenceBeforeEnd);

        public IReadOnlyList<(long StartSample, long EndSample)> Feed(LiveTranscriptChannel channel, float[] samples)
        {
            _position += samples.Length;
            return _next < turns.Count && _position >= turns[_next].End + SilenceBeforeEnd ? [turns[_next++]] : [];
        }

        public IReadOnlyList<(long StartSample, long EndSample)> Finish(LiveTranscriptChannel channel) => [];

        public void Dispose() { }
    }
}
