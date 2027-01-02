using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.Wave;
using SharpCompress.Archives;
using SherpaOnnx;

namespace Muesli.Windows.Services;

/// <summary>
/// Runs every model except Parakeet v3 in <see cref="TranscriptionModelCatalog"/> through
/// the same native sherpa-onnx runtime used by the rest of the Windows app. Cohere Transcribe 2 and
/// TinyASR use only that runtime's ONNX Runtime library, see <see cref="CohereTranscribe2Recognizer"/>
/// and <see cref="TinyAsrRecognizer"/>.
/// </summary>
public sealed class NativeOfflineAsrClient : ITranscriptionModelSession
{
    /// <summary>Longest audio decoded in one pass. Longer recordings are decoded in pieces.</summary>
    internal const int MaxChunkSamples = 16000 * 25;
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);
    private readonly TranscriptionModelDefinition _model;
    private readonly SemaphoreSlim _recognizerGate = new(1, 1);
    private OfflineRecognizer? _recognizer;
    private ICohereNanoRecognizer? _cohere2;
    // The Windows host registers this once, before creating the first model session.
    internal static Func<string, int, ICohereNanoRecognizer>? NanoFactory { private get; set; }

    internal static int NanoThreads(int logicalProcessors) => Math.Clamp(logicalProcessors / 2, 1, 6);

    private bool UsingGgml => _cohere2 is not null && NanoModelPack.IsGguf(_model);
    private int ActiveThreads => UsingGgml ? NanoThreads(Environment.ProcessorCount) : ThreadCount(_provider);
    private string ActiveEngine => UsingGgml ? "muesli-ggml" :
        _recognizer is not null ? "native-sherpa-onnx" : "native-onnxruntime";
    private TinyAsrRecognizer? _tinyAsr;
    private string _provider = "not initialized";
    private long _modelLoadMs;
    private long _warmupMs;
    // When a model that bypasses sherpa-onnx last ran; null until its first inference after loading.
    private long? _lastDirectRun;
    private readonly ShortSpeechCheck _shortSpeech = new();
    private bool _disposed;

    public NativeOfflineAsrClient(TranscriptionModelDefinition model)
    {
        if (model.Kind == NativeAsrModelKind.Parakeet)
        {
            throw new ArgumentException("The legacy Parakeet v3 entry uses NativeParakeetClient.", nameof(model));
        }

        _model = model;
    }

    internal const string VerificationStampName = ".muesli-verified.json";

    /// <summary>
    /// For a background install: asked once the setup lock is held, before anything is written. Another
    /// Muesli process may have deleted the model while this one waited for the lock.
    /// </summary>
    internal Func<bool>? StillWanted { get; init; }

    public bool IsModelVerified => _model.IsCached && TryUseVerificationStamp(VerificationPath);
    private string VerificationPath => Path.Combine(_model.ModelPath, VerificationStampName);
    internal bool IsGgmlLoaded => UsingGgml;
    private bool IsLoaded => _recognizer is not null || _cohere2 is not null || _tinyAsr is not null;

    public async Task<ModelOperationResult> PrepareModelAsync(
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!NanoModelPack.IsGguf(_model) && !NativeParakeetClient.IsRuntimeAvailable)
        {
            return new ModelOperationResult("The native sherpa-onnx runtime is unavailable.", _model.ModelPath);
        }

        await EnsureModelFilesAsync(progress, cancellationToken);
        return new ModelOperationResult($"{_model.DisplayName} is downloaded and verified.", _model.ModelPath);
    }

    public async Task<ModelOperationResult> VerifyModelAsync(
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_model.IsCached)
        {
            throw new InvalidOperationException($"{_model.DisplayName} is not downloaded at '{_model.ModelPath}'.");
        }

        await VerifyRequiredFilesAsync(_model.ModelPath, progress, cancellationToken);
        await WriteVerificationStampAsync(VerificationPath, cancellationToken);
        return new ModelOperationResult($"{_model.DisplayName} passed SHA-256 verification.", _model.ModelPath);
    }

    public async Task DeleteModelAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_model.HasTwoFormats)
        {
            // Before the locks: staging holds them while it downloads.
            await NanoStaging.StopAsync(cancellationToken);
        }

        await _recognizerGate.WaitAsync(cancellationToken);
        try
        {
            ReleaseRecognizer();
            await DownloadGate.WaitAsync(cancellationToken);
            FileStream? processLock = null;
            try
            {
                Directory.CreateDirectory(TranscriptionModelCatalog.ModelCacheDirectory);
                processLock = await CrossProcessFileLock.AcquireAsync(
                    Path.Combine(TranscriptionModelCatalog.ModelCacheDirectory, $".muesli-{_model.Id}-setup.lock"),
                    TimeSpan.FromMinutes(30),
                    cancellationToken);
                if (_model.HasTwoFormats)
                {
                    // Both formats use this lock, because it is named after the model ID.
                    NanoModelPack.DeleteFiles(_model);
                    return;
                }

                if (Directory.Exists(_model.ModelPath))
                {
                    Directory.Delete(_model.ModelPath, recursive: true);
                }

                // Also discard a paused or unfinished download.
                if (Directory.Exists(_model.ResumePath))
                {
                    Directory.Delete(_model.ResumePath, recursive: true);
                }
            }
            finally
            {
                processLock?.Dispose();
                DownloadGate.Release();
            }
        }
        finally
        {
            _recognizerGate.Release();
        }
    }

    public async Task<ModelOperationResult> EnsureModelAsync(
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!NanoModelPack.IsGguf(_model) && !NativeParakeetClient.IsRuntimeAvailable)
        {
            return new ModelOperationResult("The native sherpa-onnx runtime is unavailable.", _model.ModelPath);
        }

        await EnsureModelFilesAsync(progress, cancellationToken);
        return await InitializeAsync();
    }

    public async Task<ModelOperationResult> InitializeAsync()
    {
        if (!IsModelVerified)
        {
            return new ModelOperationResult($"{_model.DisplayName} is not downloaded and verified.", _model.ModelPath);
        }

        await _recognizerGate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                ThrowIfDisposed();
                var reused = IsLoaded;
                EnsureRecognizer();
                WarmUpDirectModel();
                return new ModelOperationResult(
                    $"{_model.DisplayName} is ready on {_provider}.",
                    string.Join(
                        Environment.NewLine,
                        $"Model: {_model.DisplayName}",
                        $"Model ID: {_model.Id}",
                        $"Model directory: {_model.ModelPath}",
                        $"Provider: {_provider}",
                        $"ASR engine: {ActiveEngine}",
                        $"Threads: {ActiveThreads}",
                        $"Model instance reused: {reused}",
                        $"Initial model load ms: {_modelLoadMs}",
                        $"Warm-up inference ms: {_warmupMs}"));
            });
        }
        finally
        {
            _recognizerGate.Release();
        }
    }

    public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords)
    {
        return Task.Run(async () =>
        {
            await using var stream = new MemoryStream(audioBytes);
            using var reader = new WaveFileReader(stream);
            var samples = SpeechAudio.ReadWav(reader, out var durationMs, sourceBytes: audioBytes.Length);
            return await TranscribeSamplesAsync("Dictation", samples, durationMs, "memory WAV", timeWords);
        });
    }

    public Task<TranscriptionResult> TranscribeFileAsync(
        string title,
        string filePath,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool timeWords = true)
    {
        return Task.Run(async () =>
        {
            var preprocessing = Stopwatch.StartNew();
            var samples = SpeechAudio.ReadFile(filePath, out var durationMs, out var format, progress, cancellationToken);
            preprocessing.Stop();
            return await TranscribeSamplesAsync(
                title,
                samples,
                durationMs,
                $"{format} to 16 kHz mono ({preprocessing.ElapsedMilliseconds} ms)",
                timeWords,
                progress,
                cancellationToken);
        }, cancellationToken);
    }

    private async Task<TranscriptionResult> TranscribeSamplesAsync(
        string title,
        float[] samples,
        int durationMs,
        string preprocessing,
        bool timeWords,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsModelVerified)
        {
            throw new InvalidOperationException($"{_model.DisplayName} is not downloaded and verified. Prepare it from Models first.");
        }

        await _recognizerGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                ThrowIfDisposed();
                var reused = IsLoaded;
                EnsureRecognizer();
                // Read once, so a change made meanwhile never splits one recording between languages.
                var language = TranscriptionLanguageSelection.Resolve(_model);
                var inference = Stopwatch.StartNew();
                const int sampleRate = 16000;
                const int chunkSamples = MaxChunkSamples;
                var texts = new List<string>();
                var segments = new List<TranscriptSegment>();
                var timestampModes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var chunkCount = 0;
                var throttle = new ThrottledTranscriptionProgress(progress);
                int length;
                for (var offset = 0; offset < samples.Length; offset += length)
                {
                    // Decoding is chunked, so cancellation lands within one chunk rather than at the
                    // end of the file. Partial work is discarded: the caller gets no transcript at all.
                    cancellationToken.ThrowIfCancellationRequested();
                    throttle.Report(TranscriptionStage.Transcribing, offset / (double)samples.Length);
                    length = _recognizer is not null
                        ? Math.Min(chunkSamples, samples.Length - offset)
                        : QuietChunkLength(samples.AsSpan(offset), chunkSamples);
                    var chunk = samples.AsSpan(offset, length).ToArray();
                    using var stream = _recognizer?.CreateStream();
                    stream?.AcceptWaveform(sampleRate, chunk);
                    if (stream is not null)
                    {
                        _recognizer!.Decode(stream);
                    }

                    var result = stream?.Result;
                    (string Text, IReadOnlyList<TimedWord>? Words)? transcript =
                        result is null ? TranscribeDirectly(chunk, language, timeWords,
                            title == "Dictation", chunk.Length == samples.Length) : null;
                    var words = transcript?.Words;
                    var chunkText = TranscriptionEngineArtifactsFilter.StripControls(transcript?.Text ?? result?.Text, _model.Kind).Trim();
                    if (!string.IsNullOrWhiteSpace(chunkText))
                    {
                        texts.Add(chunkText);
                    }

                    var chunkDurationMs = (int)Math.Round(length * 1000.0 / sampleRate);
                    var chunkStartMs = (int)Math.Round(offset * 1000.0 / sampleRate);
                    var chunkSegmentation = ParakeetTimestampSegmenter.Build(
                        title,
                        chunkText,
                        words?.Select(word => word.Text).ToArray() ?? result?.Tokens,
                        words?.Select(word => word.Start).ToArray() ?? result?.Timestamps,
                        words?.Select(word => word.Duration).ToArray() ?? result?.Durations,
                        chunkDurationMs, _model.Kind);
                    timestampModes.Add(chunkSegmentation.Mode);
                    foreach (var segment in chunkSegmentation.Segments)
                    {
                        segments.Add(segment with
                        {
                            Id = $"{_model.Id}_{chunkCount}_{segment.Id}",
                            StartMs = Math.Clamp(segment.StartMs + chunkStartMs, 0, durationMs),
                            EndMs = Math.Clamp(segment.EndMs + chunkStartMs, 0, durationMs)
                        });
                    }

                    chunkCount++;
                }
                inference.Stop();

                var text = string.Join(" ", texts).Trim();
                var inferenceMs = Math.Max(1, (int)inference.ElapsedMilliseconds);
                return new TranscriptionResult(
                    text,
                    string.Join(
                        Environment.NewLine,
                        $"ASR engine: {ActiveEngine}",
                        $"Model: {_model.DisplayName}",
                        $"Model ID: {_model.Id}",
                        $"Model directory: {_model.ModelPath}",
                        $"Backend: {_provider}",
                        $"Threads: {ActiveThreads}",
                        $"Language mode: {language}",
                        $"Model instance reused: {reused}",
                        $"Audio preprocessing: {preprocessing}",
                        $"Audio duration ms: {durationMs}",
                        $"Inference duration ms: {inferenceMs}",
                        $"Decode chunks: {chunkCount} (25 second maximum)",
                        $"Segments: {segments.Count}",
                        $"Timestamp segmentation: {string.Join(", ", timestampModes)}"),
                    durationMs,
                    segments);
            });
        }
        finally
        {
            _recognizerGate.Release();
        }
    }

    private void EnsureRecognizer()
    {
        if (IsLoaded)
        {
            return;
        }

        const ExecutionProviderRole role = ExecutionProviderRole.OfflineTranscription;
        if (_model.Kind is NativeAsrModelKind.CohereTranscribe2 or NativeAsrModelKind.TinyAsr)
        {
            LoadDirectModel(role);
            return;
        }

        var candidates = ExecutionProviderService.PreferredProviders(role, _model.Kind);
        Exception? lastError = null;
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            var started = Stopwatch.StartNew();
            try
            {
                ProviderEvidence? evidence = null;
                if (candidate.IsGpu)
                {
                    if (!ExecutionProviderService.TryGetQualifiedCudaEvidence(_model.Id, out var cachedEvidence))
                    {
                        // The first CUDA use on this machine runs a real warm-up decode with ONNX
                        // Runtime profiling enabled. The profile proves which execution provider
                        // actually executed the graph; a request alone is never accepted.
                        var probe = ExecutionProviderService.BeginWarmUp(candidate.Provider, _model.Id);
                        try
                        {
                            using (var probeRecognizer = new OfflineRecognizer(BuildRecognizerConfig(probe.ProviderString)))
                            {
                                WarmUp(probeRecognizer);
                            }

                            var probed = probe.Complete();
                            if (!probed.ConfirmedGpuInference)
                            {
                                lastError = new InvalidOperationException(probed.Detail);
                                ExecutionProviderService.RecordFailure(role, candidate.Provider, _model.Id, started.ElapsedMilliseconds, probed.Detail);
                                continue;
                            }

                            ExecutionProviderService.StoreQualifiedCudaEvidence(_model.Id, probed);
                            evidence = probed;
                        }
                        catch (Exception probeException)
                        {
                            probe.Abandon(probeException);
                            throw;
                        }
                    }
                    else
                    {
                        evidence = cachedEvidence;
                    }
                }

                var loadStarted = Stopwatch.StartNew();
                var recognizer = new OfflineRecognizer(BuildRecognizerConfig(candidate.Provider));
                loadStarted.Stop();
                _recognizer = recognizer;
                _provider = candidate.Provider;
                _modelLoadMs = loadStarted.ElapsedMilliseconds;
                ExecutionProviderService.RecordActive(role, candidate.Provider, _model.Id, _modelLoadMs, evidence);
                if (candidate.IsGpu && index > 0)
                {
                    ExecutionProviderService.RecordFallback(role, _model.Id, "cuda", "CUDA bundle was not loadable.");
                }

                return;
            }
            catch (Exception exception)
            {
                lastError = exception;
                ExecutionProviderService.RecordFailure(role, candidate.Provider, _model.Id, started.ElapsedMilliseconds, exception.Message);
                if (ExecutionProviderService.Preference == ExecutionProviderPreference.Cuda && index + 1 < candidates.Count)
                {
                    ExecutionProviderService.RecordFallback(role, _model.Id, candidate.Provider, exception.Message);
                }
            }
        }

        throw new InvalidOperationException($"{_model.DisplayName} could not initialize on an available execution provider.", lastError);
    }

    /// <summary>These models have only a CPU path, so a CUDA preference does not apply to them.</summary>
    private void LoadDirectModel(ExecutionProviderRole role)
    {
        const string provider = ExecutionProviderService.CpuProvider;
        string FilePath(string name) => Path.Combine(_model.ModelPath, name);

        var started = Stopwatch.StartNew();
        try
        {
            if (_model.Kind == NativeAsrModelKind.TinyAsr)
            {
                // Every file of a pack is in one folder.
                _tinyAsr = new TinyAsrRecognizer(_model.ModelPath, _model.RequiredFiles, ThreadCount(provider));
            }
            else
            {
                if (NanoModelPack.IsGguf(_model))
                {
                    var factory = NanoFactory ?? throw new PlatformNotSupportedException(
                        "No compatible Nano runtime is available.");
                    _cohere2 = factory(FilePath(NanoModelPack.FileName), NanoThreads(Environment.ProcessorCount));
                }
                else
                {
                    _cohere2 = new CohereTranscribe2Recognizer(
                        FilePath("onnx/encoder_model_q4.onnx"),
                        FilePath("onnx/decoder_model_merged_q4.onnx"),
                        FilePath("tokenizer.json"),
                        FilePath("alignment_tokenizer/tokenizer.json"),
                        ThreadCount(provider));
                }
            }
        }
        catch (Exception exception)
        {
            ExecutionProviderService.RecordFailure(role, provider, _model.Id, started.ElapsedMilliseconds, exception.Message);
            throw new InvalidOperationException($"{_model.DisplayName} could not be loaded on the CPU.", exception);
        }

        _provider = provider;
        _modelLoadMs = started.ElapsedMilliseconds;
        ExecutionProviderService.RecordActive(role, provider, _model.Id, _modelLoadMs, null);
        if (_cohere2 is not null)
        {
            // TinyASR returns nothing for key clicks on its own.
            _shortSpeech.Prepare();
        }
    }

    /// <summary>
    /// The first inference after loading costs up to a second more than the next ones, and weights
    /// Windows paged out while idle cost more again. Initialization runs when the model is selected
    /// and when the dictation key goes down, so that cost is paid before the user is waiting.
    /// </summary>
    private void WarmUpDirectModel()
    {
        if (_recognizer is not null ||
            (_lastDirectRun is { } last && Stopwatch.GetElapsedTime(last) < NativeParakeetClient.RefreshAfterIdle))
        {
            return;
        }

        var started = Stopwatch.StartNew();
        if (_tinyAsr is not null)
        {
            _tinyAsr.Transcribe(WarmUpAudio(), TranscriptionLanguageSelection.Resolve(_model));
        }
        else
        {
            _cohere2!.Transcribe(WarmUpAudio(), ModelLanguageSupport.AutomaticCode);
        }

        _warmupMs = started.ElapsedMilliseconds;
        _lastDirectRun = Stopwatch.GetTimestamp();
    }

    private (string Text, IReadOnlyList<TimedWord>? Words) TranscribeDirectly(
        float[] chunk, string language, bool timeWords, bool dictation, bool singleChunk)
    {
        if (_shortSpeech.IsKnownToBeSilent(chunk))
        {
            return ("", null);
        }

        (string, IReadOnlyList<TimedWord>?) result;
        if (_tinyAsr is not null)
        {
            // Its times come with the text at no extra cost, so timeWords does not matter.
            var pieces = _tinyAsr.Transcribe(chunk, language);
            result = (string.Concat(pieces.Select(piece => piece.Text)), pieces);
        }
        else
        {
            // File-backed stop and in-memory dictation both come through here.
            // Keep the original duration, segment boundaries and timed inference intact.
            var window = UsingGgml
                ? NanoDictationWindow.ForRequest(chunk, dictation, timeWords, singleChunk)
                : Range.All;
            var transcript = _cohere2!.Transcribe(chunk.AsSpan(window), language, timeWords);
            result = (transcript.Text, transcript.Words);
        }

        _lastDirectRun = Stopwatch.GetTimestamp();
        return result;
    }

    /// <summary>
    /// Ends a chunk at the quietest tenth of a second in its last five seconds, so a long recording
    /// is not cut through a word.
    /// </summary>
    internal static int QuietChunkLength(ReadOnlySpan<float> samples, int maximum)
    {
        if (samples.Length <= maximum)
        {
            return samples.Length;
        }

        const int window = 1600;
        var best = maximum;
        var quietest = float.MaxValue;
        for (var start = maximum - 80_000; start + window <= maximum; start += window)
        {
            var energy = System.Numerics.Tensors.TensorPrimitives.SumOfSquares(samples.Slice(start, window));
            if (energy <= quietest)
            {
                quietest = energy;
                best = start + window / 2;
            }
        }

        return best;
    }

    /// <summary>
    /// A real half-second decode that forces the graph to execute on the selected provider before
    /// the model is accepted for user audio. Quiet noise keeps the decoder active without
    /// producing a meaningful hypothesis.
    /// </summary>
    private static void WarmUp(OfflineRecognizer recognizer)
    {
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(16000, WarmUpAudio());
        recognizer.Decode(stream);
        _ = stream.Result.Text;
    }

    private static float[] WarmUpAudio()
    {
        var samples = new float[8000];
        var random = new Random(20260920);
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)((random.NextDouble() - 0.5) * 0.002);
        }

        return samples;
    }

    private OfflineRecognizerConfig BuildRecognizerConfig(string provider)
    {
        string FilePath(string relativePath) => Path.Combine(_model.ModelPath, relativePath);

        var config = new OfflineRecognizerConfig { DecodingMethod = "greedy_search" };
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.NumThreads = ThreadCount(provider);
        config.ModelConfig.Provider = provider;
        config.ModelConfig.Debug = 0;

        switch (_model.Kind)
        {
            case NativeAsrModelKind.ParakeetTransducer:
                config.ModelConfig.Transducer.Encoder = FilePath("encoder.int8.onnx");
                config.ModelConfig.Transducer.Decoder = FilePath("decoder.int8.onnx");
                config.ModelConfig.Transducer.Joiner = FilePath("joiner.int8.onnx");
                config.ModelConfig.Tokens = FilePath("tokens.txt");
                config.ModelConfig.ModelType = "nemo_transducer";
                break;
            case NativeAsrModelKind.Whisper:
                config.ModelConfig.Whisper.Encoder = FilePath(_model.RequiredFiles[0]);
                config.ModelConfig.Whisper.Decoder = FilePath(_model.RequiredFiles[1]);
                config.ModelConfig.Whisper.Language = TranscriptionLanguageSelection.Resolve(_model);
                config.ModelConfig.Whisper.Task = "transcribe";
                // The official INT8 release archives do not include Whisper's
                // cross-attention outputs, so sherpa cannot produce aligned token
                // timestamps. Muesli still creates bounded, proportional segments.
                config.ModelConfig.Whisper.EnableTokenTimestamps = 0;
                config.ModelConfig.Whisper.EnableSegmentTimestamps = 0;
                config.ModelConfig.Tokens = FilePath(_model.RequiredFiles[2]);
                break;
            case NativeAsrModelKind.SenseVoice:
                config.ModelConfig.SenseVoice.Model = FilePath("model.int8.onnx");
                config.ModelConfig.SenseVoice.Language = "auto";
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                config.ModelConfig.Tokens = FilePath("tokens.txt");
                break;
            case NativeAsrModelKind.Qwen3Asr:
                config.ModelConfig.Qwen3Asr.ConvFrontend = FilePath("conv_frontend.onnx");
                config.ModelConfig.Qwen3Asr.Encoder = FilePath("encoder.int8.onnx");
                config.ModelConfig.Qwen3Asr.Decoder = FilePath("decoder.int8.onnx");
                config.ModelConfig.Qwen3Asr.Tokenizer = FilePath("tokenizer");
                config.ModelConfig.Qwen3Asr.MaxTotalLen = 512;
                config.ModelConfig.Qwen3Asr.MaxNewTokens = 512;
                config.ModelConfig.Qwen3Asr.Temperature = 0.000001f;
                config.ModelConfig.Qwen3Asr.TopP = 0.8f;
                config.ModelConfig.Qwen3Asr.Seed = 42;
                break;
            case NativeAsrModelKind.CohereTranscribe:
                config.ModelConfig.CohereTranscribe.Encoder = FilePath("encoder.int8.onnx");
                config.ModelConfig.CohereTranscribe.Decoder = FilePath("decoder.int8.onnx");
                config.ModelConfig.CohereTranscribe.Language = TranscriptionLanguageSelection.Resolve(_model);
                config.ModelConfig.CohereTranscribe.UsePunct = 1;
                config.ModelConfig.CohereTranscribe.UseItn = 1;
                config.ModelConfig.Tokens = FilePath("tokens.txt");
                break;
            default:
                throw new InvalidOperationException($"Unsupported native model kind: {_model.Kind}.");
        }

        return config;
    }

    private async Task EnsureModelFilesAsync(
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (_model.ArchiveSha256.Length != 64)
        {
            throw new InvalidOperationException($"{_model.DisplayName} does not have a pinned archive checksum.");
        }

        await DownloadGate.WaitAsync(cancellationToken);
        FileStream? processLock = null;
        try
        {
            Directory.CreateDirectory(TranscriptionModelCatalog.ModelCacheDirectory);
            processLock = await CrossProcessFileLock.AcquireAsync(
                Path.Combine(TranscriptionModelCatalog.ModelCacheDirectory, $".muesli-{_model.Id}-setup.lock"),
                TimeSpan.FromMinutes(30),
                cancellationToken);
            if (StillWanted?.Invoke() == false)
            {
                throw new InvalidOperationException($"{_model.DisplayName} was deleted before its setup started.");
            }

            ModelSetupArtifactCleaner.Cleanup(TranscriptionModelCatalog.ModelCacheDirectory, _model.DirectoryName);
            var verificationPath = VerificationPath;
            PruneUnusedWhisperWeights(_model.ModelPath);
            if (_model.IsCached && TryUseVerificationStamp(verificationPath))
            {
                progress?.Report(new ModelDownloadProgress($"{_model.DisplayName} verified", 1, 1));
                return;
            }

            // Existing caches from earlier Windows builds are adopted only after
            // every required file matches the newly pinned content hash.
            if (_model.IsCached)
            {
                try
                {
                    await VerifyRequiredFilesAsync(_model.ModelPath, progress, cancellationToken);
                    await WriteVerificationStampAsync(verificationPath, cancellationToken);
                    progress?.Report(new ModelDownloadProgress($"{_model.DisplayName} verified", 1, 1));
                    return;
                }
                catch (InvalidDataException)
                {
                    // Replaced below.
                }
            }

            // A stable folder so a paused or failed download resumes instead of starting over. It is
            // moved into place (pinned files) or deleted (archive) only after a verified install.
            var resumeRoot = _model.ResumePath;
            if (Directory.Exists(_model.ModelPath))
            {
                if (_model.PinnedFileBaseUrl is not null && !Directory.Exists(resumeRoot))
                {
                    // The download checks what is already there, so only a missing or damaged file is
                    // fetched again, not the whole model.
                    await ModelFolderMove.MoveAsync(_model.ModelPath, resumeRoot, cancellationToken);
                }
                else
                {
                    Directory.Delete(_model.ModelPath, recursive: true);
                }
            }

            var stagingPath = Path.Combine(
                TranscriptionModelCatalog.ModelCacheDirectory,
                $".{_model.DirectoryName}.{Guid.NewGuid():N}.staging");
            try
            {
                string stagedModelPath;
                if (_model.PinnedFileBaseUrl is { } pinnedSource)
                {
                    await PinnedModelFileDownloader.DownloadAsync(
                        pinnedSource, _model.RequiredFileSha256, resumeRoot, _model.DisplayName, progress, cancellationToken);
                    PinnedModelFileDownloader.KeepOnly(resumeRoot, _model.RequiredFileSha256.Keys);
                    stagedModelPath = resumeRoot;
                }
                else
                {
                    var archiveName = Path.GetFileName(new Uri(_model.ArchiveUrl, UriKind.Absolute).LocalPath);
                    await ModelDownloadCoordinator.Shared.DownloadAsync(
                        new ModelDownloadManifest(
                            _model.Id,
                            _model.ArchiveSha256,
                            [new ModelDownloadFile(archiveName, new Uri(_model.ArchiveUrl, UriKind.Absolute), null, _model.ArchiveSha256)]),
                        resumeRoot,
                        ModelDownloadProgressAdapter.For(_model.DisplayName, progress),
                        cancellationToken);
                    progress?.Report(new ModelDownloadProgress($"Extracting {_model.DisplayName}", 0, null));
                    Directory.CreateDirectory(stagingPath);
                    using (var archive = ArchiveFactory.OpenArchive(Path.Combine(resumeRoot, archiveName), null))
                    {
                        SafeArchiveExtractor.ExtractSafely(archive, stagingPath, cancellationToken);
                    }

                    stagedModelPath = Path.Combine(stagingPath, _model.DirectoryName);
                    await VerifyRequiredFilesAsync(stagedModelPath, progress, cancellationToken);
                }

                PruneUnusedWhisperWeights(stagedModelPath);
                await ModelFolderMove.MoveAsync(stagedModelPath, _model.ModelPath, cancellationToken);
                TryDeleteDirectory(resumeRoot);
                await WriteVerificationStampAsync(verificationPath, cancellationToken);
                progress?.Report(new ModelDownloadProgress($"{_model.DisplayName} verified", 1, 1));
            }
            finally
            {
                TryDeleteDirectory(stagingPath);
            }
        }
        finally
        {
            processLock?.Dispose();
            DownloadGate.Release();
        }
    }

    private async Task<bool> TryAdoptVerifiedArchiveCacheAsync(
        string verificationPath,
        CancellationToken cancellationToken)
    {
        var archiveName = Path.GetFileName(new Uri(_model.ArchiveUrl, UriKind.Absolute).LocalPath);
        var archivePath = Path.Combine(
            MuesliPathService.UserProfileDirectory,
            ".cache",
            "muesli",
            "model-archives",
            archiveName);
        if (!File.Exists(archivePath))
        {
            return false;
        }

        await using var stream = File.OpenRead(archivePath);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (!actual.Equals(_model.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ValidateRequiredFiles(_model.ModelPath);
        await WriteVerificationStampAsync(verificationPath, cancellationToken);
        return true;
    }

    private void ValidateRequiredFiles(string modelPath)
    {
        foreach (var relativePath in _model.RequiredFiles)
        {
            if (!File.Exists(Path.Combine(modelPath, relativePath)))
            {
                throw new InvalidDataException($"The {_model.DisplayName} archive is missing {relativePath}.");
            }
        }
    }

    private async Task VerifyRequiredFilesAsync(
        string modelPath,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var verified = 0L;
        foreach (var expected in _model.RequiredFileSha256)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ModelDownloadProgress(
                $"Verifying {_model.DisplayName} ({expected.Key})",
                verified,
                _model.RequiredFileSha256.Count));
            var path = Path.Combine(modelPath, expected.Key);
            if (!File.Exists(path))
            {
                throw new InvalidDataException($"The {_model.DisplayName} archive is missing {expected.Key}.");
            }

            await using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (!actual.Equals(expected.Value, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"{_model.DisplayName} verification failed for {expected.Key}. Expected SHA-256 {expected.Value}; found {actual}.");
            }

            verified++;
        }
    }

    private void PruneUnusedWhisperWeights(string modelPath)
    {
        if (_model.Kind != NativeAsrModelKind.Whisper || !Directory.Exists(modelPath))
        {
            return;
        }

        var unusedFullPrecisionFiles = _model.RequiredFiles
            .Where(file => file.EndsWith(".int8.onnx", StringComparison.OrdinalIgnoreCase))
            .Select(file => file[..^".int8.onnx".Length] + ".onnx");
        foreach (var fileName in unusedFullPrecisionFiles)
        {
            var path = Path.Combine(modelPath, fileName);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
                // Pruning is a disk-space optimization, not a readiness requirement.
            }
            catch (UnauthorizedAccessException)
            {
                // Read-only shared caches can keep the unused full-precision files.
            }
        }
    }

    private bool TryUseVerificationStamp(string path)
        => HasValidVerificationStamp(_model, path);

    internal static bool HasValidVerificationStamp(TranscriptionModelDefinition model)
        => HasValidVerificationStamp(model, Path.Combine(model.ModelPath, VerificationStampName));

    private static bool HasValidVerificationStamp(TranscriptionModelDefinition model, string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var stamp = JsonSerializer.Deserialize<ModelVerificationStamp>(File.ReadAllText(path));
            return stamp is not null &&
                   stamp.ArchiveSha256.Equals(model.ArchiveSha256, StringComparison.OrdinalIgnoreCase) &&
                   stamp.Files.Count == model.RequiredFiles.Count &&
                   stamp.Files.All(file =>
                   {
                       var info = new FileInfo(Path.Combine(model.ModelPath, file.Name));
                       return model.RequiredFileSha256.TryGetValue(file.Name, out var expectedHash) &&
                              file.Sha256.Equals(expectedHash, StringComparison.OrdinalIgnoreCase) &&
                              info.Exists && info.Length == file.Length && info.LastWriteTimeUtc.Ticks == file.LastWriteTimeUtcTicks;
                   });
        }
        catch
        {
            return false;
        }
    }

    private async Task WriteVerificationStampAsync(string path, CancellationToken cancellationToken)
    {
        var files = new List<ModelVerificationFile>();
        foreach (var relativePath in _model.RequiredFiles)
        {
            var info = new FileInfo(Path.Combine(_model.ModelPath, relativePath));
            await using var stream = info.OpenRead();
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            files.Add(new ModelVerificationFile(relativePath, hash, info.Length, info.LastWriteTimeUtc.Ticks));
        }

        File.WriteAllText(path, JsonSerializer.Serialize(
            new ModelVerificationStamp(_model.ArchiveSha256, files),
            new JsonSerializerOptions { WriteIndented = true }));
    }

    private static int ThreadCount(string provider) => provider.Equals("cuda", StringComparison.OrdinalIgnoreCase)
        ? Math.Clamp(Environment.ProcessorCount, 1, 4)
        : Math.Clamp(Environment.ProcessorCount, 1, 8);

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private void ReleaseRecognizer()
    {
        _recognizer?.Dispose();
        _recognizer = null;
        _cohere2?.Dispose();
        _cohere2 = null;
        _tinyAsr?.Dispose();
        _tinyAsr = null;
        _lastDirectRun = null;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseRecognizer();
        _shortSpeech.Dispose();
        _recognizerGate.Dispose();
    }

    private sealed record ModelVerificationStamp(string ArchiveSha256, List<ModelVerificationFile> Files);
    private sealed record ModelVerificationFile(string Name, string Sha256, long Length, long LastWriteTimeUtcTicks);
}
