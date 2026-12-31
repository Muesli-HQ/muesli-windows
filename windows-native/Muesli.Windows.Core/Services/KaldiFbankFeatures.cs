namespace Muesli.Windows.Services;

/// <summary>
/// Kaldi's 80-bin log-mel filterbank as icefall-style models are trained on it: 25 ms Povey windows
/// every 10 ms, mirrored at the edges (<c>snip_edges=false</c>), the mean removed and 0.97 pre-emphasis
/// applied per window, HTK mel triangles over 20-7600 Hz, then log(power). Samples stay in -1..1.
/// Dither is left out so the same audio always gives the same text.
/// </summary>
internal static class KaldiFbankFeatures
{
    public const int MelBins = 80;

    private const int SampleRate = 16000;
    private const int FftSize = 512;
    private const int WindowSize = 400;
    private const int HopSize = 160;
    private const double LowHz = 20;
    private const double HighHz = SampleRate / 2.0 - 400;
    private const double PreEmphasis = 0.97;
    private const double EnergyFloor = 1.1920928955078125e-07; // float epsilon

    private static readonly double[] Window =
        [.. Enumerable.Range(0, WindowSize).Select(i => Math.Pow(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowSize - 1)), 0.85))];
    private static readonly double[][] Filters = BuildFilters();

    /// <summary>Returns the features laid out as [frame][mel bin].</summary>
    public static float[] Compute(ReadOnlySpan<float> samples, out int frames)
    {
        frames = (samples.Length + HopSize / 2) / HopSize;
        var features = new float[frames * MelBins];
        var real = new double[FftSize];
        var imaginary = new double[FftSize];
        for (var frame = 0; frame < frames; frame++)
        {
            Array.Clear(real);
            Array.Clear(imaginary);
            var start = frame * HopSize + HopSize / 2 - WindowSize / 2;
            double mean = 0;
            for (var i = 0; i < WindowSize; i++)
            {
                real[i] = samples[Mirror(start + i, samples.Length)];
                mean += real[i] / WindowSize;
            }

            // Backwards, so each sample still sees its unmodified neighbour.
            for (var i = WindowSize - 1; i >= 0; i--)
            {
                real[i] = (real[i] - mean - PreEmphasis * (real[Math.Max(0, i - 1)] - mean)) * Window[i];
            }

            NemoLogMelFeatures.Transform(real, imaginary);
            for (var mel = 0; mel < MelBins; mel++)
            {
                double energy = 0;
                for (var bin = 0; bin < FftSize / 2; bin++)
                {
                    energy += Filters[mel][bin] * (real[bin] * real[bin] + imaginary[bin] * imaginary[bin]);
                }

                features[frame * MelBins + mel] = (float)Math.Log(Math.Max(energy, EnergyFloor));
            }
        }

        return features;
    }

    /// <summary>Reads past either end of the audio as its mirror image, however short the audio is.</summary>
    private static int Mirror(int index, int length)
    {
        while (index < 0 || index >= length)
        {
            index = index < 0 ? -index - 1 : 2 * length - 1 - index;
        }

        return index;
    }

    private static double[][] BuildFilters()
    {
        static double ToMel(double hz) => 1127 * Math.Log(1 + hz / 700);

        double low = ToMel(LowHz), step = (ToMel(HighHz) - low) / (MelBins + 1);
        return [.. Enumerable.Range(0, MelBins).Select(mel => Enumerable.Range(0, FftSize / 2)
            .Select(bin =>
            {
                // How far this frequency is from the triangle's center, in triangle half-widths.
                var distance = Math.Abs((ToMel(bin * (double)SampleRate / FftSize) - low) / step - (mel + 1));
                return Math.Max(0, 1 - distance);
            })
            .ToArray())];
    }
}
