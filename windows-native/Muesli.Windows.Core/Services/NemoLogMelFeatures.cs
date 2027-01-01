namespace Muesli.Windows.Services;

/// <summary>
/// The 128-bin log-mel features Cohere Transcribe was trained on, matching NeMo and
/// kaldi-native-fbank's <c>OnlineNemoFbank</c>: 0.97 pre-emphasis, a centered zero-padded 512-point
/// STFT with a symmetric 25 ms Hann window every 10 ms, Slaney mel filters over 0-8 kHz,
/// log(power + 2^-24), then each bin normalized over the clip. Dither is left out so the same audio
/// always gives the same text.
/// </summary>
internal static class NemoLogMelFeatures
{
    public const int MelBins = 128;

    private const int SampleRate = 16000;
    private const int FftSize = 512;
    private const int WindowSize = 400;
    private const int HopSize = 160;
    private const int SpectrumBins = FftSize / 2 + 1;
    private const float PreEmphasis = 0.97f;
    private const float LogGuard = 1f / (1 << 24);

    private static readonly double[] Window = BuildWindow();
    private static readonly (int Start, float[] Weights)[] Filters = BuildSlaneyFilters();
    private static readonly double[] Cosines = [.. Enumerable.Range(0, FftSize / 2).Select(i => Math.Cos(2 * Math.PI * i / FftSize))];
    private static readonly double[] Sines = [.. Enumerable.Range(0, FftSize / 2).Select(i => -Math.Sin(2 * Math.PI * i / FftSize))];

    /// <summary>Returns the features laid out as [frame][mel bin].</summary>
    public static float[] Compute(ReadOnlySpan<float> samples, out int frames)
    {
        frames = samples.Length / HopSize;
        var features = new float[MelBins * frames];
        var real = new double[FftSize];
        var imaginary = new double[FftSize];
        var power = new double[SpectrumBins];
        for (var frame = 0; frame < frames; frame++)
        {
            var start = frame * HopSize - FftSize / 2;
            for (var i = 0; i < FftSize; i++)
            {
                var index = start + i;
                var sample = index < 0 || index >= samples.Length
                    ? 0f
                    : index == 0 ? samples[0] : samples[index] - PreEmphasis * samples[index - 1];
                real[i] = sample * Window[i];
                imaginary[i] = 0;
            }

            Transform(real, imaginary);
            for (var bin = 0; bin < SpectrumBins; bin++)
            {
                power[bin] = real[bin] * real[bin] + imaginary[bin] * imaginary[bin];
            }

            for (var mel = 0; mel < MelBins; mel++)
            {
                var (first, weights) = Filters[mel];
                double energy = 0;
                for (var i = 0; i < weights.Length; i++)
                {
                    energy += weights[i] * power[first + i];
                }

                features[frame * MelBins + mel] = (float)Math.Log(energy + LogGuard);
            }
        }

        for (var mel = 0; mel < MelBins && frames > 1; mel++)
        {
            Normalize(features, mel);
        }

        return features;
    }

    // The Nano SIMD frontend uses private copies of the exact training tables.
    internal static (double[] Window, double[] Cos, double[] Sin, int[] Ranges, float[] Weights) CopyTables()
    {
        var ranges = new int[2 * MelBins];
        var matrix = new float[MelBins * SpectrumBins];
        for (int i = 0; i < MelBins; i++)
        {
            var (first, weights) = Filters[i];
            ranges[i * 2] = first;
            ranges[i * 2 + 1] = first + weights.Length;
            weights.CopyTo(matrix, i * SpectrumBins + first);
        }
        return ([.. Window], [.. Cosines], [.. Sines], ranges, matrix);
    }

    internal static void Normalize(float[] features, int mel)
    {
        // Measured from the first value, so a constant bin comes out as exactly zero.
        var frames = features.Length / MelBins;
        double reference = features[mel], sum = 0, squares = 0;
        for (var i = mel; i < features.Length; i += MelBins)
        {
            sum += features[i] - reference;
        }

        var mean = reference + sum / frames;
        for (var i = mel; i < features.Length; i += MelBins)
        {
            squares += (features[i] - mean) * (features[i] - mean);
        }

        var deviation = Math.Sqrt(squares / (frames - 1)) + 1e-5;
        for (var i = mel; i < features.Length; i += MelBins)
        {
            features[i] = (float)((features[i] - mean) / deviation);
        }
    }

    /// <summary>In-place radix-2 FFT of <see cref="FftSize"/> points.</summary>
    internal static void Transform(double[] real, double[] imaginary)
    {
        for (int i = 1, j = 0; i < FftSize; i++)
        {
            var bit = FftSize >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }

            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
            }
        }

        for (var length = 2; length <= FftSize; length <<= 1)
        {
            var half = length / 2;
            var step = FftSize / length;
            for (var start = 0; start < FftSize; start += length)
            {
                for (var k = 0; k < half; k++)
                {
                    double cosine = Cosines[k * step], sine = Sines[k * step];
                    int even = start + k, odd = even + half;
                    var oddReal = real[odd] * cosine - imaginary[odd] * sine;
                    var oddImaginary = real[odd] * sine + imaginary[odd] * cosine;
                    real[odd] = real[even] - oddReal;
                    imaginary[odd] = imaginary[even] - oddImaginary;
                    real[even] += oddReal;
                    imaginary[even] += oddImaginary;
                }
            }
        }
    }

    private static double[] BuildWindow()
    {
        var window = new double[FftSize];
        const int pad = (FftSize - WindowSize) / 2;
        for (var i = 0; i < WindowSize; i++)
        {
            window[pad + i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowSize - 1));
        }

        return window;
    }

    private static (int Start, float[] Weights)[] BuildSlaneyFilters()
    {
        // librosa.filters.mel(htk=False, norm="slaney"): linear below 1 kHz, logarithmic above, and
        // each triangle scaled to unit area.
        const double linearStep = 200.0 / 3, breakHz = 1000, breakMel = breakHz / linearStep;
        var logStep = Math.Log(6.4) / 27;
        double ToMel(double hz) => hz < breakHz ? hz / linearStep : breakMel + Math.Log(hz / breakHz) / logStep;
        double ToHz(double mel) => mel < breakMel ? mel * linearStep : breakHz * Math.Exp(logStep * (mel - breakMel));

        var top = ToMel(SampleRate / 2.0);
        var edges = Enumerable.Range(0, MelBins + 2).Select(i => ToHz(top * i / (MelBins + 1))).ToArray();
        var filters = new (int, float[])[MelBins];
        for (var mel = 0; mel < MelBins; mel++)
        {
            double left = edges[mel], center = edges[mel + 1], right = edges[mel + 2];
            var weights = Enumerable.Range(0, SpectrumBins)
                .Select(bin =>
                {
                    var hz = bin * (double)SampleRate / FftSize;
                    var height = Math.Min((hz - left) / (center - left), (right - hz) / (right - center));
                    return (float)(Math.Max(0, height) * 2 / (right - left));
                })
                .ToArray();
            var first = Math.Max(0, Array.FindIndex(weights, weight => weight > 0));
            var last = Array.FindLastIndex(weights, weight => weight > 0);
            filters[mel] = (first, last < first ? [] : weights[first..(last + 1)]);
        }

        return filters;
    }
}
