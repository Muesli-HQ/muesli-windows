using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

/// <summary>
/// Settings stays usable while setup is open. Setup saves only its own edits, follows what was
/// changed meanwhile, and never finishes on a check passed with an earlier choice.
/// </summary>
public sealed class OnboardingDraftTests : IDisposable
{
    private static readonly string Model = TranscriptionModelCatalog.Models[0].Id;
    private static readonly string OtherModel = TranscriptionModelCatalog.Models[1].Id;

    private readonly TestDirectory _directory = new();
    private readonly WinUiLibraryContext _library;
    private readonly WinUiSettingsContext _settings;

    /// <summary>Every check passed with the choices below.</summary>
    private static readonly OnboardingProgress Passed = new()
    {
        Step = OnboardingSteps.Ready,
        MicrophoneVerified = true, ModelsVerified = true, HotkeyVerified = true, PipelineVerified = true,
        VerifiedMicrophone = "Desk mic", VerifiedDictationModelId = Model, VerifiedFinalModelId = Model, VerifiedHotkey = "F8"
    };

    public OnboardingDraftTests()
    {
        _library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(_directory.Path));
        _settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
        _settings.Update(settings => settings with
        {
            MicrophoneName = "Desk mic", MeetingMicrophoneName = "Desk mic",
            DictationModelId = Model, FinalMeetingModelId = Model, LiveMeetingModelId = null, Hotkey = "F8"
        });
    }

    public void Dispose()
    {
        _library.Dispose();
        _directory.Dispose();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Finishing_untouched_setup_keeps_launch_at_login_as_it_was_changed_in_settings(bool opened, bool changed)
    {
        _settings.Update(settings => settings with { StartAtLogin = opened });
        var windows = new StartupState { Enabled = opened };
        var draft = new OnboardingDraft(_settings.Load());
        await windows.SetEnabledAsync(changed);
        _settings.Update(settings => settings with { StartAtLogin = changed });
        windows.Calls = 0;

        await FinishAsync(draft, windows);

        Assert.Equal(changed, windows.Enabled);
        Assert.Equal(0, windows.Calls);
        Assert.Equal(changed, _settings.Load().StartAtLogin);
        Assert.Equal(changed, draft.Current.StartAtLogin);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Launch_at_login_set_in_setup_reaches_windows_when_setup_finishes(bool chosen)
    {
        _settings.Update(settings => settings with { StartAtLogin = !chosen });
        var windows = new StartupState { Enabled = !chosen };
        var draft = new OnboardingDraft(_settings.Load());
        draft.ChooseStartAtLogin(chosen);

        await FinishAsync(draft, windows);

        Assert.Equal((chosen, 1), (windows.Enabled, windows.Calls));
        Assert.Equal(chosen, _settings.Load().StartAtLogin);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_later_change_in_settings_wins_over_launch_at_login_set_in_setup(bool chosen)
    {
        _settings.Update(settings => settings with { StartAtLogin = !chosen });
        var windows = new StartupState { Enabled = !chosen };
        var draft = new OnboardingDraft(_settings.Load());
        draft.ChooseStartAtLogin(chosen);
        draft.Save(_settings.Update, Passed, out _);
        _settings.Update(settings => settings with { StartAtLogin = !chosen });

        await FinishAsync(draft, windows);

        Assert.Equal(!chosen, windows.Enabled);
        Assert.Equal(!chosen, _settings.Load().StartAtLogin);
    }

    [Fact]
    public void A_microphone_changed_in_settings_needs_its_own_check_and_test()
    {
        var (draft, progress, changed) = SaveAfter(settings => settings with { MicrophoneName = "Headset" });

        Assert.True(changed);
        Assert.Equal("Headset", draft.Current.MicrophoneName);
        Assert.Equal((false, false), (progress.MicrophoneVerified, progress.PipelineVerified));
        Assert.Equal((true, true), (progress.ModelsVerified, progress.HotkeyVerified));
        Assert.Equal("", progress.VerifiedMicrophone);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_model_changed_in_settings_needs_its_own_check_and_test(bool forMeetings)
    {
        var (draft, progress, changed) = SaveAfter(settings => forMeetings
            ? settings with { FinalMeetingModelId = OtherModel }
            : settings with { DictationModelId = OtherModel });

        Assert.True(changed);
        Assert.Equal(OtherModel, forMeetings ? draft.Current.FinalMeetingModelId : draft.Current.DictationModelId);
        Assert.Equal((false, false), (progress.ModelsVerified, progress.PipelineVerified));
        Assert.Equal((true, true), (progress.MicrophoneVerified, progress.HotkeyVerified));
    }

    [Fact]
    public void A_shortcut_changed_in_settings_only_needs_the_shortcut_check()
    {
        var (draft, progress, changed) = SaveAfter(settings => settings with { Hotkey = "F9" });

        Assert.True(changed);
        Assert.Equal("F9", draft.Current.Hotkey);
        Assert.False(progress.HotkeyVerified);
        Assert.Equal((true, true, true), (progress.MicrophoneVerified, progress.ModelsVerified, progress.PipelineVerified));
    }

    [Fact]
    public void An_unrelated_change_keeps_every_check_and_the_fields_as_they_are()
    {
        var (_, progress, changed) = SaveAfter(settings => settings with { Theme = "light", SoundEnabled = !settings.SoundEnabled });

        Assert.False(changed);
        Assert.Equal(Passed, progress);
        Assert.Equal("light", _settings.Load().Theme);
    }

    [Fact]
    public void An_edit_in_setup_and_a_change_in_settings_are_both_kept()
    {
        var draft = new OnboardingDraft(_settings.Load());
        _settings.Update(settings => settings with { Hotkey = "F9", ShowFloatingIndicator = false });
        draft.Current = draft.Current with { UserName = "Ada", MicrophoneName = "Headset" };

        var progress = draft.Save(_settings.Update, Passed with { MicrophoneVerified = true, VerifiedMicrophone = "Headset" }, out var changed);

        var saved = _settings.Load();
        Assert.True(changed);
        Assert.Equal(("Ada", "Headset", "F9", false), (saved.UserName, saved.MicrophoneName, saved.Hotkey, saved.ShowFloatingIndicator));
        Assert.Equal(("Ada", "Headset", "F9", false), (draft.Current.UserName, draft.Current.MicrophoneName, draft.Current.Hotkey, draft.Current.ShowFloatingIndicator));
        // The headset was picked and checked in setup; only the shortcut came from elsewhere.
        Assert.True(progress.MicrophoneVerified);
        Assert.False(progress.HotkeyVerified);
    }

    [Fact]
    public void A_check_repeated_with_the_changed_choice_counts()
    {
        var (draft, progress, _) = SaveAfter(settings => settings with { MicrophoneName = "Headset" });
        progress = progress with { MicrophoneVerified = true, PipelineVerified = true, VerifiedMicrophone = "Headset" };

        var finished = draft.Save(_settings.Update, progress, out var changed);

        Assert.False(changed);
        Assert.Equal(progress, finished);
        Assert.Equal("Headset", _settings.Load().MicrophoneName);
    }

    /// <summary>Finishing must follow Settings before it looks at the checks, and use the draft's startup choice.</summary>
    [Fact]
    public void Setup_saves_and_reconciles_before_it_checks_that_it_can_finish()
    {
        var code = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.WinUI", "ViewModels", "OnboardingViewModel.cs"));
        var start = code.IndexOf("Task FinishAsync()", StringComparison.Ordinal);
        var finish = code[start..code.IndexOf("Completed?.Invoke(this, true)", start, StringComparison.Ordinal)];

        var save = finish.IndexOf("SaveDraft();", StringComparison.Ordinal);
        Assert.InRange(save, 0, finish.IndexOf("_progress.ModelsVerified", StringComparison.Ordinal));
        Assert.Contains("_draft.ApplyStartAtLoginAsync(_startup, finished)", finish, StringComparison.Ordinal);
        Assert.DoesNotContain("SetEnabledAsync", finish, StringComparison.Ordinal);
    }

    private (OnboardingDraft Draft, OnboardingProgress Progress, bool ChangedElsewhere) SaveAfter(Func<MuesliSettings, MuesliSettings> elsewhere)
    {
        var draft = new OnboardingDraft(_settings.Load());
        _settings.Update(elsewhere);
        var progress = draft.Save(_settings.Update, Passed, out var changed);
        return (draft, progress, changed);
    }

    /// <summary>The settings half of finishing setup.</summary>
    private async Task FinishAsync(OnboardingDraft draft, IStartupRegistrationService windows)
    {
        draft.Save(_settings.Update, Passed, out _);
        var finished = _settings.Update(settings => settings with { OnboardingCompleted = true });
        await draft.ApplyStartAtLoginAsync(windows, finished);
    }

    private sealed class StartupState : IStartupRegistrationService
    {
        public bool Enabled { get; set; }
        public int Calls { get; set; }

        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) => Task.FromResult(Enabled);

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            Enabled = enabled;
            Calls++;
            return Task.CompletedTask;
        }
    }
}
