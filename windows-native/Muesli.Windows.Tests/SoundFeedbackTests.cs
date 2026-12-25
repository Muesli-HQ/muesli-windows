namespace Muesli.Windows.Tests;

public sealed class SoundFeedbackTests
{
    [Fact]
    public void DisabledSettingNeverPlaysAnyCue()
    {
        foreach (var cue in Enum.GetValues<SoundCue>())
        {
            Assert.False(SoundFeedbackPolicy.ShouldPlay(
                cue, enabled: false, AudioOutputRouteKind.SpeakerLike, DictationSessionKind.Interactive));
        }
    }

    [Fact]
    public void LifecycleCuesAreMutedOnlyOnHeadphoneLikeOutput()
    {
        // Endpoints that report no form factor are ordinary speakers far more often than not.
        Assert.True(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationStart, true, AudioOutputRouteKind.Unknown, DictationSessionKind.Interactive));
        Assert.True(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationStart, true, AudioOutputRouteKind.SpeakerLike, DictationSessionKind.Interactive));
        Assert.True(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationInsert, true, AudioOutputRouteKind.SpeakerLike, DictationSessionKind.Interactive));

        Assert.False(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationStart, true, AudioOutputRouteKind.HeadphoneLike, DictationSessionKind.Interactive));
        Assert.False(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationInsert, true, AudioOutputRouteKind.HeadphoneLike, DictationSessionKind.Interactive));
    }

    [Fact]
    public void ModelReadyIgnoresHeadphoneSuppressionAndStillHonorsTheSetting()
    {
        Assert.True(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.ModelReady, true, AudioOutputRouteKind.HeadphoneLike, DictationSessionKind.Interactive));
        Assert.True(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.ModelReady, true, AudioOutputRouteKind.Unknown, DictationSessionKind.SetupTest));
        Assert.False(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.ModelReady, false, AudioOutputRouteKind.SpeakerLike, DictationSessionKind.Interactive));
    }

    [Fact]
    public void SetupAndAuxiliarySessionsSuppressLifecycleCues()
    {
        Assert.False(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationStart, true, AudioOutputRouteKind.SpeakerLike, DictationSessionKind.SetupTest));
        Assert.False(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationInsert, true, AudioOutputRouteKind.SpeakerLike, DictationSessionKind.Auxiliary));
        Assert.True(SoundFeedbackPolicy.ShouldPlay(
            SoundCue.DictationStart, true, AudioOutputRouteKind.SpeakerLike, DictationSessionKind.Interactive));
    }

    [Theory]
    [InlineData(AudioOutputRouteClassifier.FormFactorSpeakers, AudioOutputRouteKind.SpeakerLike)]
    [InlineData(AudioOutputRouteClassifier.FormFactorLineLevel, AudioOutputRouteKind.SpeakerLike)]
    [InlineData(AudioOutputRouteClassifier.FormFactorSpdif, AudioOutputRouteKind.SpeakerLike)]
    [InlineData(AudioOutputRouteClassifier.FormFactorDigitalAudioDisplayDevice, AudioOutputRouteKind.SpeakerLike)]
    [InlineData(AudioOutputRouteClassifier.FormFactorHeadphones, AudioOutputRouteKind.HeadphoneLike)]
    [InlineData(AudioOutputRouteClassifier.FormFactorHeadset, AudioOutputRouteKind.HeadphoneLike)]
    [InlineData(AudioOutputRouteClassifier.FormFactorHandset, AudioOutputRouteKind.HeadphoneLike)]
    [InlineData(AudioOutputRouteClassifier.FormFactorUnknown, AudioOutputRouteKind.Unknown)]
    [InlineData(AudioOutputRouteClassifier.FormFactorRemoteNetworkDevice, AudioOutputRouteKind.Unknown)]
    [InlineData(AudioOutputRouteClassifier.FormFactorMicrophone, AudioOutputRouteKind.Unknown)]
    public void FormFactorMapsToTheOgRouteKinds(int formFactor, AudioOutputRouteKind expected)
    {
        Assert.Equal(expected, AudioOutputRouteClassifier.Classify(new OutputDeviceDescription(formFactor, HasRender: true)));
        Assert.Equal(AudioOutputRouteKind.Unknown, AudioOutputRouteClassifier.Classify(new OutputDeviceDescription(formFactor, HasRender: false)));
    }

    [Fact]
    public void LocatorPicksTheFirstExistingWindowsMediaCandidate()
    {
        using var directory = new TestDirectory();
        File.WriteAllBytes(Path.Combine(directory.Path, "notify.wav"), [0]);
        File.WriteAllBytes(Path.Combine(directory.Path, "Windows Notify.wav"), [1]);

        var path = WindowsSystemSoundLocator.Resolve(SoundCue.DictationInsert, directory.Path);

        Assert.Equal(Path.Combine(directory.Path, "Windows Notify.wav"), path);
        Assert.Null(WindowsSystemSoundLocator.Resolve(SoundCue.DictationStart, directory.Path));
    }

    [Fact]
    public void ServicePlaysInteractiveStartAndSkipsHeadphoneAndDisabledCues()
    {
        var played = new List<SoundCue>();
        var route = AudioOutputRouteKind.SpeakerLike;
        var service = new SoundFeedbackService(new RecordingSoundPlayer(played), () => route);

        service.PlayDictationStart();
        service.PlayDictationInsert(DictationSessionKind.SetupTest);
        route = AudioOutputRouteKind.HeadphoneLike;
        service.PlayDictationInsert();
        service.PlayModelReady();
        service.Enabled = false;
        service.PlayModelReady();

        Assert.Equal([SoundCue.DictationStart, SoundCue.ModelReady], played);
    }

    [Fact]
    public void SoundEnabledDefaultsOnAndRoundTripsWithoutASchemaBump()
    {
        using var directory = new TestDirectory();
        var path = directory.File("settings.json");
        File.WriteAllText(path, "{\"SchemaVersion\":8,\"Hotkey\":\"F8\"}");
        var store = new SettingsStore(path, new InMemorySecretStore());

        var loaded = store.Load();
        Assert.True(loaded.SoundEnabled);
        Assert.Equal(MuesliSettings.CurrentSchemaVersion, loaded.SchemaVersion);

        store.Save(loaded with { SoundEnabled = false });
        Assert.False(store.Load().SoundEnabled);
    }

    [Fact]
    public void AppearanceSettingsExposeTheOgPlaySoundEffectsToggle()
    {
        // Active WinUI settings surface: the "Play sound effects" toggle binds to the shared
        // SoundEnabled setting, and dictation applies it to the sound feedback service.
        var xaml = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.WinUI", "Pages", "SettingsPage.xaml"));
        var viewModel = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.WinUI", "ViewModels", "SettingsPageViewModel.cs"));
        var settings = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.Core", "Services", "SettingsStore.cs"));
        var dictation = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.WinUI", "Services", "WinUiDictationContext.cs"));

        Assert.Contains("Play sound effects", xaml, StringComparison.Ordinal);
        Assert.Contains("SoundToggle", xaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.SoundEnabled", xaml, StringComparison.Ordinal);
        Assert.Contains("SoundEnabled", viewModel, StringComparison.Ordinal);
        Assert.Contains("public bool SoundEnabled", settings, StringComparison.Ordinal);
        Assert.Contains("_coordinator.SoundFeedback.Enabled = current.SoundEnabled", dictation, StringComparison.Ordinal);
        // Auxiliary (Computer Use / setup) sessions are sound-kind aware on the active shell.
        Assert.Contains("DictationSessionKind.Auxiliary", dictation, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot() => TestRepositoryLayout.Root;

    private sealed class RecordingSoundPlayer(List<SoundCue> played) : ISystemSoundPlayer
    {
        public void Play(SoundCue cue) => played.Add(cue);
    }
}

public sealed class DictationCueSynthesizerTests
{
    [Fact]
    public void StartCueIsAShortQuietWav()
    {
        var wav = DictationCueSynthesizer.Wav(SoundCue.DictationStart)!;

        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        var samples = (wav.Length - 44) / 2;
        // A tap, not an alert: well under a fifth of a second and nowhere near full scale.
        Assert.InRange(samples, 1, DictationCueSynthesizer.SampleRate / 5);
        var peak = Enumerable.Range(0, samples).Max(index => Math.Abs((int)BitConverter.ToInt16(wav, 44 + index * 2)));
        Assert.InRange(peak, short.MaxValue / 10, short.MaxValue / 2);
        // The cue ends in silence, so playback never stops on a step.
        Assert.Equal(0, BitConverter.ToInt16(wav, wav.Length - 2));
    }

    [Theory]
    [InlineData(SoundCue.DictationInsert)]
    [InlineData(SoundCue.ModelReady)]
    public void OtherCuesStayOnWindowsMediaFiles(SoundCue cue) =>
        Assert.Null(DictationCueSynthesizer.Wav(cue));
}
