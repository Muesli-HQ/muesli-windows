namespace Muesli.Windows.Tests;

public sealed class NanoDictationWindowTests
{
    private const int Hz = 16_000;

    private static void Tone(float[] buffer, int offset, int length, float level)
    {
        for (int i = 0; i < length; i++)
            buffer[i + offset] = (i % 2 == 0 ? level : -level);
    }

    [Fact]
    public void KeepsQuietInitialAndFinalSyllablesAndTheInteriorPause()
    {
        var audio = new float[Hz * 8];
        Tone(audio, 2 * Hz, Hz / 5, 0.002f);
        Tone(audio, 3 * Hz, Hz / 2, 0.1f);
        Tone(audio, 5 * Hz, Hz / 2, 0.1f);
        Tone(audio, 6 * Hz, Hz / 5, 0.002f);
        var original = audio.ToArray();
        var window = NanoDictationWindow.Find(audio);
        Assert.Equal(Hz * 3 / 2, window.Start.Value);
        Assert.Equal(Hz * 67 / 10, window.End.Value);
        Assert.True(original.AsSpan().SequenceEqual(audio));
    }

    [Fact]
    public void DoesNotClipSpeechAtEitherEdgeOrRemovePauses()
    {
        var audio = new float[Hz * 5 + 13];
        Tone(audio, 0, Hz / 2, .1f);
        Tone(audio, audio.Length - Hz / 2, Hz / 2, .1f);
        AssertEntireClip(audio);
        Array.Clear(audio, 0, Hz);
        var window = NanoDictationWindow.Find(audio);
        Assert.True(window.Start.Value > 3 * Hz);
        Assert.Equal(audio.Length, window.End.GetOffset(audio.Length));
    }

    [Fact]
    public void DoesNotTrustSilenceClicksOrNoisyBackground()
    {
        var audio = new float[Hz * 5];
        AssertEntireClip(audio);
        audio[Hz] = .6f;
        audio[4 * Hz] = .4f;
        AssertEntireClip(audio);
        Tone(audio, 0, audio.Length, .02f);
        Tone(audio, 2 * Hz, Hz, .07f);
        AssertEntireClip(audio);
        Array.Clear(audio);
        Tone(audio, 2 * Hz, Hz, .2f);
        audio[11] = float.NaN;
        AssertEntireClip(audio);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(47999)]
    [InlineData(NativeOfflineAsrClient.MaxChunkSamples + 1)]
    public void PreservesVeryShortAndLongInputs(int length)
    {
        var audio = new float[length];
        if (length > 2 * Hz) Tone(audio, length / 2, Hz / 2, .1f);
        AssertEntireClip(audio);
    }

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, true, false)]
    public void AppliesOnlyToUntimedSingleChunkDictation(bool dictation, bool timed, bool single, bool expected)
    {
        var audio = new float[Hz * 4];
        Tone(audio, 2 * Hz, Hz / 2, .1f);
        var range = NanoDictationWindow.ForRequest(audio, dictation, timed, single);
        Assert.Equal(expected, range.GetOffsetAndLength(audio.Length).Length < audio.Length);
    }

    private static void AssertEntireClip(float[] audio) =>
        Assert.Equal((0, audio.Length), NanoDictationWindow.Find(audio).GetOffsetAndLength(audio.Length));
}
