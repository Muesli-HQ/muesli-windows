namespace Muesli.Windows.Services;

/// <summary>Keep a little context around short utterances without making Nano
/// decode several seconds of stationary room noise. Never splice interior audio.</summary>
internal static class NanoDictationWindow
{
    private const int Rate = 16_000;
    private const int Frame = Rate / 50; // 20 ms
    private const int Margin = Rate / 2;

    internal static Range ForRequest(ReadOnlySpan<float> audio, bool dictation, bool timed, bool singleChunk) =>
        dictation && !timed && singleChunk ? Find(audio) : Range.All;

    internal static Range Find(ReadOnlySpan<float> audio)
    {
        if (audio.Length < 3 * Rate || audio.Length > NativeOfflineAsrClient.MaxChunkSamples)
            return Range.All;

        var count = (audio.Length + Frame - 1) / Frame;
        Span<float> energy = stackalloc float[count];
        for (int i = 0; i < count; i++)
        {
            var chunk = audio.Slice(i * Frame, Math.Min(Frame, audio.Length - i * Frame));
            float sum = 0;
            foreach (float sample in chunk)
                sum += sample * sample;
            if (!float.IsFinite(sum)) return Range.All;
            energy[i] = sum / chunk.Length;
        }

        Span<float> ordered = stackalloc float[count];
        energy.CopyTo(ordered);
        ordered.Sort();
        float floor = ordered[count / 10];
        float signal = ordered[^5]; // ignore isolated clicks
        if (signal < 1e-9f || signal < floor * 100) return Range.All;

        // Be conservative with quiet words. A short loud transient must not define
        // either boundary, and high or fluctuating background keeps the full input.
        float boundary = Math.Max(floor * 6, signal * 0.0001f);
        int first = 0, last = count - 1;
        while (first < count && energy[first] <= boundary) first++;
        while (last >= first && energy[last] <= boundary) last--;
        if (last - first < 9) return Range.All;

        int start = first * Frame;
        int end = (last + 1) * Frame;
        start = start >= Rate ? start - Margin : 0;
        end = audio.Length - end >= Rate ? end + Margin : audio.Length;
        return start..end;
    }
}
