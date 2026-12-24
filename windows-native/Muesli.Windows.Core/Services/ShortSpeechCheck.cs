using System.Numerics.Tensors;
using SherpaOnnx;

namespace Muesli.Windows.Services;

/// <summary>
/// Spots recordings under two seconds that hold no speech, such as an accidental key press.
/// Cohere Transcribe answers half a second of key clicks with "Yeah."; longer noise comes back empty
/// on its own. macOS runs the same kind of check before Cohere. Whenever the detector is not
/// available the audio is transcribed: losing words is worse than one stray word.
/// </summary>
internal sealed class ShortSpeechCheck : IDisposable
{
    internal const int MaximumSamples = 2 * 16_000;

    // The detector needs some audio around a word to settle and to see it end.
    private const int Padding = 4_000;

    private readonly object _gate = new();
    private Task<VoiceActivityDetector>? _detector;
    private bool _disposed;

    /// <summary>Loads the shared speech detector in the background, downloading its 0.6 MB file if missing.</summary>
    public void Prepare()
    {
        lock (_gate)
        {
            if (_disposed || _detector is { IsFaulted: false, IsCanceled: false })
            {
                return;
            }

            _detector = Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                return Load(await StreamingModelInstaller.PrepareMeetingVadAsync(timeout.Token).ConfigureAwait(false));
            });
            // Observed here; a failure only means that short audio is not checked.
            _ = _detector.ContinueWith(
                failed => _ = failed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public bool IsKnownToBeSilent(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            return !_disposed &&
                   samples.Length is > 0 and < MaximumSamples &&
                   _detector is { IsCompletedSuccessfully: true } ready &&
                   !HasSpeech(ready.Result, samples);
        }
    }

    internal static VoiceActivityDetector Load(string modelPath)
    {
        // Every other speech component loads the packaged runtime through the same gate.
        NativeSherpaRuntime.UseLoadedOnnxRuntime();
        var config = new VadModelConfig { SampleRate = 16000, NumThreads = 1, Provider = "cpu", Debug = 0 };
        config.SileroVad.Model = modelPath;
        config.SileroVad.Threshold = 0.5f;
        config.SileroVad.MinSilenceDuration = 0.1f;
        // Short enough for a single "no".
        config.SileroVad.MinSpeechDuration = 0.05f;
        config.SileroVad.WindowSize = 512;
        return new VoiceActivityDetector(config, 30);
    }

    internal static bool HasSpeech(VoiceActivityDetector detector, ReadOnlySpan<float> samples)
    {
        var peak = Math.Abs(TensorPrimitives.MaxMagnitude(samples));
        if (peak == 0)
        {
            return false;
        }

        // The detector misses quiet microphones, so it always hears the recording at the same level.
        var padded = new float[samples.Length + 2 * Padding];
        TensorPrimitives.Multiply(samples, 0.5f / peak, padded.AsSpan(Padding, samples.Length));
        detector.Reset();
        detector.AcceptWaveform(padded);
        detector.Flush();
        var found = !detector.IsEmpty();
        detector.Clear();
        return found;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _ = _detector?.ContinueWith(
                loaded => loaded.Result.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
