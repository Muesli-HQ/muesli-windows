using System.Collections.Concurrent;
using System.Diagnostics;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.WinUI.Services;
using NAudio.Wave;
using static Muesli.Windows.Tests.PlannerEscapeCancellationTests;

namespace Muesli.Windows.Tests;

/// <summary>
/// The model is warmed at launch whether or not setup was finished, while the microphone is only
/// readied once its use was explained and heard. These run the app's own settings, setup progress,
/// recorder and dictation contexts; the microphone and the models are synthetic.
/// </summary>
[Collection(TimingSensitiveCollection.Name)]
public sealed class DictationWarmUpTests
{
    private const string First = TranscriptionModelCatalog.DefaultModelId;
    private const string Second = "whisper-tiny-en";
    private const int LongEnough = HotkeyTriggerTiming.ShortDiscardMilliseconds + 200;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Launch_waits_for_no_fixed_time() => InApp(app =>
    {
        // The value to change if the benchmarks favour a delay.
        Assert.Equal(TimeSpan.Zero, WinUiDictationContext.DefaultLaunchWarmUpDelay);
        Assert.Equal(WinUiDictationContext.DefaultLaunchWarmUpDelay, app.Dictation.LaunchWarmUpDelay);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false, false)] // Setup never finished.
    [InlineData(false, true)] // Put off for later.
    [InlineData(true, false)] // Finished.
    public void Launch_warms_the_installed_model_and_leaves_the_microphone_alone(bool completed, bool deferred) => InApp(async app =>
    {
        app.Setup(completed, new OnboardingProgress { Deferred = deferred });

        await app.LaunchAsync();
        await app.UntilAsync(() => app.State(First) == ModelPreparationState.Ready);

        Assert.Equal([First], app.Models.Loaded);
        Assert.Empty(app.MicrophoneRequests);
        Assert.Equal(0, app.Opened);
        // Its file is not on this PC, and launch does not fetch it.
        await SettleAsync();
        Assert.Empty(app.DetectorLoads);
        Assert.Equal(0, app.DetectorFetches);
    });

    [Fact]
    public void Launch_loads_the_installed_pause_detector_from_the_verified_file_and_keeps_it_in_place_meanwhile() => InApp(async app =>
    {
        var path = app.InstallDetector();
        var detector = new Detector();
        var deletable = true;
        app.LoadDetector = loaded =>
        {
            deletable = Record.Exception(() => File.Delete(loaded)) is not IOException;
            return detector;
        };

        await app.LaunchAsync();
        await app.UntilAsync(() => !app.DetectorLoads.IsEmpty);
        await SettleAsync();

        Assert.Equal(path, Assert.Single(app.DetectorLoads));
        Assert.False(deletable);
        // Let go of once loaded.
        File.Delete(path);

        // The next dictation that wants pauses has it at once, still without fetching.
        await app.StartHandsFreeAsync();
        Assert.True(detector.Lent);
        await app.Dictation.CancelAsync().WaitAsync(Timeout);
        Assert.Single(app.DetectorLoads);
        Assert.Equal(0, app.DetectorFetches);
        app.Dictation.Dispose();
        Assert.True(detector.Disposed);
    });

    [Fact]
    public void A_pause_detector_file_that_disappears_after_it_was_verified_is_not_fetched_until_a_dictation_needs_it() => InApp(async app =>
    {
        var path = app.InstallDetector();
        app.OpenDetector = () =>
        {
            // As if it went away before the detector could read it. The real file is opened so that it cannot.
            var verified = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            File.Delete(path);
            return Task.FromResult<FileStream?>(verified);
        };
        app.LoadDetector = loaded => File.Exists(loaded) ? new Detector() : throw new FileNotFoundException();

        await app.LaunchAsync();
        await app.UntilAsync(() => !app.DetectorLoads.IsEmpty);
        await SettleAsync();

        Assert.Equal(path, Assert.Single(app.DetectorLoads));
        Assert.Equal(0, app.DetectorFetches);
        Assert.Equal(ModelPreparationState.Ready, app.State(First));
        Assert.Empty(app.MicrophoneRequests);

        // A dictation that wants pauses asks for it as before, and records without waiting for it.
        await app.StartHandsFreeAsync();
        await app.UntilAsync(() => app.DetectorFetches == 1);
        await app.Dictation.CancelAsync().WaitAsync(Timeout);
    });

    [Fact]
    public void A_pause_detector_verified_after_closing_is_not_loaded_and_its_file_is_let_go() => InApp(async app =>
    {
        var path = app.InstallDetector();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new TaskCompletionSource<FileStream?>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.OpenDetector = () =>
        {
            opening.TrySetResult();
            return opened.Task;
        };
        await app.LaunchAsync();
        await opening.Task.WaitAsync(Timeout);

        app.Dictation.Dispose();
        opened.SetResult(File.OpenRead(path));
        await SettleAsync();

        Assert.Empty(app.DetectorLoads);
        Assert.Equal(0, app.DetectorFetches);
        File.Delete(path);
    });

    [Fact]
    public void A_pause_detector_still_loading_when_the_app_closes_is_unloaded() => InApp(async app =>
    {
        app.InstallDetector();
        var detector = new Detector();
        using var loaded = new ManualResetEventSlim();
        app.LoadDetector = _ =>
        {
            loaded.Wait(Timeout);
            return detector;
        };
        await app.LaunchAsync();
        await app.UntilAsync(() => !app.DetectorLoads.IsEmpty);

        await Task.Run(app.Dictation.Dispose).WaitAsync(Timeout);
        Assert.False(detector.Disposed);
        loaded.Set();
        await app.UntilAsync(() => detector.Disposed);
    });

    [Fact]
    public void Warm_up_requested_again_or_reported_as_a_file_change_loads_the_model_once() => InApp(async app =>
    {
        await app.LaunchAsync();
        await app.LaunchAsync();
        await app.UntilAsync(() => app.State(First) == ModelPreparationState.Ready);
        app.Dictation.OnModelFilesChanged(First);
        await app.LaunchAsync();
        await SettleAsync();

        Assert.Equal([First], app.Models.Loaded);
        Assert.Equal([(First, ModelPreparationState.Preparing), (First, ModelPreparationState.Ready)], app.States);
    });

    [Fact]
    public void A_model_that_is_not_installed_is_warmed_when_its_download_ends() => InApp(async app =>
    {
        app.Models.Installed.Clear();
        await app.LaunchAsync();
        // Progress of its own download, and another model's end, change nothing.
        app.Dictation.OnModelFilesChanged(First);
        app.Models.Installed[Second] = true;
        app.Dictation.OnModelFilesChanged(Second);
        await SettleAsync();
        Assert.Empty(app.Models.Loaded);
        Assert.Empty(app.States);

        app.Models.Installed[First] = true;
        app.Dictation.OnModelFilesChanged(First);
        await app.UntilAsync(() => app.State(First) == ModelPreparationState.Ready);

        Assert.Equal([First], app.Models.Loaded);
        Assert.Empty(app.MicrophoneRequests);
    });

    [Fact]
    public void A_hosted_provider_loads_nothing_until_a_local_model_is_chosen() => InApp(async app =>
    {
        app.Settings.Update(settings => settings with { DictationProvider = DictationProviders.OpenAI });
        await app.LaunchAsync();
        app.Dictation.OnModelFilesChanged(First);
        await SettleAsync();
        Assert.Empty(app.Models.Loaded);

        app.Settings.Update(settings => settings with { DictationProvider = DictationProviders.Local });
        await app.UntilAsync(() => app.State(First) == ModelPreparationState.Ready);
        Assert.Equal([First], app.Models.Loaded);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_launch_loads_is_decided_when_the_delay_ends(bool hosted) => InApp(async app =>
    {
        var launch = app.LaunchAsync();
        app.Settings.Update(settings => hosted
            ? settings with { DictationProvider = DictationProviders.OpenAI }
            : settings with { DictationModelId = Second });
        Assert.False(launch.IsCompleted);
        await launch;
        await SettleAsync();

        string[] expected = hosted ? [] : [Second];
        Assert.Equal(expected, app.Models.Loaded);
    }, delay: TimeSpan.FromSeconds(1));

    [Fact]
    public void A_model_chosen_while_launch_is_loading_replaces_it() => InApp(async app =>
    {
        var loading = app.Models.Block(First);
        await app.LaunchAsync();
        await app.UntilAsync(() => app.Models.Loaded.Contains(First));

        app.Settings.Update(settings => settings with { DictationModelId = Second });
        loading.SetResult();
        await app.UntilAsync(() => app.State(Second) == ModelPreparationState.Ready);

        Assert.Equal([First, Second], app.Models.Loaded);
        Assert.Equal([First], app.Models.Unloaded);
        Assert.Equal(Second, app.Coordinator.ModelId);
        Assert.DoesNotContain((First, ModelPreparationState.Ready), app.States);
    });

    [Fact]
    public void A_dictation_started_while_the_model_loads_records_at_once_and_shares_the_load() => InApp(async app =>
    {
        var loading = app.Models.Block(First);
        await app.LaunchAsync();
        await app.UntilAsync(() => app.Models.Loaded.Contains(First));

        await app.RecordAsync();
        Assert.False(loading.Task.IsCompleted);
        var stop = app.StopAsync();
        loading.SetResult();
        await stop;

        Assert.Equal("Dictation saved", app.Dictation.Status);
        Assert.Equal([First], app.Models.Loaded);
    });

    [Fact]
    public void Launch_during_a_dictation_waits_for_it_to_end() => InApp(async app =>
    {
        await app.RecordAsync();
        await app.LaunchAsync();
        await SettleAsync();
        Assert.Empty(app.States);

        await app.StopAsync();
        await app.UntilAsync(() => app.State(First) == ModelPreparationState.Ready);

        Assert.Equal([First], app.Models.Loaded);
    });

    [Fact]
    public void A_failed_warm_up_leaves_the_next_dictation_working() => InApp(async app =>
    {
        app.Models.Block(First).SetException(new InvalidOperationException("synthetic failure"));
        await app.LaunchAsync();
        await app.UntilAsync(() => app.State(First) == ModelPreparationState.Failed);
        app.Models.Unblock(First);

        await app.RecordAsync();
        await app.StopAsync();

        Assert.Equal("Dictation saved", app.Dictation.Status);
        Assert.Equal(ModelPreparationState.Ready, app.State(First));
    });

    [Fact]
    public void Closing_before_the_delay_ends_loads_nothing() => InApp(async app =>
    {
        var launch = app.LaunchAsync();
        app.Dictation.Dispose();
        await launch;
        await SettleAsync();

        Assert.Empty(app.Models.Loaded);
        Assert.Empty(app.States);
    }, delay: TimeSpan.FromMilliseconds(300));

    [Fact]
    public void Closing_while_the_model_loads_waits_for_it_and_unloads_it() => InApp(async app =>
    {
        var loading = app.Models.Block(First);
        await app.LaunchAsync();
        await app.UntilAsync(() => app.Models.Loaded.Contains(First));

        var closing = Task.Run(app.Dictation.Dispose);
        await SettleAsync();
        // Native loading cannot be interrupted, and must not have its model taken away.
        Assert.Empty(app.Models.Unloaded);
        loading.SetResult();
        await closing.WaitAsync(Timeout);

        Assert.Equal([First], app.Models.Unloaded);
        Assert.DoesNotContain((First, ModelPreparationState.Ready), app.States);
    });

    public enum Evidence { None, Deferred, EverythingButTheMicrophone, Microphone, Test, Finished }

    [Theory]
    [InlineData(Evidence.None, false)]
    [InlineData(Evidence.Deferred, false)]
    [InlineData(Evidence.EverythingButTheMicrophone, false)]
    [InlineData(Evidence.Microphone, true)]
    [InlineData(Evidence.Test, true)]
    [InlineData(Evidence.Finished, true)]
    public void The_microphone_is_readied_only_once_setup_heard_the_user(Evidence evidence, bool readied) => InApp(async app =>
    {
        app.Setup(evidence == Evidence.Finished, evidence switch
        {
            Evidence.None or Evidence.Finished => new OnboardingProgress(),
            Evidence.Deferred => new OnboardingProgress { Deferred = true },
            Evidence.EverythingButTheMicrophone => new OnboardingProgress
            {
                Deferred = true, Step = OnboardingSteps.Ready, ModelsVerified = true, HotkeyVerified = true
            },
            Evidence.Microphone => new OnboardingProgress { Deferred = true, MicrophoneVerified = true },
            _ => new OnboardingProgress { Deferred = true, PipelineVerified = true }
        });

        app.Dictation.PrepareMicrophone();
        if (readied) await app.UntilAsync(() => !app.MicrophoneRequests.IsEmpty);
        else await SettleAsync();

        Assert.Equal(readied ? 1 : 0, app.MicrophoneRequests.Count);
        Assert.Equal(0, app.Opened);
        Assert.Empty(app.Models.Loaded);
    });

    [Theory]
    [InlineData("""{ "schemaVersion": 99, "microphoneVerified": true }""")] // Written by a newer version.
    [InlineData("not json")]
    public void Setup_progress_that_cannot_be_read_never_readies_the_microphone(string content) => InApp(async app =>
    {
        File.WriteAllText(app.ProgressPath, content);

        app.Dictation.PrepareMicrophone();
        await SettleAsync();

        Assert.Empty(app.MicrophoneRequests);
    });

    [Fact]
    public void After_a_dictation_the_user_made_with_setup_skipped_the_microphone_stays_ready() => InApp(async app =>
    {
        app.Setup(completed: false, new OnboardingProgress { Deferred = true });
        await app.RecordAsync();
        Assert.Empty(app.MicrophoneRequests);
        await app.StopAsync();
        await app.UntilAsync(() => app.MicrophoneRequests.Count == 1);

        await app.RecordAsync();
        await app.Dictation.CancelAsync().WaitAsync(Timeout);
        await app.UntilAsync(() => app.MicrophoneRequests.Count == 2);
        // Readied, not opened: only the two dictations recorded.
        Assert.Equal(2, app.Opened);
    });

    public enum Unproven { Cancelled, Short, Silent, Denied, SetupTest }

    [Theory]
    [InlineData(Unproven.Cancelled)]
    [InlineData(Unproven.Short)]
    [InlineData(Unproven.Silent)]
    [InlineData(Unproven.Denied)]
    [InlineData(Unproven.SetupTest)]
    public void Anything_less_than_a_recorded_dictation_leaves_the_microphone_on_demand(Unproven kind) => InApp(async app =>
    {
        app.Setup(completed: false, new OnboardingProgress { Deferred = true });
        app.Denied = kind == Unproven.Denied;
        app.Silent = kind == Unproven.Silent;
        switch (kind)
        {
            case Unproven.Denied:
                await app.Dictation.StartAsync(shouldPasteToActiveApp: false).WaitAsync(Timeout);
                Assert.False(app.Dictation.IsRecording);
                break;
            case Unproven.SetupTest:
                await app.Coordinator.StartAsync(null, DictationSessionKind.Auxiliary).WaitAsync(Timeout);
                await Task.Delay(LongEnough);
                var heard = await app.Coordinator.StopForOnboardingTestAsync(CancellationToken.None).WaitAsync(Timeout);
                Assert.Equal("Synthetic words", heard.Text);
                break;
            default:
                await app.RecordAsync(kind == Unproven.Short ? 0 : LongEnough);
                if (kind == Unproven.Cancelled) await app.Dictation.CancelAsync().WaitAsync(Timeout);
                else await app.StopAsync();
                break;
        }

        await SettleAsync();
        Assert.Empty(app.MicrophoneRequests);
    });

    /// <summary>Long enough for background work that must not happen to have happened.</summary>
    private static Task SettleAsync() => Task.Delay(250);

    /// <summary>The library's profile lease belongs to this thread, so it waits here.</summary>
    private static void InApp(Func<App, Task> test, TimeSpan? delay = null)
    {
        using var directory = new TestDirectory();
        var previousRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
        // Everything that asks for the current profile, such as the log, stays in the test folder.
        Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", directory.File("current"));
        try
        {
            using var app = new App(directory, delay ?? WinUiDictationContext.DefaultLaunchWarmUpDelay);
            Task.Run(() => test(app)).GetAwaiter().GetResult();
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", previousRoot);
        }
    }

    private sealed class App : IDisposable
    {
        private readonly WinUiLibraryContext _library;
        private readonly ConcurrentQueue<(string, ModelPreparationState)> _states = new();
        private readonly TestDirectory _directory;
        private int _opened;
        private int _detectorFetches;

        public App(TestDirectory directory, TimeSpan delay)
        {
            _directory = directory;
            _library = new WinUiLibraryContext(
                MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli")), _ => { });
            Settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
            Settings.Update(settings => settings with { DictationModelId = First });
            Coordinator = new DictationCoordinator(
                new NativeTranscriptionClient(
                    TranscriptionModelCatalog.GetRequired(First), Models, model => Models.Installed.ContainsKey(model.Id)),
                new SoundFeedbackService(new SilentPlayer(), () => default),
                new AudioCaptureService(directory.File("captures"))
                {
                    PrepareRequested = MicrophoneRequests.Enqueue,
                    SyntheticSource = () =>
                    {
                        if (Denied) throw new UnauthorizedAccessException("synthetic denial");
                        Interlocked.Increment(ref _opened);
                        return Silent ? new SilentSource() : new ToneSource();
                    }
                })
            {
                // Neither this PC's memory nor its model folder may decide what these tests see.
                ReadAvailableMemory = () => 64UL * 1024 * 1024 * 1024,
                OpenInstalledPauseDetector = _ => OpenDetector(),
                FetchPauseDetector = _ =>
                {
                    Interlocked.Increment(ref _detectorFetches);
                    return Task.FromException<string>(new HttpRequestException("Tests never download."));
                },
                LoadPauseDetector = path =>
                {
                    DetectorLoads.Enqueue(path);
                    return LoadDetector(path);
                }
            };
            Dictation = new WinUiDictationContext(
                _library, Settings, new InlineDispatcher(), Coordinator, new WinUiMediaPlaybackControl())
            {
                LaunchWarmUpDelay = delay
            };
            Dictation.ModelPreparationChanged += preparation => _states.Enqueue((preparation.ModelId, preparation.State));
        }

        public WinUiSettingsContext Settings { get; }
        public WinUiDictationContext Dictation { get; }
        public DictationCoordinator Coordinator { get; }
        public ModelHost Models { get; } = new();
        public ConcurrentQueue<string?> MicrophoneRequests { get; } = new();
        /// <summary>The pause detector's file if it is installed; by default it is not.</summary>
        public Func<Task<FileStream?>> OpenDetector { get; set; } = () => Task.FromResult<FileStream?>(null);
        public Func<string, ILiveVad> LoadDetector { get; set; } = _ => new Detector();
        public ConcurrentQueue<string> DetectorLoads { get; } = new();
        public int DetectorFetches => Volatile.Read(ref _detectorFetches);
        public bool Denied { get; set; }
        public bool Silent { get; set; }
        public int Opened => Volatile.Read(ref _opened);
        public string ProgressPath => _library.Profile.OnboardingProgressPath;
        public IReadOnlyList<(string, ModelPreparationState)> States => [.. _states];

        public ModelPreparationState? State(string modelId) =>
            States.LastOrDefault(state => state.Item1 == modelId) is { Item1: not null } last ? last.Item2 : null;

        public void Setup(bool completed, OnboardingProgress progress)
        {
            Settings.Update(settings => settings with { OnboardingCompleted = completed });
            new OnboardingProgressStore(ProgressPath).Save(progress);
        }

        /// <summary>Puts a synthetic detector file on "this PC", opened as the app opens the real one.</summary>
        public string InstallDetector()
        {
            var path = _directory.File("detector.onnx");
            File.WriteAllText(path, "synthetic");
            OpenDetector = () => Task.FromResult<FileStream?>(File.OpenRead(path));
            return path;
        }

        public Task LaunchAsync() => Dictation.WarmUpSelectedModel().WaitAsync(Timeout);

        public async Task StartHandsFreeAsync()
        {
            await Dictation.StartAsync(shouldPasteToActiveApp: false, decodeDuringCapture: true).WaitAsync(Timeout);
            Assert.True(Dictation.IsRecording, Dictation.Status);
        }

        public async Task RecordAsync(int milliseconds = LongEnough)
        {
            await Dictation.StartAsync(shouldPasteToActiveApp: false).WaitAsync(Timeout);
            Assert.True(Dictation.IsRecording, Dictation.Status);
            await Task.Delay(milliseconds);
        }

        public Task StopAsync() => Dictation.StopRecordingAsync().WaitAsync(Timeout);

        public async Task UntilAsync(Func<bool> condition)
        {
            var waited = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(waited.Elapsed < Timeout, $"Timed out. States: {string.Join(", ", States)}");
                await Task.Delay(10);
            }
        }

        public void Dispose()
        {
            // Closing waits for a load that is still running.
            Models.ReleaseAll();
            Dictation.Dispose();
            _library.Dispose();
        }
    }

    /// <summary>Counts real loads: the first initialization of each session, as in the native clients.</summary>
    private sealed class ModelHost : ITranscriptionModelSessionFactory
    {
        private readonly ConcurrentQueue<string> _loaded = new();
        private readonly ConcurrentQueue<string> _unloaded = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _blocks = new();

        public ConcurrentDictionary<string, bool> Installed { get; } = new() { [First] = true, [Second] = true };
        public IReadOnlyList<string> Loaded => [.. _loaded];
        public IReadOnlyList<string> Unloaded => [.. _unloaded];

        public TaskCompletionSource Block(string id) =>
            _blocks[id] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Unblock(string id) => _blocks.TryRemove(id, out _);

        public void ReleaseAll()
        {
            foreach (var block in _blocks.Values) block.TrySetResult();
        }

        public ITranscriptionModelSession Create(TranscriptionModelDefinition model) => new Session(this, model.Id);

        private sealed class Session(ModelHost host, string id) : ITranscriptionModelSession
        {
            private int _loadStarted;

            public async Task<ModelOperationResult> InitializeAsync()
            {
                if (Interlocked.Exchange(ref _loadStarted, 1) == 0) host._loaded.Enqueue(id);
                if (host._blocks.TryGetValue(id, out var block)) await block.Task;
                return new ModelOperationResult("ready");
            }

            public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords) => throw new NotSupportedException();

            public async Task<TranscriptionResult> TranscribeFileAsync(string title, string filePath,
                IProgress<TranscriptionProgress>? progress = null, CancellationToken cancellationToken = default, bool timeWords = true)
            {
                await InitializeAsync();
                return new TranscriptionResult("Synthetic words");
            }

            public void Dispose() => host._unloaded.Enqueue(id);
        }
    }

    private sealed class Detector : ILiveVad
    {
        private volatile bool _lent;
        private volatile bool _disposed;

        /// <summary>A dictation took it to place its cuts.</summary>
        public bool Lent => _lent;
        public bool Disposed => _disposed;

        public void Reset(LiveTranscriptChannel channel) => _lent = true;
        public IReadOnlyList<(long StartSample, long EndSample)> Feed(LiveTranscriptChannel channel, float[] samples) => [];
        public IReadOnlyList<(long StartSample, long EndSample)> Finish(LiveTranscriptChannel channel) => [];
        public void Dispose() => _disposed = true;
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool HasThreadAccess => true;

        public bool TryEnqueue(Action callback)
        {
            callback();
            return true;
        }

        public Task EnqueueAsync(Action callback, CancellationToken cancellationToken = default)
        {
            callback();
            return Task.CompletedTask;
        }
    }

    /// <summary>A working microphone in a silent room: packets arrive, with nothing in them.</summary>
    private sealed class SilentSource : IWaveIn
    {
        private Timer? _timer;

        public WaveFormat WaveFormat { get; set; } = new(16_000, 16, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public void StartRecording() =>
            _timer = new Timer(_ => DataAvailable?.Invoke(this, new WaveInEventArgs(new byte[640], 640)), null, 0, 20);

        public void StopRecording()
        {
            Dispose();
            RecordingStopped?.Invoke(this, new StoppedEventArgs());
        }

        public void Dispose() => Interlocked.Exchange(ref _timer, null)?.Dispose();
    }
}
