using System.Collections.Concurrent;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Core.Services;
using Muesli.Windows.WinUI.Services;
using NAudio.Wave;

namespace Muesli.Windows.WinUI.Services
{
    /// <summary>Stands in for the Windows media control, which needs WinRT and is never used by these captures.</summary>
    internal sealed class WinUiMediaPlaybackControl : IMediaPlaybackControl
    {
        public Task<IReadOnlyList<object>> PausePlayingAsync() => Task.FromResult<IReadOnlyList<object>>([]);
        public Task ResumeAsync(IReadOnlyList<object> paused) => Task.CompletedTask;
    }

    /// <summary>Stands in for the dictation rows' app icons, which are bitmaps kept after a paste.</summary>
    internal static class AppIcons
    {
        public static void Remember(DictationApp? app) => _ = app;
    }
}

namespace Muesli.Windows.Tests
{
    /// <summary>
    /// Escape during a Computer Use command, through the app's own contexts, recorder and planner
    /// service and the hook's own callback. Only the audio, the recognizer's answer and the desktop
    /// target are synthetic: no microphone, keyboard hook, model or network is used. Each test runs on
    /// its own UI thread, as these calls do in the app.
    /// </summary>
    [Collection(TimingSensitiveCollection.Name)]
    public sealed class PlannerEscapeCancellationTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        private WinUiDictationContext _dictation = null!;
        private WinUiComputerUseContext _computerUse = null!;
        private readonly Recognizer _recognizer = new();
        private readonly Planner _planner = new();

        private Task InAppAsync(Func<Task> test) => UiThread.RunAsync(async dispatcher =>
        {
            using var directory = new TestDirectory();
            var previousRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
            // Everything that asks for the current profile, such as the log, stays in the test folder.
            Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", directory.File("current"));
            try
            {
                using var library = new WinUiLibraryContext(
                    MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli")), _ => { });
                var settings = new WinUiSettingsContext(library, new InMemorySecretStore());
                settings.SaveProviderKeys("synthetic-key", "");
                settings.Save(settings.Load() with
                {
                    ComputerUseEnabled = true,
                    ComputerUsePlannerProvider = "openai",
                    ComputerUsePlannerModel = "synthetic-model",
                    ComputerUseAllowedApplications = "notepad"
                });
                var coordinator = new DictationCoordinator(
                    new NativeTranscriptionClient(
                        TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.DefaultModelId), _recognizer, _ => true),
                    new SoundFeedbackService(new SilentPlayer(), () => default),
                    new AudioCaptureService(directory.File("captures")) { SyntheticSource = () => new ToneSource() });
                using var dictation = _dictation = new WinUiDictationContext(
                    library, settings, dispatcher, coordinator, new WinUiMediaPlaybackControl());
                using var computerUse = _computerUse = new WinUiComputerUseContext(
                    library,
                    settings,
                    dictation,
                    _ => new ComputerUsePlannerService(_planner, _planner, _planner, _planner),
                    _ => new ComputerUseWindowTarget(1, "notepad", 1, 1));
                try
                {
                    await test();
                }
                finally
                {
                    // Closing waits for recognition that is still running.
                    _recognizer.Blocked.TrySetResult(new TranscriptionResult(""));
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", previousRoot);
            }
        });

        [Fact]
        public Task EscapeStopsACommandWhileRecognitionIsStillBlocked() => InAppAsync(async () =>
        {
            // Never looks at a cancellation token, as native recognition cannot.
            _recognizer.Answer = () => _recognizer.Blocked.Task;
            var stop = await StopSpeakingAsync();
            await _recognizer.Entered.Task.WaitAsync(Timeout);
            Assert.True(_dictation.CanCancelWithEscape);

            _ = _dictation.OnEscape();
            await stop.WaitAsync(Timeout);

            Assert.False(_recognizer.Blocked.Task.IsCompleted);
            await AssertStoppedWithoutPlanningAsync();

            // The abandoned recognition finishing later must not revive the command.
            _recognizer.Blocked.SetResult(new TranscriptionResult("open the abandoned file"));
            await AssertNextCommandRunsAsync();
        });

        // The hook discards the callback's task, so nothing below waits for it.
        [Fact]
        public Task EscapeHasCancelledTheSessionWhenTheHookReturns() => InAppAsync(async () =>
        {
            _recognizer.Answer = () => _recognizer.Blocked.Task;
            using var session = new CancellationTokenSource();
            await _dictation.StartPlannerCaptureAsync(session, null, _ => { }).WaitAsync(Timeout);
            await Task.Delay(HotkeyTriggerTiming.ShortDiscardMilliseconds + 200);
            var stop = _dictation.StopPlannerCaptureAsync(session);
            await _recognizer.Entered.Task.WaitAsync(Timeout);
            using var release = new ManualResetEventSlim();
            var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Token.Register(() =>
            {
                release.Wait(Timeout);
                callback.SetResult();
            });

            var signalled = _dictation.OnEscape();

            Assert.True(session.IsCancellationRequested);
            // A slow callback must not hold up the hook, which Windows removes when it stalls.
            Assert.False(callback.Task.IsCompleted);
            release.Set();
            await callback.Task.WaitAsync(Timeout);
            await signalled.WaitAsync(Timeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(Timeout));

            // The same key press has nothing to say to a session that starts later.
            _recognizer.Blocked.SetResult(new TranscriptionResult(""));
            _recognizer.Answer = () => Task.FromResult(new TranscriptionResult("a newer command"));
            using var newer = new CancellationTokenSource();
            await _dictation.StartPlannerCaptureAsync(newer, null, _ => { }).WaitAsync(Timeout);
            await Task.Delay(HotkeyTriggerTiming.ShortDiscardMilliseconds + 200);
            Assert.Equal("a newer command", await _dictation.StopPlannerCaptureAsync(newer).WaitAsync(Timeout));
            Assert.False(newer.IsCancellationRequested);
        });

        [Fact]
        public Task EscapeStopsACommandWhoseBlockedRecognitionIsReleasedAtOnce() => InAppAsync(async () =>
        {
            _recognizer.Answer = () => _recognizer.Blocked.Task;
            var stop = await StopSpeakingAsync();
            await _recognizer.Entered.Task.WaitAsync(Timeout);

            _ = _dictation.OnEscape();
            _recognizer.Blocked.SetResult(new TranscriptionResult("open the cancelled file"));

            await stop.WaitAsync(Timeout);
            await AssertStoppedWithoutPlanningAsync();
            await AssertNextCommandRunsAsync();
        });

        [Fact]
        public Task EscapeStopsACommandWhoseRecognitionReturnsTextAnyway() => InAppAsync(async () =>
        {
            // Whatever the hook only queued cannot run until the command has ended.
            using var pool = new BusyThreadPool();
            _recognizer.Answer = () =>
            {
                pool.Fill();
                _ = _dictation.OnEscape();
                return Task.FromResult(new TranscriptionResult("open the cancelled file"));
            };

            await (await StopSpeakingAsync()).WaitAsync(Timeout);
            pool.Release();

            await AssertStoppedWithoutPlanningAsync();
            await AssertNextCommandRunsAsync();
        });

        [Fact]
        public Task ThePlannerLettingGoRightAfterEscapeStillEndsBlockedRecognition() => InAppAsync(async () =>
        {
            _recognizer.Answer = () => _recognizer.Blocked.Task;
            var stop = await StopSpeakingAsync();
            await _recognizer.Entered.Task.WaitAsync(Timeout);

            // Escape's callbacks are still queued when the planner lets its session go.
            using var pool = new BusyThreadPool();
            pool.Fill();
            _ = _dictation.OnEscape();
            await _computerUse.CancelAsync();
            pool.Release();

            await stop.WaitAsync(Timeout);
            Assert.False(_recognizer.Blocked.Task.IsCompleted);
            await AssertStoppedWithoutPlanningAsync();
            _recognizer.Blocked.SetResult(new TranscriptionResult("open the abandoned file"));
            await AssertNextCommandRunsAsync();
        });

        [Theory]
        [InlineData("command")]
        [InlineData("silence")]
        [InlineData("failure")]
        public Task EveryExitGivesEscapeBackAndLeavesTheNextCommandAlone(string exit) => InAppAsync(async () =>
        {
            _recognizer.Answer = exit switch
            {
                "command" => () => Task.FromResult(new TranscriptionResult("open a file")),
                "silence" => () => Task.FromResult(new TranscriptionResult("")),
                _ => () => Task.FromException<TranscriptionResult>(new InvalidOperationException("synthetic failure"))
            };

            await (await StopSpeakingAsync()).WaitAsync(Timeout);

            Assert.Equal(exit == "command" ? 1 : 0, _planner.Runs);
            Assert.False(_computerUse.StopEnabled);
            Assert.False(_dictation.CanCancelWithEscape);
            await AssertNextCommandRunsAsync();
        });

        /// <summary>Records long enough to be transcribed, then stops; the result ends with the command.</summary>
        private async Task<Task> StopSpeakingAsync()
        {
            await _computerUse.ToggleVoiceAsync().WaitAsync(Timeout);
            Assert.True(_computerUse.IsListening, _computerUse.Status);
            await Task.Delay(HotkeyTriggerTiming.ShortDiscardMilliseconds + 200);
            return _computerUse.ToggleVoiceAsync();
        }

        private async Task AssertStoppedWithoutPlanningAsync()
        {
            Assert.Equal(0, _planner.Runs);
            Assert.False(File.Exists(_computerUse.TraceFilePath));
            Assert.Equal("Computer Use was stopped; no further actions were sent.", _computerUse.Status);
            Assert.False(_computerUse.StopEnabled);

            // Runs on the same queue, so it completes after Escape's own cleanup.
            using var nobody = new CancellationTokenSource();
            await _dictation.CancelPlannerCaptureAsync(nobody).WaitAsync(Timeout);
            Assert.False(_dictation.IsAuxiliarySession);
            Assert.False(_dictation.CanCancelWithEscape);
        }

        private async Task AssertNextCommandRunsAsync()
        {
            var before = _planner.Runs;
            _recognizer.Answer = () => Task.FromResult(new TranscriptionResult("open the next file"));

            await (await StopSpeakingAsync()).WaitAsync(Timeout);

            Assert.Equal(before + 1, _planner.Runs);
            Assert.Equal("open the next file", _planner.LastCommand);
            Assert.False(_planner.LastToken.IsCancellationRequested);
            Assert.False(_dictation.CanCancelWithEscape);
        }

        /// <summary>Occupies the thread pool, so work queued after <see cref="Fill"/> waits for <see cref="Release"/>.</summary>
        private sealed class BusyThreadPool : IDisposable
        {
            private readonly ManualResetEvent _release = new(false);

            public void Fill()
            {
                // Well above the threads the pool adds while a test holds it.
                for (var index = 0; index < 200; index++)
                    ThreadPool.UnsafeQueueUserWorkItem(_ => _release.WaitOne(Timeout), null);
            }

            public void Release() => _release.Set();

            // Left to the finalizer: a queued item may still be about to wait on it.
            public void Dispose() => Release();
        }

        internal sealed class Recognizer : ITranscriptionModelSessionFactory, ITranscriptionModelSession
        {
            public Func<Task<TranscriptionResult>> Answer { get; set; } = () => throw new InvalidOperationException("No answer set.");
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<TranscriptionResult> Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ITranscriptionModelSession Create(TranscriptionModelDefinition model) => this;
            public Task<ModelOperationResult> InitializeAsync() => Task.FromResult(new ModelOperationResult("ready"));
            public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords) => Answer();

            public Task<TranscriptionResult> TranscribeFileAsync(
                string title,
                string filePath,
                IProgress<TranscriptionProgress>? progress = null,
                CancellationToken cancellationToken = default,
                bool timeWords = true)
            {
                Entered.TrySetResult();
                return Answer();
            }

            public void Dispose() { }
        }

        /// <summary>Counts planner runs and answers each with a plan that has nothing left to do.</summary>
        private sealed class Planner :
            IComputerUseObservationSource, IComputerUsePlannerProvider, IComputerUseActionExecutor, IComputerUseConfirmation
        {
            public int Runs { get; private set; }
            public string? LastCommand { get; private set; }
            public CancellationToken LastToken { get; private set; }

            public Task<ComputerUseObservation> AcquireAsync(ComputerUsePrivacyOptions privacy, CancellationToken cancellationToken)
            {
                Runs++;
                LastToken = cancellationToken;
                return Task.FromResult(new ComputerUseObservation(
                    "observation", "fingerprint", "notepad", false, false, false, new VirtualScreenBounds(0, 0, 100, 100), []));
            }

            public Task<string> PlanAsync(ComputerUsePlanningRequest request, CancellationToken cancellationToken)
            {
                LastCommand = request.Command;
                return Task.FromResult("{}");
            }

            public Task<ComputerUseExecutionResult> ExecuteAsync(
                ComputerUseAction action, ComputerUseObservation observation, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("No action may be executed.");

            public Task<bool> ConfirmAsync(ComputerUseAction action, CancellationToken cancellationToken) => Task.FromResult(false);
        }

        /// <summary>A quiet 440 Hz tone in 20 ms packets.</summary>
        internal sealed class ToneSource : IWaveIn
        {
            private Timer? _timer;
            private int _sample;

            public WaveFormat WaveFormat { get; set; } = new(16_000, 16, 1);
            public event EventHandler<WaveInEventArgs>? DataAvailable;
            public event EventHandler<StoppedEventArgs>? RecordingStopped;

            public void StartRecording() => _timer = new Timer(_ => Send(), null, 0, 20);

            public void StopRecording()
            {
                Dispose();
                RecordingStopped?.Invoke(this, new StoppedEventArgs());
            }

            public void Dispose() => Interlocked.Exchange(ref _timer, null)?.Dispose();

            private void Send()
            {
                var packet = new byte[640];
                for (var index = 0; index < packet.Length; index += 2)
                {
                    var value = (short)(3_000 * Math.Sin(2 * Math.PI * 440 * _sample++ / 16_000));
                    BitConverter.TryWriteBytes(packet.AsSpan(index), value);
                }
                DataAvailable?.Invoke(this, new WaveInEventArgs(packet, packet.Length));
            }
        }

        internal sealed class SilentPlayer : ISystemSoundPlayer
        {
            public void Play(SoundCue cue) { }
        }

        /// <summary>One thread with a message queue: awaits resume on it and dispatched callbacks run on it.</summary>
        internal sealed class UiThread : SynchronizationContext, IUiDispatcher
        {
            private readonly BlockingCollection<Action> _queue = [];
            private int _threadId;

            public bool HasThreadAccess => Environment.CurrentManagedThreadId == _threadId;

            public static Task RunAsync(Func<IUiDispatcher, Task> body)
            {
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ui = new UiThread();
                new Thread(() => ui.Run(body, finished)) { IsBackground = true, Name = "Test UI thread" }.Start();
                return finished.Task;
            }

            private void Run(Func<IUiDispatcher, Task> body, TaskCompletionSource finished)
            {
                try
                {
                    _threadId = Environment.CurrentManagedThreadId;
                    SetSynchronizationContext(this);
                    var running = body(this);
                    running.ContinueWith(_ => _queue.CompleteAdding(), TaskScheduler.Default);
                    foreach (var work in _queue.GetConsumingEnumerable()) work();
                    running.GetAwaiter().GetResult();
                    finished.SetResult();
                }
                catch (Exception exception)
                {
                    finished.SetException(exception);
                }
            }

            public override void Post(SendOrPostCallback callback, object? state) => TryEnqueue(() => callback(state));

            public bool TryEnqueue(Action callback)
            {
                try
                {
                    _queue.Add(callback);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    // The test is over, as when the window has closed.
                    return false;
                }
            }

            public Task EnqueueAsync(Action callback, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
        }
    }
}
