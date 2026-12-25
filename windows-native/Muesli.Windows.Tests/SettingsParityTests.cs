using System.Reflection;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Appearance;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

public sealed class SettingsParityTests
{
    private const string GeminiKey = "AIza-test-key";

    private static readonly string[] ProviderSecretKeys =
    [
        SettingsStore.OpenAISecretKey, SettingsStore.OpenRouterSecretKey, SettingsStore.CustomLlmSecretKey,
        SettingsStore.AnthropicSecretKey, SettingsStore.GeminiSecretKey
    ];

    [Fact]
    public void Saving_another_setting_keeps_every_provider_key()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        var secrets = new InMemorySecretStore();
        foreach (var key in ProviderSecretKeys) secrets.Write(key, "secret-for-" + key);
        var settings = new WinUiSettingsContext(library, secrets);
        var resolvedKeys = typeof(MuesliSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.Name.StartsWith("Resolved", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(ProviderSecretKeys.Length, resolvedKeys.Count);

        settings.Save(settings.Load() with { UserName = "Ada" });

        Assert.All(resolvedKeys, property =>
            Assert.StartsWith("secret-for-", (string)property.GetValue(settings.Load())!, StringComparison.Ordinal));
    }

    [Fact]
    public void A_gemini_key_goes_to_the_secret_store_and_never_to_the_settings_file()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        var secrets = new InMemorySecretStore();
        var settings = new WinUiSettingsContext(library, secrets);

        settings.SaveProviderKey(SettingsStore.GeminiSecretKey, $"  {GeminiKey} ");
        settings.Save(settings.Load() with { DictationProvider = DictationProviders.Gemini });

        Assert.Equal(GeminiKey, secrets.Read(SettingsStore.GeminiSecretKey));
        Assert.Equal(GeminiKey, settings.Load().ResolvedGeminiApiKey);
        Assert.DoesNotContain(GeminiKey, File.ReadAllText(library.Profile.SettingsPath), StringComparison.Ordinal);

        settings.SaveProviderKey(SettingsStore.GeminiSecretKey, "");
        Assert.Null(secrets.Read(SettingsStore.GeminiSecretKey));
        Assert.Equal("", settings.Load().ResolvedGeminiApiKey);
    }

    [Theory]
    [InlineData("ultra_dark", "ultra_dark", 3)]
    [InlineData(" Ultra_Dark ", "ultra_dark", 3)]
    [InlineData("LIGHT", "light", 1)]
    [InlineData("dark", "dark", 2)]
    [InlineData("system", "system", 0)]
    [InlineData("sepia", "system", 0)]
    [InlineData("", "dark", 2)]
    [InlineData(null, "dark", 2)]
    public void A_saved_theme_loads_as_a_theme_windows_has(string? saved, string expected, int index)
    {
        var settings = SettingsStore.NormalizeAfterDeserialization(new MuesliSettings { Theme = saved! });

        Assert.Equal(expected, settings.Theme);
        Assert.Equal(index, AppThemes.IndexOf(saved));
    }

    [Fact]
    public void Every_summary_provider_can_clean_up_dictation_and_shows_as_itself()
    {
        Assert.Equal(SummaryProviderDisclosure.AvailableIds, CleanupSources.All.Select(source => source.Id));
        Assert.Equal(CleanupSources.ThisPc, CleanupSources.All[0].Id);
        foreach (var id in SummaryProviderDisclosure.AvailableIds)
        {
            Assert.Equal(id, CleanupSources.All[CleanupSources.IndexOf(id)].Id);
            Assert.Equal(id, SettingsStore.NormalizeAfterDeserialization(new MuesliSettings { CleanupSource = id }).CleanupSource);
        }
        Assert.Equal(0, CleanupSources.IndexOf("unknown"));
        Assert.Equal(0, CleanupSources.IndexOf(null));
    }

    [Fact]
    public void Cleanup_says_plainly_when_text_leaves_the_pc()
    {
        const string localhost = "http://localhost:1234";
        const string elsewhere = "http://192.168.1.20:1234";
        foreach (var source in CleanupSources.All)
        {
            var leaves = SummaryProviderDisclosure.LeavesMachine(source.Id, localhost, localhost, localhost);
            var text = CleanupSources.Disclosure(source.Id, localhost, localhost, localhost);
            Assert.Equal(leaves, text.Contains("over the internet", StringComparison.Ordinal));
            Assert.Equal(!leaves, text.Contains("Nothing leaves your computer", StringComparison.Ordinal));
        }

        var remote = CleanupSources.Disclosure(SummaryProviderDisclosure.Ollama, elsewhere, localhost, localhost);
        Assert.Contains("not on this PC", remote, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_that_is_not_a_preset_stays_visible_and_selected()
    {
        var presets = SummaryModelPreset.GeminiModels;

        Assert.Same(presets, ModelMenu.WithSaved(presets, ""));
        Assert.Same(presets, ModelMenu.WithSaved(presets, presets[1].Id.ToUpperInvariant()));
        Assert.Equal(presets[0].Id, ModelMenu.SelectedId(presets, " "));
        Assert.Equal(new SummaryModelPreset("gemini-next", "Custom: gemini-next"), ModelMenu.WithSaved(presets, " gemini-next ")[^1]);
        Assert.Equal("gemini-next", ModelMenu.SelectedId(presets, "gemini-next"));
        Assert.Equal("gemini-next", ModelMenu.CustomText(presets, "gemini-next"));
        Assert.Equal("", ModelMenu.CustomText(presets, presets[2].Id));
    }

    [Fact]
    public void Clearing_the_custom_model_returns_to_the_default_but_never_drops_a_chosen_preset()
    {
        var presets = SummaryModelPreset.GeminiModels;

        Assert.Equal("gemini-next", ModelMenu.AfterCustomEdit(presets, presets[2].Id, " gemini-next "));
        Assert.Equal("", ModelMenu.AfterCustomEdit(presets, "gemini-next", ""));
        Assert.Equal(presets[2].Id, ModelMenu.AfterCustomEdit(presets, presets[2].Id, ""));
        Assert.Equal(presets[1].Id, ModelMenu.AfterCustomEdit(presets, "gemini-next", presets[1].Id));
    }

    [Fact]
    public void Dismissed_app_suggestions_survive_a_restart_once_each()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "settings.json");
        var store = new SettingsStore(path, new InMemorySecretStore());

        var dismissed = DictationFormattingDismissals.Add(store.Load().DismissedFormattingSuggestions, "slack");
        dismissed = DictationFormattingDismissals.Add(dismissed, "Slack");
        dismissed = DictationFormattingDismissals.Add(dismissed, " ");
        store.Save(store.Load() with { DismissedFormattingSuggestions = dismissed });

        var loaded = new SettingsStore(path, new InMemorySecretStore()).Load().DismissedFormattingSuggestions;
        Assert.Equal(["slack"], loaded);
        Assert.True(DictationFormattingDismissals.Contains(loaded, "SLACK"));
    }

    [Fact]
    public void Settings_that_already_worked_have_a_control()
    {
        var page = Source("Pages", "SettingsPage.xaml");
        var providers = Source("Pages", "SummaryProviderRows.xaml");
        var viewModel = Source("ViewModels", "SettingsPageViewModel.cs");

        Assert.Contains("ViewModel.UseVocabularyInMeetings", page, StringComparison.Ordinal);
        Assert.Contains("ViewModel.RetainLongDictationAudio", page, StringComparison.Ordinal);
        Assert.Contains("ViewModel.DictationAudioThresholdMinutes", page, StringComparison.Ordinal);
        Assert.Contains("ViewModel.GeminiDictationModel.", page, StringComparison.Ordinal);
        Assert.Contains("ViewModel.GeminiModel.", providers, StringComparison.Ordinal);
        Assert.Contains("ViewModel.GeminiApiKey", providers, StringComparison.Ordinal);
        Assert.Contains("DictationProviders.All", viewModel, StringComparison.Ordinal);
        Assert.Contains("SettingsStore.GeminiSecretKey", viewModel, StringComparison.Ordinal);
    }

    [Fact]
    public void Computer_use_is_not_offered_on_the_shortcuts_page()
    {
        var page = Source("Pages", "ShortcutsPage.xaml");

        Assert.Contains("Visibility=\"Collapsed\" AutomationProperties.Name=\"Computer Use Command shortcut\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_test_button_on_settings_opens_the_microphone()
    {
        var page = Source("Pages", "SettingsPage.xaml.cs");
        var viewModel = Source("ViewModels", "SettingsPageViewModel.cs");
        var test = viewModel[viewModel.IndexOf("private async Task TestMicrophoneAsync()", StringComparison.Ordinal)..];
        test = test[..test.IndexOf("[RelayCommand]", StringComparison.Ordinal)];

        Assert.Contains("ProbeAsync", test, StringComparison.Ordinal);
        Assert.Equal(2, viewModel.Split("ProbeAsync(").Length);
        Assert.Equal(2, page.Split("TestMicrophoneCommand").Length);
        Assert.Contains("void TestMicrophone_Click(object sender, RoutedEventArgs e) => ViewModel.TestMicrophoneCommand", page, StringComparison.Ordinal);
    }

    [Fact]
    public void A_disabled_shortcut_switch_says_why_and_how_to_turn_it_on()
    {
        var page = Source("Pages", "ShortcutsPage.xaml");
        var viewModel = Source("ViewModels", "ShortcutsPageViewModel.cs");

        Assert.Contains("Push to Talk is turned off. Turn on the switch above to use these settings.", page, StringComparison.Ordinal);
        Assert.Contains("Turn on Dictation above to use Hands-Free Mode.", viewModel, StringComparison.Ordinal);
        Assert.Contains("set Recording mode to Hold to talk.", viewModel, StringComparison.Ordinal);
        Assert.Contains("QuillOpenModelsButton", page, StringComparison.Ordinal);
        Assert.Contains("QuillSignInButton", page, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dismissed_app_is_not_suggested_again()
    {
        string[] dismissed = ["Slack"];
        (string AppId, string AppName)[] recent = [("slack", "Slack"), ("code", "Visual Studio Code"), ("slack", "Slack")];

        var suggestions = DictationFormattingSuggestion.Ranked(
            recent.Where(app => !DictationFormattingDismissals.Contains(dismissed, app.AppId)), []);

        Assert.Equal("code", Assert.Single(suggestions).AppId);
        Assert.Contains("DictationFormattingDismissals.Contains(settings.DismissedFormattingSuggestions, app.AppId)",
            Source("Pages", "AppFormattingSection.xaml.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_calls_the_typeahead_feature_autotype_and_the_word_list_vocabulary()
    {
        var page = Source("Pages", "SettingsPage.xaml");
        var typeahead = Source("Pages", "SettingsPage.Cotypist.cs");

        Assert.Contains("Text=\"AUTOTYPE\"", page, StringComparison.Ordinal);
        Assert.Contains("Text=\"Vocabulary suggestions\"", page, StringComparison.Ordinal);
        Assert.DoesNotMatch("(Text|Name|ToolTip|Content|Header|PlaceholderText)=\"[^\"{]*\\b(Cotypist|COTYPIST|Dictionary)\\b", page);
        Assert.DoesNotMatch("\"[^\"\\r\\n]* Cotypist [^\"\\r\\n]*\"", typeahead);
    }

    [Fact]
    public void The_chatgpt_sign_in_does_not_change_the_summary_provider()
    {
        var viewModel = Source("ViewModels", "SettingsPageViewModel.cs");
        var signIn = viewModel[viewModel.IndexOf("Task SignInChatGptAsync(", StringComparison.Ordinal)..];
        signIn = signIn[..signIn.IndexOf("[RelayCommand]", StringComparison.Ordinal)];

        Assert.DoesNotContain("SelectedSummaryProvider =", signIn, StringComparison.Ordinal);
    }

    [Fact]
    public void Clearing_dictations_waits_for_running_work_and_reports_recordings_left_behind()
    {
        var viewModel = Source("ViewModels", "SettingsPageViewModel.cs");
        var clear = viewModel[viewModel.IndexOf("Task ClearDictationsAsync(", StringComparison.Ordinal)..];
        clear = clear[..clear.IndexOf("[RelayCommand]", StringComparison.Ordinal)];
        var asks = clear.IndexOf("ConfirmDestructiveAsync", StringComparison.Ordinal);

        Assert.All(
            new[] { "IsRecording", "IsBusy", "IsTranscribing", "Recovery.RetryingId", "RetranscribingId" },
            work => Assert.InRange(clear.IndexOf("_dictation." + work, StringComparison.Ordinal), 0, asks));
        Assert.Contains("ClearDictations(out recordingsRemain)", clear, StringComparison.Ordinal);
        Assert.Contains("if (recordingsRemain)", clear, StringComparison.Ordinal);
    }

    [Fact]
    public void Clearing_meetings_waits_for_running_work_before_and_after_asking()
    {
        var viewModel = Source("ViewModels", "SettingsPageViewModel.cs");
        var clear = viewModel[viewModel.IndexOf("Task ClearMeetingsAsync(", StringComparison.Ordinal)..];
        var work = clear[clear.IndexOf("Task<bool> CanClearMeetingsAsync(", StringComparison.Ordinal)..];
        clear = clear[..clear.IndexOf("ClearMeetings()", StringComparison.Ordinal)];

        Assert.Equal(3, clear.Split("CanClearMeetingsAsync(").Length);
        Assert.All(
            new[] { "IsRecording", "IsPaused", "IsStarting", "IsBusy", "HasNotesInProgress", "Shared.IsRunning" },
            state => Assert.Contains(state, work, StringComparison.Ordinal));
    }

    private static string Source(string folder, string file) => File.ReadAllText(TestRepositoryLayout.Combine(
        "windows-native", "Muesli.Windows.WinUI", folder, file));
}
