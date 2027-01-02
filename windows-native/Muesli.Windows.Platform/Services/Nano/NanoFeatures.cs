using System.Runtime.InteropServices;

namespace Muesli.Windows.Services;

internal static unsafe class NanoFeatures
{
    private static class Mel
    {
        static Mel() { }

        private static readonly nint Library = NanoRuntime.Module;
        internal static readonly delegate* unmanaged<float*, nuint, double*, double*, double*, int*, float*,
            float*, nuint, nuint, nuint, int> Compute =
            (delegate* unmanaged<float*, nuint, double*, double*, double*, int*, float*,
                float*, nuint, nuint, nuint, int>)NativeLibrary.GetExport(Library, "mk_mel");

        internal static readonly (double[] Window, double[] Cos, double[] Sin, int[] Ranges, float[] Weights)
            Tables = NemoLogMelFeatures.CopyTables();
    }

    internal static float[] Extract(ReadOnlySpan<float> samples, out int frames)
    {
        if (samples.Length > 35 * 16000) throw new ArgumentOutOfRangeException(nameof(samples));
        frames = samples.Length / 160;
        if (frames == 0) return [];
        var tables = Mel.Tables;
        int n = frames, count = samples.Length;
        float[] features = new float[n * 128];
        var kernel = Mel.Compute;
        // Only integer addresses escape into the synchronous parallel loop. All
        // pinned arrays stay alive until every worker has joined, even on failure.
        fixed (float* input = samples, result = features, weights = tables.Weights)
        fixed (double* window = tables.Window, cosine = tables.Cos, sine = tables.Sin)
        fixed (int* ranges = tables.Ranges)
        {
            nint x = (nint)input, y = (nint)result, w = (nint)weights, z = (nint)ranges;
            nint win = (nint)window, cos = (nint)cosine, sin = (nint)sine;
            int workers = Math.Clamp(n / 160, 1, 4);
            void Run(int index)
            {
                if (kernel((float*)x, (nuint)count, (double*)win, (double*)cos, (double*)sin,
                    (int*)z, (float*)w, (float*)y, (nuint)features.Length, (nuint)(index*n/workers),
                    (nuint)((index+1)*n/workers)) != 1)
                    throw new InvalidOperationException("Native mel computation failed.");
            }
            if (workers == 1) Run(0);
            else Parallel.For(0, workers, Run);
        }
        if (n > 1)
            for (int bin = 0; bin < 128; bin++)
                NemoLogMelFeatures.Normalize(features, bin);
        return features;
    }
}
