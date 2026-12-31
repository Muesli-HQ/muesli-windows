using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

/// <summary>
/// Privacy mode on at any moment of a dictation keeps its text and audio unsaved, also when the mode is
/// off again each time the dictation looks. These run the app's own settings, library, recorder and
/// dictation contexts. The microphone, recognizer, clipboard, window and keyboard are synthetic.
/// </summary>
[Collection(TimingSensitiveCollection.Name)]
public sealed class DictationPrivacySessionTests
{
    private const string Spoken = "Synthetic words";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public enum Moment { Start, Recording, AudioKept, Transcribing }

    [Theory]
    [InlineData(Moment.Start)]
    [InlineData(Moment.Recording)]
    [InlineData(Moment.AudioKept)]
    [InlineData(Moment.Transcribing)]
    public void On_at_any_moment_pastes_the_text_and_saves_nothing(Moment moment) => InApp(async app =>
    {
        if (moment == Moment.Start) app.SetPrivacy(true);
        await app.StartAsync();
        if (moment == Moment.Start) app.SetPrivacy(false);
        if (moment == Moment.Recording) app.TurnPrivacyOnAndOff();
        if (moment == Moment.AudioKept) app.Coordinator.CaptureEnded += app.TurnPrivacyOnAndOff;
        if (moment == Moment.Transcribing) app.Recognizer.Answer = _ =>
        {
            app.TurnPrivacyOnAndOff();
            return Task.FromResult(new TranscriptionResult(Spoken));
        };

        await app.StopAsync();

        Assert.False(app.Settings.Load().PrivateMode);
        Assert.Equal(Spoken, app.Keyboard.Typed.Single().Trim());
        Assert.Equal(DictationPrivacy.InsertedStatus, app.Dictation.Status);
        app.AssertNothingSaved();
        Assert.Equal(0, app.PastedEvents);
    });

    [Fact]
    public void A_private_dictation_does_not_make_the_next_one_private() => InApp(async app =>
    {
        await app.StartAsync();
        app.TurnPrivacyOnAndOff();
        await app.StopAsync();
        app.AssertNothingSaved();

        await app.StartAsync();
        await app.StopAsync();

        Assert.Equal(Spoken, app.History.Single().Text);
        Assert.True(File.Exists(app.KeptAudio));
        Assert.Equal(2, app.Keyboard.Typed.Count);
        Assert.Equal(1, app.PastedEvents);
    });

    [Fact]
    public void Turning_it_on_and_off_between_dictations_or_changing_other_settings_saves_as_usual() => InApp(async app =>
    {
        app.TurnPrivacyOnAndOff();
        await app.StartAsync();
        app.Settings.Update(settings => settings with { Theme = "light" });
        app.Settings.Save(app.Settings.Load() with { UserName = "Ada" });
        app.Settings.SaveProviderKey(SettingsStore.OpenAISecretKey, "synthetic-key");
        await app.StopAsync();

        Assert.Equal(Spoken, app.History.Single().Text);
        Assert.True(File.Exists(app.KeptAudio));
        Assert.Equal(1, app.PastedEvents);
    });

    [Fact]
    public void Escape_removes_the_audio_while_recognition_is_still_reading_it() => InApp(async app =>
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Recognizer.Answer = async path =>
        {
            // Shared as NativeParakeetClient shares it.
            await using var audio = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            reading.SetResult();
            await release.Task;
            return new TranscriptionResult(Spoken);
        };
        try
        {
            await app.StartAsync();
            var stop = app.StopAsync();
            await reading.Task.WaitAsync(Timeout);
            Assert.True(File.Exists(app.KeptAudio));

            app.TurnPrivacyOnAndOff();
            await app.Dictation.OnEscape().WaitAsync(Timeout);
            await stop;

            Assert.False(release.Task.IsCompleted);
            app.AssertNothingSaved();
            Assert.Empty(app.Keyboard.Typed);
        }
        finally
        {
            release.TrySetResult();
        }

        // Runs behind Escape's own cleanup, and is an ordinary dictation again.
        await app.Dictation.CancelAsync().WaitAsync(Timeout);
        app.Recognizer.Answer = _ => Task.FromResult(new TranscriptionResult(Spoken));
        await app.StartAsync();
        await app.StopAsync();
        Assert.Equal(Spoken, app.History.Single().Text);
    });

    [Fact]
    public void A_failed_recognition_keeps_nothing() => InApp(async app =>
    {
        app.Recognizer.Answer = _ =>
        {
            app.TurnPrivacyOnAndOff();
            return Task.FromException<TranscriptionResult>(new InvalidOperationException("synthetic failure"));
        };
        await app.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(app.StopAsync);

        app.AssertNothingSaved();
        Assert.Empty(app.Keyboard.Typed);
    });

    [Fact]
    public void Without_a_window_to_paste_into_the_text_goes_to_the_clipboard() => InApp(async app =>
    {
        await app.StartAsync(paste: false);
        app.TurnPrivacyOnAndOff();
        await app.StopAsync();

        Assert.Equal(Spoken, app.Clipboard.Text);
        Assert.Equal(DictationPrivacy.CopiedStatus, app.Dictation.Status);
        app.AssertNothingSaved();
    });

    [Fact]
    public void On_during_the_paste_removes_the_audio_and_makes_no_suggestions() => InApp(async app =>
    {
        app.Keyboard.Typing = app.TurnPrivacyOnAndOff;
        await app.StartAsync();
        await app.StopAsync();

        // The text was saved while the mode had been off throughout, so it stays.
        Assert.Equal(Spoken, app.History.Single().Text);
        Assert.False(File.Exists(app.KeptAudio));
        Assert.Equal(0, app.PastedEvents);
    });

    [Fact]
    public void Every_change_counts_before_observers_hear_of_it() => InApp(app =>
    {
        var settings = app.Settings;
        var mark = settings.PrivacyMark;
        var heard = new List<bool>();
        settings.Changed += (_, _) => heard.Add(settings.WasPrivateSince(mark));

        settings.Save(settings.Load() with { UserName = "Ada" });
        app.SetPrivacy(true);
        app.SetPrivacy(true);
        app.SetPrivacy(false);
        Assert.Equal([false, true, true], heard);

        // On at the mark counts, before and after it is turned off.
        app.SetPrivacy(true);
        var whileOn = settings.PrivacyMark;
        Assert.True(settings.WasPrivateSince(whileOn));
        app.SetPrivacy(false);
        Assert.True(settings.WasPrivateSince(whileOn));
        Assert.False(settings.WasPrivateSince(settings.PrivacyMark));
        return Task.CompletedTask;
    });

    [Fact]
    public void It_cannot_come_on_between_the_check_and_the_end_of_the_save() => InApp(async app =>
    {
        var mark = app.Settings.PrivacyMark;
        Task? turnOn = null;
        var saved = app.Settings.SaveUnlessPrivateSince(mark, () =>
        {
            using var started = new ManualResetEventSlim();
            turnOn = Task.Run(() => { started.Set(); app.SetPrivacy(true); });
            Assert.True(started.Wait(Timeout));
            Assert.False(turnOn.Wait(200));
            Assert.False(app.Settings.Load().PrivateMode);
        });

        Assert.True(saved);
        await turnOn!.WaitAsync(Timeout);
        app.SetPrivacy(false);
        Assert.False(app.Settings.SaveUnlessPrivateSince(mark, () => Assert.Fail("Saved a private dictation.")));
    });

    /// <summary>Runs a test against the app's contexts. The library's profile lease belongs to this thread, so it waits here.</summary>
    private static void InApp(Func<App, Task> test)
    {
        using var directory = new TestDirectory();
        var previousRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
        // Everything that asks for the current profile, such as the log, stays in the test folder.
        Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", directory.File("current"));
        try
        {
            using var app = new App(directory);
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
        private int _pastedEvents;

        public App(TestDirectory directory)
        {
            _library = new WinUiLibraryContext(
                MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli")), _ => { });
            Settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
            Settings.Update(settings => settings with
            {
                DictationModelId = TranscriptionModelCatalog.DefaultModelId,
                PasteShortcut = PasteShortcuts.TypeText
            });
            KeptAudio = Path.Combine(directory.File("captures"), "last-dictation.wav");
            Coordinator = new DictationCoordinator(
                new NativeTranscriptionClient(
                    TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.DefaultModelId), Recognizer, _ => true),
                new SoundFeedbackService(new SilentPlayer(), () => default),
                new AudioCaptureService(directory.File("captures")) { SyntheticSource = () => new ToneSource() });
            Dictation = new WinUiDictationContext(
                _library, Settings, new InlineDispatcher(), Coordinator, new WinUiMediaPlaybackControl(),
                paste: new ActiveAppPasteService(Clipboard, new TargetWindow(), Keyboard));
            Dictation.DictationPasted += (_, _, _) => Interlocked.Increment(ref _pastedEvents);
        }

        public WinUiSettingsContext Settings { get; }
        public WinUiDictationContext Dictation { get; }
        public DictationCoordinator Coordinator { get; }
        public Recognizer Recognizer { get; } = new();
        public Clipboard Clipboard { get; } = new();
        public Keyboard Keyboard { get; } = new();
        public string KeptAudio { get; }
        public IReadOnlyList<PersistedDictation> History => _library.History.LoadDictations();
        public int PastedEvents => Volatile.Read(ref _pastedEvents);

        public void SetPrivacy(bool on) => Settings.Update(settings => settings with { PrivateMode = on });

        public void TurnPrivacyOnAndOff()
        {
            SetPrivacy(true);
            SetPrivacy(false);
        }

        /// <summary>Records long enough to be transcribed.</summary>
        public async Task StartAsync(bool paste = true)
        {
            await Dictation.StartAsync(shouldPasteToActiveApp: paste).WaitAsync(Timeout);
            Assert.True(Dictation.IsRecording, Dictation.Status);
            await Task.Delay(HotkeyTriggerTiming.ShortDiscardMilliseconds + 200);
        }

        public Task StopAsync() => Dictation.StopRecordingAsync().WaitAsync(Timeout);

        public void AssertNothingSaved()
        {
            Assert.Empty(History);
            Assert.False(File.Exists(KeptAudio));
        }

        public void Dispose()
        {
            Dictation.Dispose();
            _library.Dispose();
        }
    }

    private sealed class Recognizer : ITranscriptionModelSessionFactory, ITranscriptionModelSession
    {
        public Func<string, Task<TranscriptionResult>> Answer { get; set; } = _ => Task.FromResult(new TranscriptionResult(Spoken));

        public ITranscriptionModelSession Create(TranscriptionModelDefinition model) => this;
        public Task<ModelOperationResult> InitializeAsync() => Task.FromResult(new ModelOperationResult("ready"));
        public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords) => throw new NotSupportedException();

        public Task<TranscriptionResult> TranscribeFileAsync(string title, string filePath,
            IProgress<TranscriptionProgress>? progress = null, CancellationToken cancellationToken = default, bool timeWords = true) =>
            Answer(filePath);

        public void Dispose() { }
    }

    private sealed class Clipboard : IClipboardAdapter
    {
        public string? Text { get; private set; }

        public Task<ClipboardSnapshot> CaptureAsync(CancellationToken cancellationToken) => Task.FromResult(new ClipboardSnapshot(Text));
        public Task<string?> ReadTextAsync(CancellationToken cancellationToken) => Task.FromResult(Text);
        public Task RestoreAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetTextAsync(string text, CancellationToken cancellationToken)
        {
            Text = text;
            return Task.CompletedTask;
        }
    }

    // A handle no window has, so nothing on the desktop is looked at.
    private sealed class TargetWindow : IWindowActivationAdapter
    {
        public IntPtr ForegroundWindow => new(-2);
        public bool Exists(IntPtr window) => window == ForegroundWindow;
        public bool RequestForeground(IntPtr window) => true;
    }

    private sealed class Keyboard : IKeyboardInputAdapter
    {
        public List<string> Typed { get; } = [];
        public Action? Typing { get; set; }

        public bool SendPasteShortcut(PasteChord chord) => throw new NotSupportedException();

        public TextInputResult SendText(string text)
        {
            Typing?.Invoke();
            Typed.Add(text);
            return new TextInputResult(true, true);
        }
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

    private sealed class SilentPlayer : ISystemSoundPlayer
    {
        public void Play(SoundCue cue) { }
    }

    /// <summary>A quiet 440 Hz tone in 20 ms packets.</summary>
    private sealed class ToneSource : IWaveIn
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
}
