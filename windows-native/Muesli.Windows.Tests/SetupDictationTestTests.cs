using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using static Muesli.Windows.Tests.PlannerEscapeCancellationTests;

namespace Muesli.Windows.Tests;

/// <summary>
/// Setup's dictation test, held or toggled, through the app's own dictation context and the keyboard
/// hook's callbacks. The audio and the recognizer's answer are synthetic.
/// </summary>
[Collection(TimingSensitiveCollection.Name)]
public sealed class SetupDictationTestTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private WinUiDictationContext _dictation = null!;
    private WinUiLibraryContext _library = null!;
    private readonly Recognizer _recognizer = new() { Answer = () => Task.FromResult(new TranscriptionResult("testing this one out")) };
    private readonly Events _events = new();

    private Task InSetupAsync(string hotkey, string mode, Func<Task> test) => UiThread.RunAsync(async dispatcher =>
    {
        using var directory = new TestDirectory();
        var previousRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
        Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", directory.File("current"));
        try
        {
            using var library = _library = new WinUiLibraryContext(
                MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli")), _ => { });
            var settings = new WinUiSettingsContext(library, new InMemorySecretStore());
            settings.Update(latest => latest with { Hotkey = hotkey, DictationRecordingMode = mode });
            var coordinator = new DictationCoordinator(
                new NativeTranscriptionClient(TranscriptionModelCatalog.GetRequired(settings.Load().DictationModelId), _recognizer, _ => true),
                new SoundFeedbackService(new SilentPlayer(), () => default),
                new AudioCaptureService(directory.File("captures")) { SyntheticSource = () => new ToneSource() });
            using var dictation = _dictation = new WinUiDictationContext(
                library, settings, dispatcher, coordinator, new WinUiMediaPlaybackControl());
            dictation.RouteHotkeyToTest(new DictationTestRoute(
                () => null, () => true, () => _events.Listening.TrySetResult(),
                text => _events.Ended.TrySetResult(text), failure => _events.Ended.TrySetResult($"failed: {failure}")));
            await test();
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", previousRoot);
        }
    });

    [Fact]
    public Task Holding_the_shortcut_records_until_it_is_released() => InSetupAsync("F8", DictationRecordingModes.HoldToTalk, async () =>
    {
        _dictation.OnShortcutDown();
        await SpeakAsync();
        _dictation.OnShortcutUp();

        Assert.Equal("testing this one out", await _events.Ended.Task.WaitAsync(Timeout));
        Assert.Empty(_library.History.LoadDictations());
    });

    [Fact]
    public Task Toggling_records_until_the_shortcut_is_pressed_again() => InSetupAsync("Ctrl+Space", DictationRecordingModes.PressToToggle, async () =>
    {
        _dictation.OnShortcutDown();
        _dictation.OnShortcutUp();
        await SpeakAsync();
        Assert.True(_dictation.IsRecording);
        Assert.False(_events.Ended.Task.IsCompleted);

        _dictation.OnShortcutDown();
        _dictation.OnShortcutUp();

        Assert.Equal("testing this one out", await _events.Ended.Task.WaitAsync(Timeout));
        Assert.Empty(_library.History.LoadDictations());
    });

    [Theory]
    [InlineData("F8", DictationRecordingModes.HoldToTalk, "Hold")]
    [InlineData("Ctrl+Space", DictationRecordingModes.PressToToggle, "Press")]
    public Task Escape_ends_the_test_without_a_transcript(string hotkey, string mode, string verb) => InSetupAsync(hotkey, mode, async () =>
    {
        _dictation.OnShortcutDown();
        if (mode == DictationRecordingModes.PressToToggle) _dictation.OnShortcutUp();
        await SpeakAsync();
        Assert.True(_dictation.CanCancelWithEscape);

        await _dictation.OnEscape().WaitAsync(Timeout);

        Assert.Equal($"failed: Test cancelled. {verb} the shortcut to try again.", await _events.Ended.Task.WaitAsync(Timeout));
        await _dictation.CancelAsync().WaitAsync(Timeout);
        Assert.False(_dictation.IsRecording);
    });

    [Fact]
    public Task Closing_setup_ends_a_toggled_test_that_is_still_recording() => InSetupAsync("Ctrl+Space", DictationRecordingModes.PressToToggle, async () =>
    {
        _dictation.OnShortcutDown();
        _dictation.OnShortcutUp();
        await SpeakAsync();

        _dictation.RouteHotkeyToTest(null);
        await _dictation.CancelAsync().WaitAsync(Timeout);

        Assert.False(_dictation.IsRecording);
        Assert.False(_dictation.IsAuxiliarySession);
        Assert.Empty(_library.History.LoadDictations());
    });

    private async Task SpeakAsync()
    {
        await Task.WhenAny(_events.Listening.Task, _events.Ended.Task).WaitAsync(Timeout);
        Assert.True(_events.Listening.Task.IsCompleted, _events.Ended.Task.IsCompleted ? _events.Ended.Task.Result : "");
        await Task.Delay(HotkeyTriggerTiming.ShortDiscardMilliseconds + 200);
    }

    private sealed class Events
    {
        public TaskCompletionSource Listening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
