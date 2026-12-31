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
    private const int LongEnough = HotkeyTriggerTiming.ShortDiscardMilliseconds + 200;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public enum Moment { Start, Recording, CaptureEnded, Transcribing }

    public enum Ending { Captured, Transcribed, Pasted, Failed, Short, Silent }

    [Theory]
    [InlineData(Moment.Start)]
    [InlineData(Moment.Recording)]
    [InlineData(Moment.CaptureEnded)]
    [InlineData(Moment.Transcribing)]
    public void On_at_any_moment_pastes_the_text_and_saves_nothing(Moment moment) => InApp(async app =>
    {
        if (moment == Moment.Start) app.SetPrivacy(true);
        await app.StartAsync();
        if (moment == Moment.Start) app.SetPrivacy(false);
        if (moment == Moment.Recording) app.TurnPrivacyOnAndOff();
        if (moment == Moment.CaptureEnded) app.Coordinator.CaptureEnded += app.TurnPrivacyOnAndOff;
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

    [Theory]
    [InlineData(Ending.Captured)]
    [InlineData(Ending.Transcribed)]
    [InlineData(Ending.Pasted)]
    [InlineData(Ending.Failed)]
    [InlineData(Ending.Short)]
    [InlineData(Ending.Silent)]
    public void Audio_another_program_has_open_is_never_kept_and_goes_once_it_is_closed(Ending ending) => InApp(async app =>
    {
        FileStream? reader = null;
        app.Coordinator.CaptureEnded += () =>
        {
            reader = OpenAgainstDeletion(Assert.Single(app.CaptureFiles));
            if (ending is Ending.Captured or Ending.Short or Ending.Silent) app.TurnPrivacyOnAndOff();
        };
        app.Recognizer.Answer = _ =>
        {
            Assert.False(File.Exists(app.KeptAudio));
            if (ending is Ending.Transcribed or Ending.Failed) app.TurnPrivacyOnAndOff();
            return ending == Ending.Failed
                ? Task.FromException<TranscriptionResult>(new InvalidOperationException("synthetic failure"))
                : Task.FromResult(new TranscriptionResult(Spoken));
        };
        if (ending == Ending.Pasted) app.Keyboard.Typing = () =>
        {
            Assert.False(File.Exists(app.KeptAudio));
            app.TurnPrivacyOnAndOff();
        };
        if (ending == Ending.Silent) app.Loudness = 0;

        try
        {
            await app.StartAsync(milliseconds: ending == Ending.Short ? 60 : LongEnough);
            if (ending == Ending.Failed) await Assert.ThrowsAsync<InvalidOperationException>(app.StopAsync);
            else await app.StopAsync();

            // The dictation is over, and did not wait for the reader. Longer than the quick attempts take.
            var recording = Assert.Single(app.CaptureFiles);
            await Task.Delay(500);
            Assert.Equal([recording], app.CaptureFiles);
            Assert.NotEqual(app.KeptAudio, recording);
        }
        finally
        {
            reader?.Dispose();
        }

        await HeldDictationDecodingTests.UntilAsync(() => app.CaptureFiles.Length == 0);
        // Only text pasted before the mode came on had been saved.
        Assert.Equal(ending == Ending.Pasted ? 1 : 0, app.History.Count);
    });

    [Fact]
    public void Late_cleanup_of_a_private_dictation_leaves_the_ones_before_and_after_it_alone() => InApp(async app =>
    {
        await app.StartAsync();
        await app.StopAsync();
        var before = File.ReadAllBytes(app.KeptAudio);

        FileStream? reader = null;
        void Private()
        {
            reader = OpenAgainstDeletion(app.CaptureFiles.Single(path => path != app.KeptAudio));
            app.TurnPrivacyOnAndOff();
        }
        app.Coordinator.CaptureEnded += Private;
        try
        {
            await app.StartAsync();
            await app.StopAsync();
            app.Coordinator.CaptureEnded -= Private;
            Assert.Equal(before, File.ReadAllBytes(app.KeptAudio));

            await app.StartAsync(milliseconds: LongEnough + 200);
            await app.StopAsync();
            Assert.Equal(2, app.CaptureFiles.Length);
        }
        finally
        {
            reader?.Dispose();
        }
        var after = File.ReadAllBytes(app.KeptAudio);
        Assert.NotEqual(before, after);

        await HeldDictationDecodingTests.UntilAsync(() => app.CaptureFiles.Length == 1);
        Assert.Equal(after, File.ReadAllBytes(app.KeptAudio));
        Assert.Equal(2, app.History.Count);
    });

    [Fact]
    public void An_ordinary_dictation_is_kept_even_while_another_program_has_it_open() => InApp(async app =>
    {
        FileStream? reader = null;
        app.Coordinator.CaptureEnded += () => reader = OpenAgainstDeletion(Assert.Single(app.CaptureFiles));
        byte[] recorded;
        try
        {
            await app.StartAsync();
            await app.StopAsync();
            recorded = new byte[reader!.Length];
            await reader.ReadExactlyAsync(recorded);
        }
        finally
        {
            reader?.Dispose();
        }

        await HeldDictationDecodingTests.UntilAsync(() => app.CaptureFiles.Length == 1);
        Assert.Equal(recorded, File.ReadAllBytes(app.KeptAudio));
        Assert.Equal(Spoken, app.History.Single().Text);
    });

    [Fact]
    public void A_previous_copy_another_program_has_open_does_not_fail_the_dictation() => InApp(async app =>
    {
        await app.StartAsync();
        await app.StopAsync();
        var before = File.ReadAllBytes(app.KeptAudio);

        using (OpenAgainstDeletion(app.KeptAudio))
        {
            await app.StartAsync();
            await app.StopAsync();
        }

        Assert.Equal("Dictation inserted", app.Dictation.Status);
        Assert.Equal(2, app.History.Count);
        Assert.Equal(before, File.ReadAllBytes(app.KeptAudio));
        await HeldDictationDecodingTests.UntilAsync(() => app.CaptureFiles.Length == 1);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Escape_deletes_a_recording_only_after_recognition_has_finished_with_it(bool isPrivate) => InApp(async app =>
    {
        var reading = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Recognizer.Answer = async path =>
        {
            reading.SetResult(path);
            await release.Task;
            return new TranscriptionResult(Spoken);
        };
        try
        {
            await app.StartAsync();
            var stop = app.StopAsync();
            var recording = await reading.Task.WaitAsync(Timeout);
            if (isPrivate) app.TurnPrivacyOnAndOff();
            await app.Dictation.OnEscape().WaitAsync(Timeout);
            await stop;

            Assert.True(File.Exists(recording));
            Assert.Empty(app.History);
        }
        finally
        {
            release.TrySetResult();
        }

        // As before, cancelling an ordinary dictation keeps the benchmark copy.
        string[] kept = isPrivate ? [] : [app.KeptAudio];
        await HeldDictationDecodingTests.UntilAsync(() => app.CaptureFiles.SequenceEqual(kept));
    });

    [Theory]
    [InlineData(FileShare.Read | FileShare.Delete)] // As NativeParakeetClient shares it.
    [InlineData(FileShare.Read)]
    public void Escape_keeps_no_audio_while_recognition_is_still_reading_it(FileShare sharing) => InApp(async app =>
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Recognizer.Answer = async path =>
        {
            await using var audio = new FileStream(path, FileMode.Open, FileAccess.Read, sharing);
            reading.SetResult();
            await release.Task;
            return new TranscriptionResult(Spoken);
        };
        try
        {
            await app.StartAsync();
            var stop = app.StopAsync();
            await reading.Task.WaitAsync(Timeout);
            Assert.False(File.Exists(app.KeptAudio));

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

        await HeldDictationDecodingTests.UntilAsync(() => app.CaptureFiles.Length == 0);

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

    [Fact]
    public async Task Background_deletion_ends_by_itself_and_the_next_recording_resumes_it()
    {
        using var directory = new TestDirectory();
        var recording = directory.File($"dictation-tmp-1767000000123-{Guid.NewGuid():N}.wav");
        File.WriteAllText(recording, "audio");
        var deletion = new DictationAudioDeletion(attempts: 2, TimeSpan.FromMilliseconds(10));

        using (OpenAgainstDeletion(recording))
        {
            deletion.Defer(recording);
            Assert.True(deletion.IsRunning);
            await HeldDictationDecodingTests.UntilAsync(() => !deletion.IsRunning);
        }
        Assert.True(File.Exists(recording));

        deletion.Resume();
        await HeldDictationDecodingTests.UntilAsync(() => !File.Exists(recording));
        await HeldDictationDecodingTests.UntilAsync(() => !deletion.IsRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Background_deletion_waits_while_the_folder_is_redirected_or_missing(bool redirected)
    {
        using var directory = new TestDirectory();
        var captures = directory.File("captures");
        var elsewhere = directory.File("elsewhere");
        var recording = Path.Combine(captures, $"dictation-tmp-1767000000123-{Guid.NewGuid():N}.wav");
        var moved = Path.Combine(elsewhere, Path.GetFileName(recording));
        Directory.CreateDirectory(captures);
        File.WriteAllText(recording, "audio");
        var deletion = new DictationAudioDeletion(attempts: 2, TimeSpan.FromMilliseconds(10));

        // First refused in its own folder, so only the retries see the change.
        using (OpenAgainstDeletion(recording))
        {
            deletion.Defer(recording);
            await HeldDictationDecodingTests.UntilAsync(() => !deletion.IsRunning);
        }
        Directory.Move(captures, elsewhere);
        if (redirected) ManagedLibraryTests.Junction(captures, elsewhere);
        deletion.Resume();
        await HeldDictationDecodingTests.UntilAsync(() => !deletion.IsRunning);
        Assert.Equal("audio", File.ReadAllText(moved));

        // Still waiting for it: once the folder is back, the next recording's retry deletes it.
        if (redirected) Directory.Delete(captures);
        Directory.Move(elsewhere, captures);
        deletion.Resume();
        await HeldDictationDecodingTests.UntilAsync(() => !File.Exists(recording));
    }

    [Fact]
    public void Cancelling_a_private_dictation_does_not_even_start_a_copy()
    {
        using var directory = new TestDirectory();
        using var hold = Hold(directory, heldMs: 1_000);
        var recording = Assert.Single(Directory.GetFiles(directory.Path));
        var recognition = new TaskCompletionSource();
        hold.ReadBy(recognition.Task);
        var asked = 0;

        // Shared with nobody, so starting a copy would throw.
        using (new FileStream(recording, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            hold.KeepAsLatest(_ =>
            {
                asked++;
                Assert.Equal([recording], Directory.GetFiles(directory.Path));
                return false;
            });
        }

        Assert.Equal(1, asked);
        hold.Dispose();
        Assert.Equal([recording], Directory.GetFiles(directory.Path));
        recognition.SetResult();
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Theory]
    [InlineData("last-dictation.wav")] // The next dictation reuses this name.
    [InlineData("dictation-tmp-notes.wav")]
    [InlineData("meeting-mic-merged-0123456789abcdef0123456789abcdef.wav")]
    public void Background_deletion_takes_only_files_of_a_single_dictation(string name)
    {
        using var directory = new TestDirectory();
        var deletion = new DictationAudioDeletion(attempts: 2, TimeSpan.FromMilliseconds(10));

        deletion.Defer(directory.File(name));

        Assert.False(deletion.IsRunning);
    }

    [Theory]
    [InlineData(2)] // Before the copy is made.
    [InlineData(3)] // While it is being made.
    public void Privacy_mode_coming_on_before_the_copy_is_in_place_leaves_no_copy(int privateFrom)
    {
        using var directory = new TestDirectory();
        using var hold = Hold(directory, heldMs: 1_000);
        var recording = Assert.Single(Directory.GetFiles(directory.Path));
        var asked = 0;

        using (OpenAgainstDeletion(recording))
        {
            hold.KeepAsLatest(keep =>
            {
                if (++asked == privateFrom) return false;
                // Two files only while the copy is waiting to be put in place.
                Assert.Equal(asked == 3 ? 2 : 1, Directory.GetFiles(directory.Path).Length);
                keep();
                return true;
            });
        }

        Assert.Equal(privateFrom, asked);
        Assert.Equal([recording], Directory.GetFiles(directory.Path));
        hold.Dispose();
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Theory]
    [InlineData(false, true, false)] // Over the bound: neither it nor the previous copy stays.
    [InlineData(true, true, true)] // Private: the previous copy is not its to remove.
    [InlineData(false, false, true)] // The microphone never sent anything.
    public void Audio_that_cannot_be_kept_follows_the_retention_bound(bool isPrivate, bool hasAudio, bool previousStays)
    {
        using var directory = new TestDirectory();
        var previous = directory.File("last-dictation.wav");
        File.WriteAllText(previous, "previous");

        using (var hold = Hold(directory, BenchmarkCaptureRetentionPolicy.MaximumDurationMs + 1, hasAudio))
        {
            hold.KeepAsLatest(keep =>
            {
                if (!isPrivate) keep();
                return !isPrivate;
            });
        }

        string[] expected = previousStays ? [previous] : [];
        Assert.Equal(expected, Directory.GetFiles(directory.Path));
    }

    private static DictationAudioHold Hold(TestDirectory directory, int heldMs, bool hasAudio = true)
    {
        var recording = directory.File($"dictation-tmp-1767000000123-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(recording, new byte[1_000]);
        var hold = new DictationAudioHold();
        hold.Take(new CapturedAudio(recording, recording, [recording], 1_000, heldMs, 0, 0, "test", "test") { HasAudio = hasAudio });
        return hold;
    }

    /// <summary>As a program that does not share deletion: Windows then refuses to delete or rename the file.</summary>
    private static FileStream OpenAgainstDeletion(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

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
                new AudioCaptureService(directory.File("captures")) { SyntheticSource = () => new ToneSource(Loudness) });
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
        public string[] CaptureFiles => Directory.GetFiles(Path.GetDirectoryName(KeptAudio)!);
        public int Loudness { get; set; } = 3_000;
        public IReadOnlyList<PersistedDictation> History => _library.History.LoadDictations();
        public int PastedEvents => Volatile.Read(ref _pastedEvents);

        public void SetPrivacy(bool on) => Settings.Update(settings => settings with { PrivateMode = on });

        public void TurnPrivacyOnAndOff()
        {
            SetPrivacy(true);
            SetPrivacy(false);
        }

        /// <summary>Records, by default long enough to be transcribed.</summary>
        public async Task StartAsync(bool paste = true, int milliseconds = LongEnough)
        {
            await Dictation.StartAsync(shouldPasteToActiveApp: paste).WaitAsync(Timeout);
            Assert.True(Dictation.IsRecording, Dictation.Status);
            await Task.Delay(milliseconds);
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
    private sealed class ToneSource(int loudness) : IWaveIn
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
                var value = (short)(loudness * Math.Sin(2 * Math.PI * 440 * _sample++ / 16_000));
                BitConverter.TryWriteBytes(packet.AsSpan(index), value);
            }
            DataAvailable?.Invoke(this, new WaveInEventArgs(packet, packet.Length));
        }
    }
}
