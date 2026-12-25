using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using NAudio.Wave;
using SharpCompress.Archives;
using SherpaOnnx;

namespace Muesli.Windows.Services;

/// <summary>
/// Runs every model except Parakeet v3 in <see cref="TranscriptionModelCatalog"/> through
/// the same native sherpa-onnx runtime used by the rest of the Windows app. Cohere Transcribe 2 uses
/// only that runtime's ONNX Runtime library, see <see cref="CohereTranscribe2Recognizer"/>.
/// </summary>
public sealed class NativeOfflineAsrClient : ITranscriptionModelSession
{
    internal const int MaxChunkSeconds = 25;
    internal const int ShortestClipSamples = 1600;
    private const int ShortestSenseVoiceSamples = 3200;
    private const string NotLoaded = "not initialized";
    // MAC-28: one gate per model, so different models download in parallel (macOS
    // ModelDownloadCoordinator keys jobs per model); the per-model file lock covers other processes.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> DownloadGates =
        new(StringComparer.OrdinalIgnoreCase);
    private SemaphoreSlim DownloadGate => DownloadGates.GetOrAdd(_model.Id, _ => new SemaphoreSlim(1, 1));
    private readonly TranscriptionModelDefinition _model;
    private readonly SemaphoreSlim _recognizerGate = new(1, 1);
    private OfflineRecognizer? _recognizer;
    private BodhanRecognizer? _bodhan;
    private static readonly TimeSpan GpuFallsIdleAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PagedOutAfter = TimeSpan.FromMinutes(5);
    private CohereNanoRecognizer? _nano;
    private long? _lastNanoRun;
    private CohereTranscribe2Recognizer? _cohere2;
    private string _provider = NotLoaded;
    private long _modelLoadMs;
    private long _warmupMs;
    // When Cohere Transcribe 2 last ran; null until its first inference after loading.
    private long? _lastCohere2Run;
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

    public bool IsModelVerified => _model.IsCached && TryUseVerificationStamp(VerificationPath);
    private string VerificationPath => Path.Combine(_model.ModelPath, ".muesli-verified.json");

    public async Task<ModelOperationResult> PrepareModelAsync(
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!NativeParakeetClient.IsRuntimeAvailable)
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
        await _recognizerGate.WaitAsync(cancellationToken);
        try
        {
            DropRecognizer();
            await DownloadGate.WaitAsync(cancellationToken);
            FileStream? processLock = null;
            try
            {
                Directory.CreateDirectory(TranscriptionModelCatalog.ModelCacheDirectory);
                processLock = await CrossProcessFileLock.AcquireAsync(
                    Path.Combine(TranscriptionModelCatalog.ModelCacheDirectory, $".muesli-{_model.Id}-setup.lock"),
                    TimeSpan.FromMinutes(30),
                    cancellationToken);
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
        if (!NativeParakeetClient.IsRuntimeAvailable)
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

        if (await Task.Run(() => UsesWhisperCpp) &&
            (_whisperCppWarm || await TryWhisperCppAsync(new float[16000], CancellationToken.None) is not null))
        {
            _whisperCppWarm = true;
            return new ModelOperationResult($"{_model.DisplayName} is ready on whisper.cpp GPU.", $"Model: {_model.DisplayName}{Environment.NewLine}Backend: whisper.cpp vulkan");
        }

        await _recognizerGate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                ThrowIfDisposed();
                var reused = HasRecognizer;
                EnsureRecognizer();
                KeepNanoReady();
                WarmUpCohere2();
                return new ModelOperationResult(
                    $"{_model.DisplayName} is ready on {_provider}.",
                    string.Join(
                        Environment.NewLine,
                        $"Model: {_model.DisplayName}",
                        $"Model ID: {_model.Id}",
                        $"Model directory: {_model.ModelPath}",
                        $"Provider: {_provider}",
                        $"Threads: {ThreadCount(_provider)}",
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

    private bool _whisperCppWarm;

    private bool UsesWhisperCpp
    {
        get
        {
            if (_model.Kind != NativeAsrModelKind.Whisper || ExecutionProviderService.Preference == ExecutionProviderPreference.Cpu)
                return false;
            try
            {
                if (!WhisperCppPreviewDecoder.Supports(_model)) return false;
                if (!WhisperCppPreviewDecoder.IsReady) WhisperCppPreviewDecoder.StartDownload(_ => { });
                return WhisperCppPreviewDecoder.IsAvailable;
            }
            catch (TypeInitializationException)
            {
                return false;
            }
        }
    }

    private async Task<IReadOnlyList<(string Text, TimeSpan Start, TimeSpan End)>?> TryWhisperCppAsync(
        float[] samples, CancellationToken cancellationToken)
    {
        try
        {
            return await WhisperCppPreviewDecoder.TranscribeAsync(samples, TranscriptionLanguageSelection.Resolve(_model), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            new AppLogService().Info($"whisper.cpp final decode unavailable; using sherpa. model={_model.Id}; error={exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    private TranscriptionResult WhisperCppResult(
        string title,
        IReadOnlyList<(string Text, TimeSpan Start, TimeSpan End)> pieces,
        int durationMs,
        string preprocessing,
        long inferenceMs)
    {
        var segments = new List<TranscriptSegment>();
        foreach (var (pieceText, start, end) in pieces)
        {
            var startMs = (int)Math.Clamp(start.TotalMilliseconds, 0, durationMs);
            var endMs = (int)Math.Clamp(end.TotalMilliseconds, startMs, durationMs);
            foreach (var segment in ParakeetTimestampSegmenter.Build(title, pieceText, null, null, null, Math.Max(1, endMs - startMs)).Segments)
            {
                segments.Add(segment with
                {
                    Id = $"{_model.Id}_{segments.Count}_{segment.Id}",
                    StartMs = Math.Clamp(segment.StartMs + startMs, 0, durationMs),
                    EndMs = Math.Clamp(segment.EndMs + startMs, 0, durationMs)
                });
            }
        }

        var text = string.Join(" ", pieces.Select(piece => piece.Text).Where(piece => piece.Length > 0)).Trim();
        return new TranscriptionResult(
            text,
            string.Join(
                Environment.NewLine,
                "ASR engine: whisper.cpp",
                $"Model: {_model.DisplayName}",
                $"Model ID: {_model.Id}",
                $"Model file: {WhisperCppPreviewDecoder.ModelPath}",
                "Backend: vulkan",
                "Flash attention: on",
                $"Language mode: {_model.Language}",
                $"Audio preprocessing: {preprocessing}",
                $"Audio duration ms: {durationMs}",
                $"Inference duration ms: {Math.Max(1, inferenceMs)}",
                $"Segments: {segments.Count}"),
            durationMs,
            segments);
    }

    public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords)
    {
        return Task.Run(async () =>
        {
            var started = Stopwatch.GetTimestamp();
            await using var stream = new MemoryStream(audioBytes);
            var samples = ReadMonoWavSamples(stream, out var durationMs);
            return await TranscribeSamplesAsync("Dictation", samples, durationMs, "memory WAV", started, timeWords);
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
            var started = Stopwatch.GetTimestamp();
            var samples = ResampledAudio.ReadMono16k(filePath, out var durationMs, progress, cancellationToken);
            return await TranscribeSamplesAsync(
                title,
                samples,
                durationMs,
                "in-memory 16 kHz mono conversion",
                started,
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
        long started,
        bool timeWords,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var preprocessingMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (!IsModelVerified)
        {
            throw new InvalidOperationException($"{_model.DisplayName} is not downloaded and verified. Prepare it from Models first.");
        }

        if (UsesWhisperCpp)
        {
            progress?.Report(TranscriptionProgress.TranscribingUnmeasured());
            var inference = Stopwatch.StartNew();
            if (await TryWhisperCppAsync(samples, cancellationToken) is { } pieces)
            {
                inference.Stop();
                return WhisperCppResult(title, pieces, durationMs, preprocessing, inference.ElapsedMilliseconds);
            }
        }

        await _recognizerGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                ThrowIfDisposed();
                var reused = HasRecognizer;
                EnsureRecognizer();
                var inference = Stopwatch.StartNew();
                const int sampleRate = 16000;
                // Bodhan matches macOS: 28 s windows overlapping by 1 s, so no word is cut at a boundary.
                var bodhan = _bodhan is not null;
                var chunkSamples = sampleRate * (bodhan ? BodhanTranscriptMerger.WindowSeconds
                    : _nano is not null ? CohereNanoChunker.MaximumSeconds : MaxChunkSeconds);
                var strideSamples = bodhan ? sampleRate * BodhanTranscriptMerger.StrideSeconds : chunkSamples;
                var chunks = samples.Length < ShortestClipSamples ? []
                    : _nano is not null ? CohereNanoChunker.Split(samples)
                    : bodhan ? OverlappingChunks(samples.Length, chunkSamples, strideSamples)
                    : CohereNanoChunker.Split(samples, chunkSamples, chunkSamples);
                var mergedWords = new List<string>();
                var texts = new List<string>();
                var segments = new List<TranscriptSegment>();
                var timestampModes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var chunkCount = 0;
                var throttle = new ThrottledTranscriptionProgress(progress);
                foreach (var (offset, length) in chunks)
                {
                    // Decoding is chunked, so cancellation lands within one chunk rather than at the
                    // end of the file. Partial work is discarded: the caller gets no transcript at all.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (chunkCount > 0) LetOthersDecode();
                    throttle.Report(TranscriptionStage.Transcribing, offset / (double)samples.Length);
                    var chunk = length == samples.Length ? samples : samples.AsSpan(offset, length).ToArray();
                    OfflineRecognizerResult? result = null;
                    IReadOnlyList<TimedWord>? words = null;
                    string chunkText;
                    if (bodhan)
                    {
                        chunkText = BodhanTranscriptMerger.Append(mergedWords, RecognizeBodhan(chunk));
                    }
                    else if (_cohere2 is not null)
                    {
                        var transcript = TranscribeCohere2(chunk, timeWords);
                        chunkText = transcript.Text.Trim();
                        words = transcript.Words;
                    }
                    else if (_nano is not null)
                    {
                        chunkText = RecognizeNano(chunk);
                    }
                    else
                    {
                        using var use = GpuDeviceHealth.Shared.Use(RunsOnGpu);
                        using var stream = _recognizer!.CreateStream();
                        stream.AcceptWaveform(sampleRate, chunk);
                        _recognizer.Decode(stream);
                        GpuDeviceHealth.Shared.ThrowIfLost(RunsOnGpu);
                        result = stream.Result;
                        chunkText = SpokenText(result.Text);
                    }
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
                        words?.Select(word => word.Duration).ToArray(),
                        chunkDurationMs);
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

                var text = CohereNanoChunker.Join(texts);
                var inferenceMs = Math.Max(1, (int)inference.ElapsedMilliseconds);
                return new TranscriptionResult(
                    text,
                    string.Join(
                        Environment.NewLine,
                        $"ASR engine: {(_cohere2 is null ? "native-sherpa-onnx" : "native-onnxruntime")}",
                        $"Model: {_model.DisplayName}",
                        $"Model ID: {_model.Id}",
                        $"Model directory: {_model.ModelPath}",
                        $"Backend: {_provider}",
                        $"Threads: {ThreadCount(_provider)}",
                        $"Language mode: {_model.Language}",
                        $"Model instance reused: {reused}",
                        $"Audio preprocessing: {preprocessing}",
                        $"Audio preprocessing duration ms: {preprocessingMs}",
                        $"Audio duration ms: {durationMs}",
                        $"Inference duration ms: {inferenceMs}",
                        $"Transcription wall duration ms: {(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds}",
                        $"Decode chunks: {chunkCount} ({chunkSamples / sampleRate} second maximum, {(chunkSamples - strideSamples) / sampleRate} second overlap)",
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

    internal static string SpokenText(string? text) =>
        text is not null && text.Any(char.IsLetterOrDigit) ? text.Trim() : "";

    internal static IReadOnlyList<(int Start, int Length)> OverlappingChunks(int total, int chunk, int stride)
    {
        var chunks = new List<(int Start, int Length)>();
        for (var start = 0; start < total; start += stride)
        {
            var length = Math.Min(chunk, total - start);
            chunks.Add((start, length));
            if (start + length == total) break;
        }

        return chunks;
    }

    private void LetOthersDecode()
    {
        _recognizerGate.Release();
        _recognizerGate.Wait();
        ThrowIfDisposed();
        EnsureRecognizer();
    }

    private bool HasRecognizer => _recognizer is not null || _bodhan is not null || _nano is not null || _cohere2 is not null;

    private void EnsureRecognizer()
    {
        if (HasRecognizer && !(RunsOnGpu && GpuDeviceHealth.Shared.IsLost))
        {
            return;
        }

        DropRecognizer();
        if (_model.Kind is NativeAsrModelKind.Bodhan or NativeAsrModelKind.CohereNano)
        {
            EnsureOnnxGraphs();
            return;
        }

        const ExecutionProviderRole role = ExecutionProviderRole.OfflineTranscription;
        if (_model.Kind == NativeAsrModelKind.CohereTranscribe2)
        {
            LoadCohere2(role);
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
                using var loading = GpuDeviceHealth.Shared.UseToLoad(candidate.IsGpu);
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
                            var probeRecognizer = new OfflineRecognizer(BuildRecognizerConfig(probe.ProviderString));
                            try { WarmUp(probeRecognizer); }
                            finally { GpuDeviceHealth.Shared.Release(probeRecognizer, ranOnGpu: true); }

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
                if (candidate.IsGpu) GpuDeviceHealth.Shared.CheckLost(exception);
                ExecutionProviderService.RecordFailure(role, candidate.Provider, _model.Id, started.ElapsedMilliseconds, exception.Message);
                if (ExecutionProviderService.Preference == ExecutionProviderPreference.Cuda && index + 1 < candidates.Count)
                {
                    ExecutionProviderService.RecordFallback(role, _model.Id, candidate.Provider, exception.Message);
                }
            }
        }

        throw new InvalidOperationException($"{_model.DisplayName} could not initialize on an available execution provider.", lastError);
    }

    /// <summary>Cohere Transcribe 2 has only a CPU path, so a CUDA preference does not apply to it.</summary>
    private void LoadCohere2(ExecutionProviderRole role)
    {
        const string provider = ExecutionProviderService.CpuProvider;
        string FilePath(string name) => Path.Combine(_model.ModelPath, name);

        var started = Stopwatch.StartNew();
        try
        {
            _cohere2 = new CohereTranscribe2Recognizer(
                FilePath("onnx/encoder_model_q4.onnx"),
                FilePath("onnx/decoder_model_merged_q4.onnx"),
                FilePath("tokenizer.json"),
                FilePath("alignment_tokenizer/tokenizer.json"),
                ThreadCount(provider));
        }
        catch (Exception exception)
        {
            ExecutionProviderService.RecordFailure(role, provider, _model.Id, started.ElapsedMilliseconds, exception.Message);
            throw new InvalidOperationException($"{_model.DisplayName} could not be loaded on the CPU.", exception);
        }

        _provider = provider;
        _modelLoadMs = started.ElapsedMilliseconds;
        ExecutionProviderService.RecordActive(role, provider, _model.Id, _modelLoadMs, null);
        _shortSpeech.Prepare();
    }

    /// <summary>
    /// The first inference after loading costs up to a second more than the next ones, and weights
    /// Windows paged out while idle cost more again. Initialization runs when the model is selected
    /// and when the dictation key goes down, so that cost is paid before the user is waiting.
    /// </summary>
    private void WarmUpCohere2()
    {
        if (_cohere2 is null ||
            (_lastCohere2Run is { } last && Stopwatch.GetElapsedTime(last) < NativeParakeetClient.RefreshAfterIdle))
        {
            return;
        }

        var started = Stopwatch.StartNew();
        _cohere2.Transcribe(WarmUpAudio(), ModelLanguageSupport.AutomaticCode);
        _warmupMs = started.ElapsedMilliseconds;
        _lastCohere2Run = Stopwatch.GetTimestamp();
    }

    private CohereTranscript TranscribeCohere2(float[] chunk, bool timeWords)
    {
        if (_shortSpeech.IsKnownToBeSilent(chunk))
        {
            return new CohereTranscript("", null);
        }

        var transcript = _cohere2!.Transcribe(chunk, TranscriptionLanguageSelection.Resolve(_model), timeWords);
        _lastCohere2Run = Stopwatch.GetTimestamp();
        return transcript;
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

    /// <summary>
    /// Bodhan runs its own exported graphs through ONNX Runtime rather than a sherpa recognizer.
    /// Each precision has exactly one provider: FP16 on CUDA, INT8 on the CPU. A GPU session is
    /// accepted only after a profiled warm-up proves the graph ran on CUDA, as for sherpa models.
    /// </summary>
    private void EnsureOnnxGraphs()
    {
        // Selecting the native runtime first binds ONNX Runtime's managed API to the same
        // onnxruntime.dll; any earlier ONNX Runtime call would bind it on its own.
        if (!NativeSherpaRuntime.IsAvailable)
        {
            throw new InvalidOperationException(NativeSherpaRuntime.Diagnostic);
        }

        if (!TranscriptionModelCatalog.IsSupportedOnThisPc(_model))
        {
            throw new InvalidOperationException($"{_model.DisplayName} {TranscriptionModelCatalog.UnsupportedOnThisPcMessage}");
        }

        var candidates = ExecutionProviderService.PreferredProviders(ExecutionProviderRole.OfflineTranscription, _model.Kind);
        if (_model.NeedsGpu && candidates.FirstOrDefault(request => request.IsGpu) is { } card)
        {
            try
            {
                LoadOnnxGraphs(card);
                return;
            }
            catch (Exception exception) when (GpuDeviceHealth.Shared.CheckLost(exception))
            {
                new AppLogService().Error($"The graphics device was lost while loading; loading on the processor. model={_model.Id}", exception);
            }
        }

        try
        {
            LoadOnnxGraphs(candidates.First(request => !request.IsGpu));
        }
        catch (Exception exception) when (_model.NeedsGpu)
        {
            throw new GpuDeviceLostException(_model.DisplayName, exception);
        }
    }

    private void LoadOnnxGraphs(ExecutionProviderRequest candidate)
    {
        const ExecutionProviderRole role = ExecutionProviderRole.OfflineTranscription;
        var gpu = candidate.IsGpu;
        var started = Stopwatch.StartNew();
        try
        {
            using var loading = GpuDeviceHealth.Shared.UseToLoad(gpu);
            ProviderEvidence? evidence = null;
            if (gpu && !ExecutionProviderService.TryGetQualifiedCudaEvidence(_model.Id, out evidence))
            {
                var probe = ExecutionProviderService.BeginWarmUp(candidate.Provider, _model.Id);
                try
                {
                    using (var options = OnnxSessionOptions(candidate, probe.ProfilePrefix))
                    {
                        WarmUpOnnxGraphs(options, gpu);
                    }

                    evidence = probe.Complete();
                }
                catch (Exception probeException)
                {
                    probe.Abandon(probeException);
                    throw;
                }

                if (!evidence.ConfirmedGpuInference)
                {
                    throw new InvalidOperationException(evidence.Detail);
                }

                ExecutionProviderService.StoreQualifiedCudaEvidence(_model.Id, evidence);
            }

            var load = Stopwatch.StartNew();
            using (var options = OnnxSessionOptions(candidate, null))
            {
                if (_model.Kind == NativeAsrModelKind.CohereNano) (_nano, _lastNanoRun) = (OpenNano(options, gpu), null);
                else _bodhan = OpenBodhan(options);
            }

            _provider = candidate.Provider;
            _modelLoadMs = load.ElapsedMilliseconds;
            ExecutionProviderService.RecordActive(role, candidate.Provider, _model.Id, _modelLoadMs, gpu ? evidence : null);
        }
        catch (Exception exception)
        {
            ExecutionProviderService.RecordFailure(role, candidate.Provider, _model.Id, started.ElapsedMilliseconds, exception.Message);
            throw new InvalidOperationException($"{_model.DisplayName} could not initialize on {candidate.Provider}.", exception);
        }
    }

    private BodhanRecognizer OpenBodhan(SessionOptions options) =>
        new(_model.ModelPath, _model.GraphPrecision, options);

    private CohereNanoRecognizer OpenNano(SessionOptions options, bool gpu) =>
        new(_model.ModelPath, _model.GraphPrecision, options, gpu);

    private void WarmUpOnnxGraphs(SessionOptions options, bool gpu)
    {
        if (_model.Kind == NativeAsrModelKind.CohereNano)
        {
            var nano = OpenNano(options, gpu);
            try { nano.Recognize(new float[CohereNanoRecognizer.SampleRate], ModelLanguageSupport.AutomaticCode); }
            finally { GpuDeviceHealth.Shared.Release(nano, gpu); }
            return;
        }

        var bodhan = OpenBodhan(options);
        try { WarmUp(bodhan); }
        finally { GpuDeviceHealth.Shared.Release(bodhan, gpu); }
    }

    private SessionOptions OnnxSessionOptions(ExecutionProviderRequest candidate, string? profilePrefix)
    {
        var options = new SessionOptions { IntraOpNumThreads = ThreadCount(candidate.Provider) };
        if (profilePrefix is not null)
        {
            // The prefix is read when profiling is switched on, so it must be set first.
            options.ProfileOutputPathPrefix = profilePrefix;
            options.EnableProfiling = true;
        }

        if (candidate.IsGpu)
        {
            if (_model.Kind == NativeAsrModelKind.CohereNano) CohereNanoRecognizer.UseCuda(options);
            else BodhanRecognizer.UseCuda(options);
        }

        return options;
    }

    public async Task<BufferedTranscriptionWindow> TranscribePreviewAsync(
        float[] samples, bool requiresWordTimings, CancellationToken cancellationToken)
    {
        if (!IsModelVerified)
            throw new InvalidOperationException($"{_model.DisplayName} is not downloaded and verified. Prepare it from Models first.");
        await _recognizerGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(() =>
            {
                ThrowIfDisposed();
                EnsureRecognizer();
                // Bodhan and sherpa Whisper report no word timings; they stream untimed (continuity) chunks.
                if (_bodhan is not null) return new BufferedTranscriptionWindow(RecognizeBodhan(samples), []);
                if (_nano is not null) return new BufferedTranscriptionWindow(RecognizeNano(samples), []);
                if (_cohere2 is not null) return new BufferedTranscriptionWindow(TranscribeCohere2(samples, timeWords: false).Text.Trim(), []);
                var clip = PreviewClip(_model.Kind, samples);
                if (clip.Length < ShortestClipSamples) return new BufferedTranscriptionWindow("", []);
                using var use = GpuDeviceHealth.Shared.Use(RunsOnGpu);
                using var stream = _recognizer!.CreateStream();
                stream.AcceptWaveform(16000, clip);
                _recognizer.Decode(stream);
                GpuDeviceHealth.Shared.ThrowIfLost(RunsOnGpu);
                return BufferedPreviewWindows.FromSherpa(stream.Result, requiresWordTimings);
            }, cancellationToken);
        }
        finally
        {
            _recognizerGate.Release();
        }
    }

    internal static float[] PreviewClip(NativeAsrModelKind kind, float[] samples)
    {
        if (kind != NativeAsrModelKind.SenseVoice || samples.Length is 0 or >= ShortestSenseVoiceSamples) return samples;
        Array.Resize(ref samples, ShortestSenseVoiceSamples);
        return samples;
    }

    private void KeepNanoReady()
    {
        if (_nano is null) return;
        var idleLimit = _model.NeedsGpu ? GpuFallsIdleAfter : PagedOutAfter;
        if (_lastNanoRun is { } last && Stopwatch.GetElapsedTime(last) < idleLimit) return;
        RecognizeNano(new float[CohereNanoRecognizer.SampleRate]);
    }

    private string RecognizeNano(float[] chunk)
    {
        using var use = GpuDeviceHealth.Shared.Use(RunsOnGpu);
        var recognition = _nano!.Recognize(chunk, TranscriptionLanguageSelection.Resolve(_model));
        GpuDeviceHealth.Shared.ThrowIfLost(RunsOnGpu);
        _lastNanoRun = Stopwatch.GetTimestamp();
        if (recognition.ReachedTokenLimit)
        {
            new AppLogService().Info($"Cohere Nano stopped at its token limit. model={_model.Id}; audioMs={chunk.Length / 16}");
        }

        return recognition.Text;
    }

    private string RecognizeBodhan(float[] chunk)
    {
        var language = TranscriptionLanguageSelection.Resolve(_model);
        var mode = BodhanModels.OutputModeFor(_model);
        using var use = GpuDeviceHealth.Shared.Use(RunsOnGpu);
        var text = _bodhan!.Recognize(
            chunk,
            language == ModelLanguageSupport.AutomaticCode ? null : language,
            mode,
            BodhanModels.MaxTokens(mode),
            BodhanModels.Detectable(_model)).Text;
        GpuDeviceHealth.Shared.ThrowIfLost(RunsOnGpu);
        return text;
    }

    /// <summary>Runs the encoder and a few decoder steps so the provider executes both graphs.</summary>
    private static void WarmUp(BodhanRecognizer recognizer)
    {
        var samples = new float[BodhanRecognizer.SampleRate / 2];
        var random = new Random(20260920);
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)((random.NextDouble() - 0.5) * 0.002);
        }

        try
        {
            recognizer.Recognize(samples, "en", BodhanOutputMode.Native, 4, []);
        }
        catch (InvalidOperationException)
        {
            // Noise may not finish within four tokens; the warm-up only needs the graphs to run.
        }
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
        => HasValidVerificationStamp(model, Path.Combine(model.ModelPath, ".muesli-verified.json"));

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

    private static int ThreadCount(string provider) =>
        int.TryParse(Environment.GetEnvironmentVariable("MUESLI_PARAKEET_THREADS"), out var configured) && configured > 0
            ? Math.Clamp(configured, 1, 32)
            : provider.Equals("cuda", StringComparison.OrdinalIgnoreCase)
                ? Math.Clamp(Environment.ProcessorCount, 1, 4)
                : Math.Clamp(Environment.ProcessorCount, 1, 8);

    private static float[] ReadMonoWavSamples(Stream audioStream, out int durationMs)
    {
        using var reader = new WaveFileReader(audioStream);
        if (reader.WaveFormat.SampleRate != 16000 || reader.WaveFormat.Channels != 1)
        {
            throw new InvalidOperationException("Native transcription expects 16 kHz mono WAV input for live dictation.");
        }

        durationMs = (int)reader.TotalTime.TotalMilliseconds;
        var provider = reader.ToSampleProvider();
        var samples = new float[Math.Max(1, (int)(reader.Length / Math.Max(1, reader.WaveFormat.BlockAlign)))];
        var total = 0;
        while (total < samples.Length)
        {
            var read = provider.Read(samples, total, samples.Length - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total == samples.Length ? samples : samples[..total];
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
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
        DropRecognizer();
        _shortSpeech.Dispose();
        _recognizerGate.Dispose();
    }

    public bool RunsOnGpu => _provider.Equals("cuda", StringComparison.OrdinalIgnoreCase);

    private void DropRecognizer()
    {
        var ranOnGpu = RunsOnGpu;
        var (recognizer, bodhan, nano) = (_recognizer, _bodhan, _nano);
        (_recognizer, _bodhan, _nano, _provider) = (null, null, null, NotLoaded);
        GpuDeviceHealth.Shared.Release(recognizer, ranOnGpu);
        GpuDeviceHealth.Shared.Release(bodhan, ranOnGpu);
        GpuDeviceHealth.Shared.Release(nano, ranOnGpu);
        _cohere2?.Dispose();
        (_cohere2, _lastCohere2Run) = (null, null);
    }

    private sealed record ModelVerificationStamp(string ArchiveSha256, List<ModelVerificationFile> Files);
    private sealed record ModelVerificationFile(string Name, string Sha256, long Length, long LastWriteTimeUtcTicks);
}
