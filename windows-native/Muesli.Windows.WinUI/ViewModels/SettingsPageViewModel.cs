using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Appearance;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Services;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed record SettingsPermissionItem(
    string Name,
    string Status,
    bool Granted,
    string Help,
    bool CanOpenSystemSettings,
    bool IsLast)
{
    public bool IsMissing => !Granted && CanOpenSystemSettings;
    public bool ShowGrantAction => IsMissing;
    public bool ShowGrantedLabel => Granted;
    public bool ShowUnavailableLabel => !Granted && !IsMissing;
    public string DisplayStatus => Granted ? "Granted" : Status;
    public string GrantActionName => $"Grant {Name} access in Windows Settings";
}

public partial class SettingsPageViewModel : ObservableObject, IDisposable
{
    private readonly WinUiSettingsContext _settingsContext;
    private readonly WinUiLibraryContext _library;
    private readonly IStartupRegistrationService _startup;
    private readonly IAppDialogService _dialogs;
    private readonly WinUiComputerUseContext _computerUse;
    private readonly WinUiDictationContext _dictation;
    private readonly Action<bool> _applyDetection;
    private readonly WindowsMicrophoneAccessService _microphone = new();
    private readonly AppCapability _microphoneCapability = AppCapability.Create("microphone");

    public SettingsPageViewModel(
        WinUiSettingsContext settingsContext,
        WinUiLibraryContext library,
        IStartupRegistrationService startup,
        IAppDialogService dialogs,
        WinUiComputerUseContext computerUse,
        WinUiDictationContext dictation,
        Action<bool> applyDetection)
    {
        _settingsContext = settingsContext;
        _library = library;
        _startup = startup;
        _dialogs = dialogs;
        _computerUse = computerUse;
        _dictation = dictation;
        _applyDetection = applyDetection;
        _computerUse.Changed += OnComputerUseChanged;
        _computerUse.ChatGpt.Changed += OnChatGptSignInChanged;
        _settingsContext.Changed += OnSettingsChanged;
        _microphoneCapability.AccessChanged += OnMicrophoneAccessChanged;
        foreach (var menu in ModelMenus)
        {
            menu.PropertyChanged += (_, e) => OnModelMenuChanged(menu, e.PropertyName);
        }
    }

    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

    /// <summary>
    /// Dragging the pill saves a Custom position while this page may be open; the picker follows it.
    /// Showing the saved value writes nothing, because autosave skips a record that did not change.
    /// </summary>
    private void OnSettingsChanged(object? sender, MuesliSettings settings)
    {
        void Follow()
        {
            var choices = FloatingIndicatorLayout.PositionChoices(settings);
            if (!choices.SequenceEqual(IndicatorPositionChoices)) IndicatorPositionChoices = choices;
            var choice = FloatingIndicatorLayout.PositionChoice(settings);
            if (choice != IndicatorPosition) IndicatorPosition = choice;
            Untracked(() => ThemeIndex = AppThemes.IndexOf(settings.Theme));
        }

        if (_uiQueue is null || _uiQueue.HasThreadAccess) Follow();
        else _uiQueue.TryEnqueue(Follow);
    }

    private void OnComputerUseChanged(object? sender, EventArgs args)
    {
        ComputerUseSignedIn = _computerUse.ChatGpt.IsSignedIn;
    }

    private void OnChatGptSignInChanged(object? sender, EventArgs args) => _uiQueue?.TryEnqueue(() =>
    {
        ComputerUseSignedIn = _computerUse.ChatGpt.IsSignedIn;
        if (!IsChatGptSigningIn) RefreshChatGptAccount();
    });

    public void Dispose()
    {
        _computerUse.Changed -= OnComputerUseChanged;
        _computerUse.ChatGpt.Changed -= OnChatGptSignInChanged;
        _settingsContext.Changed -= OnSettingsChanged;
        _microphoneCapability.AccessChanged -= OnMicrophoneAccessChanged;
        // Its local callback listener would otherwise outlive the page, and a late approval would
        // save a key from a view model that is gone.
        try { _openRouterSignIn?.Cancel(); }
        catch (ObjectDisposedException) { }
        _debounce?.Cancel();
        FlushPendingEdits();
    }

    [ObservableProperty] public partial int SectionIndex { get; set; }
    [ObservableProperty] public partial string UserName { get; set; } = "";
    [ObservableProperty] public partial bool OpenDashboardOnLaunch { get; set; }
    [ObservableProperty] public partial bool StartAtLogin { get; set; }
    [NotifyPropertyChangedFor(nameof(IsStartupUnavailable))]
    [ObservableProperty] public partial bool IsStartupAvailable { get; private set; } = true;
    [ObservableProperty] public partial string StartupAvailabilityNotice { get; private set; } = "";
    [ObservableProperty] public partial bool AutoMeetingDetectionEnabled { get; set; }
    [ObservableProperty] public partial bool DiarizeMicrophoneAudio { get; set; }
    [ObservableProperty] public partial bool MeetingAutoStopEnabled { get; set; }
    [NotifyPropertyChangedFor(nameof(ShowRecordingFormat))]
    [ObservableProperty] public partial SettingsChoice? SelectedMeetingRecordingSavePolicy { get; set; }
    public bool ShowRecordingFormat => SelectedMeetingRecordingSavePolicy?.Id is not (null or MeetingRecordingSavePolicies.Never);

    /// <summary>macOS "Save meeting recordings" choices, in macOS order.</summary>
    public IReadOnlyList<SettingsChoice> MeetingRecordingSavePolicyChoices { get; } =
    [
        new(MeetingRecordingSavePolicies.Never, "Never"),
        new(MeetingRecordingSavePolicies.Prompt, "Ask every time"),
        new(MeetingRecordingSavePolicies.Always, "Always")
    ];
    [ObservableProperty] public partial bool AutoExportMarkdownEnabled { get; set; }
    [ObservableProperty] public partial string AutoExportMarkdownDirectory { get; set; } = "";
    [ObservableProperty] public partial SettingsChoice? SelectedAutoExportContent { get; set; }
    [ObservableProperty] public partial SettingsChoice? SelectedAutoExportFileFormat { get; set; }
    [ObservableProperty] public partial bool PostMeetingHookEnabled { get; set; }
    [ObservableProperty] public partial string PostMeetingHookExecutablePath { get; set; } = "";
    [ObservableProperty] public partial int PostMeetingHookTimeoutSeconds { get; set; } = 30;
    [ObservableProperty] public partial string MeetingSummaryTemplate { get; set; } = "Standard Meeting Notes";
    [ObservableProperty] public partial IReadOnlyList<string> MeetingTemplates { get; private set; } = [];
    [ObservableProperty] public partial bool RemoveFillerWords { get; set; }
    [ObservableProperty] public partial bool EnableDictionaryCorrectionPrompts { get; set; }
    [ObservableProperty] public partial int PasteShortcutIndex { get; set; }
    [NotifyPropertyChangedFor(nameof(ShowCleanupPreset), nameof(ShowDownloadCleanupModel), nameof(AppContextHelp))]
    [ObservableProperty] public partial bool EnableLocalCleanup { get; set; }
    [NotifyPropertyChangedFor(nameof(CleanupSourceHelp), nameof(CleanupSourceId), nameof(ShowCleanupPreset), nameof(ShowDownloadCleanupModel), nameof(AppContextHelp))]
    [ObservableProperty] public partial int CleanupSourceIndex { get; set; }
    [NotifyPropertyChangedFor(nameof(CleanupPresetPreview))]
    [ObservableProperty] public partial int CleanupPresetIndex { get; set; }
    private IReadOnlyList<CleanupPromptPreset> _cleanupPresets = CleanupPrompts.BuiltIns;
    public IReadOnlyList<string> CleanupPresetNames => _cleanupPresets.Select(preset => preset.Name).ToList();
    public string CleanupPresetPreview => _cleanupPresets[Math.Clamp(CleanupPresetIndex, 0, _cleanupPresets.Count - 1)].Prompt;
    /// <summary>Presets shape the prompt sent to a cloud source; the local model keeps its own.</summary>
    public bool ShowCleanupPreset => EnableLocalCleanup && CleanupSourceIndex > 0;
    [NotifyPropertyChangedFor(nameof(OcrContextHelp), nameof(AppContextHelp))]
    [ObservableProperty] public partial bool EnableAppContext { get; set; }
    [ObservableProperty] public partial bool EnableDictationOcrContext { get; set; }
    public string AppContextHelp => EnableLocalCleanup && CleanupSourceId != CleanupSources.ThisPc
        ? "Sends the focused app's name and nearby text with each dictation to your cleanup source, so names and terms come out right."
        : "Adds nearby app text to cloud cleanup. It does nothing until AI transcript cleanup is on with a source other than This PC.";
    /// <summary>macOS dictationOCRContextDescription.</summary>
    public string OcrContextHelp => EnableAppContext
        ? "Also reads the text visible in the window you're dictating into and sends it with the app context."
        : "Turn on App context first.";
    public IReadOnlyList<string> CleanupSourceNames { get; } = CleanupSources.All.Select(source => source.Label).ToList();
    public string CleanupSourceId => CleanupSources.All[Math.Clamp(CleanupSourceIndex, 0, CleanupSources.All.Count - 1)].Id;

    /// <summary>Says where the dictation goes, so a cloud choice is never a surprise.</summary>
    public string CleanupSourceHelp => CleanupSourceId == CleanupSources.ThisPc && !NativeTextCleanupService.IsModelCached
        ? "No cleanup model is downloaded, so transcripts are not polished yet. Download one in Models."
        : CleanupSources.Disclosure(CleanupSourceId, OllamaEndpoint, LmStudioEndpoint, CustomLlmEndpoint);
    public bool ShowDownloadCleanupModel => EnableLocalCleanup && CleanupSourceId == CleanupSources.ThisPc && !NativeTextCleanupService.IsModelCached;
    [ObservableProperty] public partial bool PauseMediaDuringDictation { get; set; }
    [ObservableProperty] public partial bool MuteSystemAudioDuringDictation { get; set; }
    [ObservableProperty] public partial bool ShowHotkeyOnFloatingIndicator { get; set; }

    /// <summary>What the shortcut does: 0 pastes into the app in front, 1 saves a voice note.</summary>
    [ObservableProperty] public partial int DictationOutputModeIndex { get; set; }

    [ObservableProperty] public partial bool RetainLongDictationAudio { get; set; }
    [ObservableProperty] public partial int DictationAudioThresholdMinutes { get; set; } = 1;
    [ObservableProperty] public partial bool UseVocabularyInMeetings { get; set; }
    [ObservableProperty] public partial bool ComputerUseEnabled { get; set; }
    [ObservableProperty] public partial bool ShareUsageAnalytics { get; set; }
    [ObservableProperty] public partial bool ShowFloatingIndicator { get; set; }
    [ObservableProperty] public partial bool SoundEnabled { get; set; }
    [ObservableProperty] public partial bool ShowLiveWaveformOnHover { get; set; }
    [NotifyPropertyChangedFor(nameof(IsUltraDark))]
    [ObservableProperty] public partial int ThemeIndex { get; set; }
    public bool IsUltraDark => ThemeIndex == AppThemes.IndexOf(AppThemes.UltraDark);
    [NotifyPropertyChangedFor(nameof(QuillSourceHelp))]
    [ObservableProperty] public partial int QuillBackendIndex { get; set; }
    public string QuillSourceHelp => QuillBackendIndex == 1
        ? "Your selected text and spoken instruction are sent to OpenAI under your ChatGPT account."
        : "Writes on this PC with the same model as AI transcript cleanup.";
    [ObservableProperty] public partial int RecordingColorIndex { get; set; }
    [ObservableProperty] public partial int IndicatorStyleIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> IndicatorPositionChoices { get; private set; } = FloatingIndicatorLayout.PositionPresets;
    [ObservableProperty] public partial string IndicatorPosition { get; set; } = "Middle Right";
    [ObservableProperty] public partial int RecordingFormatIndex { get; set; }
    [ObservableProperty] public partial int MeetingSummaryRetryCount { get; set; } = MeetingSummaryRetryPolicy.DefaultRetryCount;
    /// <summary>macOS summary_output_limit: 0 is "No added limit", then the presets plus any saved custom value.</summary>
    [ObservableProperty] public partial int SummaryOutputLimitIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> SummaryOutputLimits { get; private set; } = [];
    private int[] _summaryOutputLimitValues = [0];

    /// <summary>Index into <see cref="ComputerUseConfiguration.PlannerModels"/>.</summary>
    [ObservableProperty] public partial int ComputerUseModelIndex { get; set; }
    public IReadOnlyList<string> ComputerUseModels { get; } = ComputerUseConfiguration.PlannerModels.Select(model => model.Label).ToList();
    /// <summary>The thinking efforts the selected model supports, as labels.</summary>
    [ObservableProperty] public partial IReadOnlyList<string> ComputerUseEfforts { get; private set; } = [];
    [ObservableProperty] public partial int ComputerUseEffortIndex { get; set; }
    [ObservableProperty] public partial int ComputerUseTimeoutSeconds { get; set; } = 120;
    private string _computerUseEffort = "";
    [NotifyPropertyChangedFor(nameof(ComputerUseSignInLabel))]
    [ObservableProperty] public partial bool ComputerUseSignedIn { get; private set; }
    public string ComputerUseSignInLabel => ComputerUseSignedIn ? "Sign out of ChatGPT" : "Sign in with ChatGPT";

    /// <summary>
    /// The recording pill's accent presets, in macOS order. "1e1e2e" is the shared stored value for
    /// the default accent; a hex outside this list (index -1) is preserved on save.
    /// </summary>
    public static readonly (string Hex, string Name)[] RecordingColors =
    [
        ("1e1e2e", "Default"), ("2563eb", "Blue"), ("ef4444", "Red"), ("f59e0b", "Amber"),
        ("10b981", "Green"), ("8b5cf6", "Purple"), ("ec4899", "Pink")
    ];
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<SettingsPermissionItem> Permissions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<string> Microphones { get; private set; } = [];
    [ObservableProperty] public partial string? SelectedMicrophone { get; set; }
    [ObservableProperty] public partial string? SelectedMeetingMicrophone { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> DictationModels { get; private set; } = [];
    [NotifyPropertyChangedFor(nameof(ShowBufferedLiveDictation))]
    [ObservableProperty] public partial string SelectedDictationModel { get; set; } = "";
    [ObservableProperty] public partial bool EnableBufferedLiveDictation { get; set; }
    /// <summary>macOS shows the toggle only for a local backend that supports buffered live transcription.</summary>
    public bool ShowBufferedLiveDictation => !IsDictationHosted && TranscriptionModelCatalog.Models.FirstOrDefault(model =>
        model.DisplayName == SelectedDictationModel) is { } model && BufferedLiveDictationSupport.Supports(model.Kind);
    [ObservableProperty] public partial IReadOnlyList<string> MeetingModels { get; private set; } = [];
    [ObservableProperty] public partial string SelectedMeetingModel { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<string> LiveModels { get; private set; } = [];
    [ObservableProperty] public partial string SelectedLiveModel { get; set; } = "Off";
    [NotifyPropertyChangedFor(nameof(SummaryProviderId))]
    [NotifyPropertyChangedFor(nameof(SummaryDisclosure))]
    [NotifyPropertyChangedFor(nameof(ShowSummaryOutputLimit))]
    [ObservableProperty] public partial SummaryProviderInfo? SelectedSummaryProvider { get; set; } = SummaryProviderDisclosure.For("local");
    [NotifyPropertyChangedFor(nameof(SummaryDisclosure))]
    [ObservableProperty] public partial string OllamaEndpoint { get; set; } = "http://localhost:11434";
    [ObservableProperty] public partial string OllamaModel { get; set; } = "llama3.1:8b";
    [NotifyPropertyChangedFor(nameof(SummaryDisclosure))]
    [ObservableProperty] public partial string LmStudioEndpoint { get; set; } = "http://localhost:1234";
    [ObservableProperty] public partial string LmStudioModel { get; set; } = "";
    [NotifyPropertyChangedFor(nameof(SummaryDisclosure))]
    [ObservableProperty] public partial string CustomLlmEndpoint { get; set; } = "http://localhost:8080/v1/chat/completions";
    [ObservableProperty] public partial string CustomLlmModel { get; set; } = "";
    [ObservableProperty] public partial string CustomLlmApiKey { get; set; } = "";
    [ObservableProperty] public partial string OpenRouterModel { get; set; } = "";
    [ObservableProperty] public partial string OpenAIApiKey { get; set; } = "";
    [ObservableProperty] public partial string GeminiApiKey { get; set; } = "";
    [ObservableProperty] public partial string OpenRouterApiKey { get; set; } = "";

    /// <summary>True while the startup toggle is disabled, so the reason can be shown beside it.</summary>
    public bool IsStartupUnavailable => !IsStartupAvailable;

    public IReadOnlyList<SummaryProviderInfo> SummaryProviders { get; } = SummaryProviderDisclosure.Available;

    /// <summary>API backends only: ChatGPT manages its own output limit and local notes have none.</summary>
    public bool ShowSummaryOutputLimit => SelectedSummaryProvider?.Id is { } id &&
        id != SummaryProviderDisclosure.ChatGpt && MeetingSummaryService.IsHostedProvider(id);
    public string SummaryProviderId => SelectedSummaryProvider?.Id ?? SummaryProviderDisclosure.Local;
    [ObservableProperty] public partial bool ShowSummaryThinking { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> SummaryEfforts { get; private set; } = [];
    [ObservableProperty] public partial int SummaryEffortIndex { get; set; } = -1;
    private IReadOnlyList<string> _summaryEffortIds = [];
    public string SummaryDisclosure =>
        SummaryProviderDisclosure.DisclosureFor(
            SelectedSummaryProvider?.Id,
            OllamaEndpoint,
            LmStudioEndpoint,
            CustomLlmEndpoint);
    public bool ShowGeneral => SectionIndex == 0;
    public bool ShowDictation => SectionIndex == 1;
    public bool ShowComputerUse => SectionIndex == 2;
    public bool ShowMeetings => SectionIndex == 3;
    public bool ShowAppearance => SectionIndex == 4;
    public bool ShowExperimental => SectionIndex == 5;

    /// <summary>
    /// P5-11. Says what the field is for and whether it is currently usable, instead of leaving a
    /// blank box. An empty directory makes the exporter fail with "Select a rooted auto-export
    /// directory." (Muesli.Windows.Platform/Services/PostMeetingAutomationService.cs:423-424).
    /// </summary>
    /// <summary>macOS <c>MeetingExportContent</c>, with the ids Windows already stores.</summary>
    public IReadOnlyList<SettingsChoice> AutoExportContentChoices { get; } =
    [
        new("notes", "Notes"),
        new("transcript", "Transcript"),
        new("full-meeting", "Full Meeting")
    ];

    /// <summary>macOS <c>MeetingAutoExportFileFormat</c>.</summary>
    public IReadOnlyList<SettingsChoice> AutoExportFileFormatChoices { get; } =
    [
        new(AutoExportFileFormats.Markdown, "Markdown"),
        new(AutoExportFileFormats.Pdf, "PDF"),
        new(AutoExportFileFormats.MarkdownAndPdf, "Markdown and PDF")
    ];

    public string AutoExportFolderHelp =>
        string.IsNullOrWhiteSpace(AutoExportMarkdownDirectory)
            ? "Nothing is exported until you choose a folder on this PC."
            : "A copy of each completed meeting is written here.";

    public void ReportFolderPickerFailure(string message) =>
        ShowStatus($"The folder could not be chosen: {message}", isError: true);

    // ---- Saving -----------------------------------------------------------------------------
    // As on macOS, there is no Save button: each control writes its own setting when it changes.
    // Toggles, pickers and number boxes save at once. Text saves after a short pause in typing and
    // when the field loses focus, so a half-typed value is not written on every keystroke. Every
    // write starts from the settings context's current snapshot and changes one field, so a
    // setting saved elsewhere (the Shortcuts or Models page) is never overwritten from here.

    /// <summary>How long a text field waits after the last keystroke before it is saved.</summary>
    private static readonly TimeSpan TextSaveDelay = TimeSpan.FromMilliseconds(600);

    private readonly HashSet<string> _pendingText = [];
    private CancellationTokenSource? _debounce;
    private bool _tracking;

    /// <summary>macOS mutedMeetingDetectionAppsControl: one checkbox per meeting app.</summary>
    public IReadOnlyList<MutedDetectionAppOption> MutedDetectionApps => _mutedDetectionApps ??= CreateMutedDetectionApps();
    private IReadOnlyList<MutedDetectionAppOption>? _mutedDetectionApps;

    /// <summary>The muted app ids as one value, so autosave treats the checkboxes as one setting.</summary>
    public IReadOnlyList<string> MutedMeetingDetectionApps =>
        MutedDetectionApps.Where(app => app.IsMuted).Select(app => app.Id).ToList();

    private IReadOnlyList<MutedDetectionAppOption> CreateMutedDetectionApps()
    {
        var options = MeetingDetectionApps.All.Select(app => new MutedDetectionAppOption(app.Id, app.Name)).ToList();
        foreach (var option in options)
        {
            option.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MutedDetectionAppOption.IsMuted)) OnPropertyChanged(nameof(MutedMeetingDetectionApps));
            };
        }
        return options;
    }
    private bool _fillingAnalyticsChoice;
    private string? _errorField;

    /// <summary>Starts saving edits. Called once the initial load has filled every field.</summary>
    public void BeginTracking() => _tracking = true;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_tracking)
        {
            // Edits made before the page has finished loading are normally ignored. The analytics
            // choice is the exception: a switch that reads Off must mean nothing is being sent.
            if (e.PropertyName == nameof(ShareUsageAnalytics) && !_fillingAnalyticsChoice)
            {
                CommitChoice(nameof(ShareUsageAnalytics));
            }
            return;
        }
        if (e.PropertyName is not { } name) return;
        if (TextFields.ContainsKey(name))
        {
            _pendingText.Add(name);
            ScheduleFlush();
        }
        else if (name == nameof(StartAtLogin))
        {
            _ = ApplyStartAtLoginAsync(StartAtLogin);
        }
        else
        {
            CommitChoice(name);
        }
    }

    /// <summary>
    /// Saves text that is still waiting out its typing pause. Called when a field loses focus
    /// (<paramref name="syncText"/> then shows the value as it was stored, e.g. trimmed) and when
    /// the page is left.
    /// </summary>
    public void FlushPendingEdits(bool syncText = false)
    {
        _debounce?.Cancel();
        if (_pendingText.Count == 0) return;
        var names = _pendingText.ToArray();
        _pendingText.Clear();
        foreach (var name in names)
        {
            CommitText(name, syncText);
        }
    }

    private async void ScheduleFlush()
    {
        _debounce?.Cancel();
        var debounce = _debounce = new CancellationTokenSource();
        try
        {
            await Task.Delay(TextSaveDelay, debounce.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        FlushPendingEdits();
    }

    private sealed record TextField(
        string Label,
        Func<SettingsPageViewModel, string> Get,
        Action<SettingsPageViewModel, string> Set,
        Func<MuesliSettings, string> Read,
        Func<MuesliSettings, string, MuesliSettings> Write,
        Func<string, string?>? Validate = null,
        string? SecretKey = null);

    /// <summary>
    /// Every free-text setting. Provider keys carry a <c>SecretKey</c>: they go to Windows
    /// Credential Manager one at a time and never into the settings file.
    /// </summary>
    private static readonly Dictionary<string, TextField> TextFields = new()
    {
        [nameof(UserName)] = new("Your name",
            vm => vm.UserName, (vm, value) => vm.UserName = value,
            settings => settings.UserName, (settings, value) => settings with { UserName = value }),
        [nameof(AutoExportMarkdownDirectory)] = new("Destination folder",
            vm => vm.AutoExportMarkdownDirectory, (vm, value) => vm.AutoExportMarkdownDirectory = value,
            settings => settings.AutoExportMarkdownDirectory,
            (settings, value) => settings with { AutoExportMarkdownDirectory = value },
            SettingsFieldValidation.ExportDirectory),
        [nameof(PostMeetingHookExecutablePath)] = new("Hook script",
            vm => vm.PostMeetingHookExecutablePath, (vm, value) => vm.PostMeetingHookExecutablePath = value,
            settings => settings.PostMeetingHookExecutablePath,
            (settings, value) => settings with { PostMeetingHookExecutablePath = value },
            SettingsFieldValidation.HookExecutable),
        [nameof(OllamaEndpoint)] = new("Ollama server",
            vm => vm.OllamaEndpoint, (vm, value) => vm.OllamaEndpoint = value,
            settings => settings.OllamaEndpoint, (settings, value) => settings with { OllamaEndpoint = value },
            SettingsFieldValidation.HttpEndpoint),
        [nameof(OllamaModel)] = new("Ollama model",
            vm => vm.OllamaModel, (vm, value) => vm.OllamaModel = value,
            settings => settings.OllamaModel, (settings, value) => settings with { OllamaModel = value }),
        [nameof(LmStudioEndpoint)] = new("LM Studio server",
            vm => vm.LmStudioEndpoint, (vm, value) => vm.LmStudioEndpoint = value,
            settings => settings.LmStudioEndpoint, (settings, value) => settings with { LmStudioEndpoint = value },
            SettingsFieldValidation.HttpEndpoint),
        [nameof(LmStudioModel)] = new("LM Studio model",
            vm => vm.LmStudioModel, (vm, value) => vm.LmStudioModel = value,
            settings => settings.LmStudioModel, (settings, value) => settings with { LmStudioModel = value }),
        [nameof(CustomLlmEndpoint)] = new("Custom endpoint",
            vm => vm.CustomLlmEndpoint, (vm, value) => vm.CustomLlmEndpoint = value,
            settings => settings.CustomLlmEndpoint, (settings, value) => settings with { CustomLlmEndpoint = value },
            SettingsFieldValidation.HttpEndpoint),
        [nameof(CustomLlmModel)] = new("Custom model",
            vm => vm.CustomLlmModel, (vm, value) => vm.CustomLlmModel = value,
            settings => settings.CustomLlmModel, (settings, value) => settings with { CustomLlmModel = value }),
        [nameof(ClaudeCodeExecutablePath)] = new("Claude Code path",
            vm => vm.ClaudeCodeExecutablePath, (vm, value) => vm.ClaudeCodeExecutablePath = value,
            settings => settings.ClaudeCodeExecutablePath, (settings, value) => settings with { ClaudeCodeExecutablePath = value }),
        [nameof(OpenRouterModel)] = new("OpenRouter model",
            vm => vm.OpenRouterModel, (vm, value) => vm.OpenRouterModel = value,
            settings => settings.OpenRouterModel, (settings, value) => settings with { OpenRouterModel = value }),
        [nameof(OpenAIApiKey)] = new("OpenAI API key",
            vm => vm.OpenAIApiKey, (vm, value) => vm.OpenAIApiKey = value,
            settings => settings.ResolvedOpenAIApiKey, (settings, _) => settings,
            SecretKey: SettingsStore.OpenAISecretKey),
        [nameof(OpenRouterApiKey)] = new("OpenRouter API key",
            vm => vm.OpenRouterApiKey, (vm, value) => vm.OpenRouterApiKey = value,
            settings => settings.ResolvedOpenRouterApiKey, (settings, _) => settings,
            SecretKey: SettingsStore.OpenRouterSecretKey),
        [nameof(AnthropicApiKey)] = new("Anthropic API key",
            vm => vm.AnthropicApiKey, (vm, value) => vm.AnthropicApiKey = value,
            settings => settings.ResolvedAnthropicApiKey, (settings, _) => settings,
            SecretKey: SettingsStore.AnthropicSecretKey),
        [nameof(GeminiApiKey)] = new("Gemini API key",
            vm => vm.GeminiApiKey, (vm, value) => vm.GeminiApiKey = value,
            settings => settings.ResolvedGeminiApiKey, (settings, _) => settings,
            SecretKey: SettingsStore.GeminiSecretKey),
        [nameof(OpenRouterDictationModel)] = new("OpenRouter dictation model",
            vm => vm.OpenRouterDictationModel, (vm, value) => vm.OpenRouterDictationModel = value,
            settings => settings.OpenRouterDictationModel,
            (settings, value) => settings with { OpenRouterDictationModel = value }),
        [nameof(CustomLlmApiKey)] = new("Custom API key",
            vm => vm.CustomLlmApiKey, (vm, value) => vm.CustomLlmApiKey = value,
            settings => settings.ResolvedCustomLlmApiKey, (settings, _) => settings,
            SecretKey: SettingsStore.CustomLlmSecretKey),
    };

    private void CommitText(string name, bool syncText)
    {
        if (ModelMenus.FirstOrDefault(menu => menu.Key == name) is { } modelMenu)
        {
            CommitCustomModel(modelMenu, syncText);
            return;
        }

        var field = TextFields[name];
        var value = (field.Get(this) ?? "").Trim();
        if (field.Validate?.Invoke(value) is { } problem)
        {
            // Nothing is written: the last saved value stays in effect until this one is valid.
            ShowFieldError(name, $"{field.Label} was not saved. {problem}");
            return;
        }

        try
        {
            var current = _settingsContext.Load();
            if (field.SecretKey is { } secretKey)
            {
                if (!string.Equals(field.Read(current), value, StringComparison.Ordinal))
                {
                    _settingsContext.SaveProviderKey(secretKey, value);
                }

                current = _settingsContext.Load();
            }

            Persist(name, current, field.Write(current, value));
        }
        catch (Exception exception)
        {
            // Still pending, so leaving the field or the page tries again.
            _pendingText.Add(name);
            ShowFieldError(name, $"{field.Label} could not be saved: {exception.Message}");
            return;
        }

        if (syncText)
        {
            Untracked(() => field.Set(this, field.Read(_settingsContext.Load())));
        }
    }

    private void CommitChoice(string name)
    {
        try
        {
            var current = _settingsContext.Load();
            if (ApplyChoice(name, current) is { } draft)
            {
                Persist(name, current, draft);
                if (name is nameof(SelectedSummaryProvider) or nameof(SelectedChatGptModel)) Untracked(ShowThinkingLevels);
            }
        }
        catch (Exception exception)
        {
            // The control must not show a value that is not in effect.
            RestoreSavedValues();
            ShowFieldError(name, $"That change could not be saved: {exception.Message}");
        }
    }

    /// <summary>
    /// The current settings with one toggle, picker or number applied, or <c>null</c> when
    /// <paramref name="name"/> is not a setting or holds no real choice. A ComboBox can report an
    /// empty selection while its list is being assigned; that is not the user picking nothing.
    /// </summary>
    private MuesliSettings? ApplyChoice(string name, MuesliSettings settings) => name switch
    {
        nameof(OpenDashboardOnLaunch) => settings with { OpenDashboardOnLaunch = OpenDashboardOnLaunch },
        nameof(StartAtLogin) => settings with { StartAtLogin = StartAtLogin },
        nameof(AutoMeetingDetectionEnabled) => settings with { AutoMeetingDetectionEnabled = AutoMeetingDetectionEnabled },
        nameof(DiarizeMicrophoneAudio) => settings with { DiarizeMicrophoneAudio = DiarizeMicrophoneAudio },
        nameof(MeetingAutoStopEnabled) => settings with { MeetingAutoStopEnabled = MeetingAutoStopEnabled },
        nameof(QuillBackendIndex) when QuillBackendIndex >= 0 =>
            settings with { QuillBackend = QuillBackendIndex == 1 ? QuillBackends.ChatGpt : QuillBackends.Local },
        nameof(UseVocabularyInMeetings) => settings with { UseVocabularyInMeetings = UseVocabularyInMeetings },
        nameof(RetainLongDictationAudio) => settings with { RetainLongDictationAudio = RetainLongDictationAudio },
        nameof(DictationAudioThresholdMinutes) => settings with { DictationAudioThresholdMinutes = DictationAudioThresholdMinutes },
        nameof(SummaryEffortIndex) when _summaryEffortIds.ElementAtOrDefault(SummaryEffortIndex) is { } effort =>
            settings with { MeetingSummaryReasoningEffort = effort },
        nameof(EnableBufferedLiveDictation) => settings with { EnableBufferedLiveDictation = EnableBufferedLiveDictation },
        nameof(SummaryOutputLimitIndex) => settings with
        {
            MeetingSummaryMaxOutputTokens = MeetingSummaryOutputPolicy.NormalizedLimit(
                _summaryOutputLimitValues.ElementAtOrDefault(Math.Max(0, SummaryOutputLimitIndex)))
        },
        // The legacy switch follows along so an older build keeps audio unless the choice is Never.
        nameof(SelectedMeetingRecordingSavePolicy) when SelectedMeetingRecordingSavePolicy is { } policy =>
            settings with
            {
                MeetingRecordingSavePolicy = policy.Id,
                SaveMeetingRecordings = policy.Id != MeetingRecordingSavePolicies.Never
            },
        nameof(AutoExportMarkdownEnabled) => settings with { AutoExportMarkdownEnabled = AutoExportMarkdownEnabled },
        nameof(MutedMeetingDetectionApps) => settings.MutedMeetingDetectionApps.SequenceEqual(MutedMeetingDetectionApps, StringComparer.OrdinalIgnoreCase)
            ? null
            : settings with { MutedMeetingDetectionApps = MutedMeetingDetectionApps },
        nameof(SelectedAutoExportContent) when SelectedAutoExportContent is { } content =>
            settings with { AutoExportMarkdownContent = content.Id },
        // The legacy PDF switch is kept in step so an older build reading this file agrees.
        nameof(SelectedAutoExportFileFormat) when SelectedAutoExportFileFormat is { } format =>
            settings with
            {
                AutoExportFileFormat = format.Id,
                AutoExportPdfEnabled = AutoExportFileFormats.IncludesPdf(format.Id)
            },
        nameof(PostMeetingHookEnabled) => settings with { PostMeetingHookEnabled = PostMeetingHookEnabled },
        nameof(PostMeetingHookTimeoutSeconds) =>
            settings with { PostMeetingHookTimeoutSeconds = Math.Clamp(PostMeetingHookTimeoutSeconds, 1, 600) },
        nameof(MeetingSummaryTemplate) when MeetingTemplates.Contains(MeetingSummaryTemplate) =>
            settings with { MeetingSummaryTemplate = MeetingSummaryTemplate },
        nameof(RemoveFillerWords) => settings with { RemoveFillerWords = RemoveFillerWords },
        nameof(EnableDictionaryCorrectionPrompts) => settings with { EnableDictionaryCorrectionPrompts = EnableDictionaryCorrectionPrompts },
        nameof(EnableLocalCleanup) => settings with { EnableLocalCleanup = EnableLocalCleanup },
        nameof(PauseMediaDuringDictation) => settings with { PauseMediaDuringDictation = PauseMediaDuringDictation },
        nameof(MuteSystemAudioDuringDictation) => settings with { MuteSystemAudioDuringDictation = MuteSystemAudioDuringDictation },
        nameof(ShowHotkeyOnFloatingIndicator) => settings with { ShowHotkeyOnFloatingIndicator = ShowHotkeyOnFloatingIndicator },
        nameof(DictationOutputModeIndex) when DictationOutputModeIndex is 0 or 1 =>
            settings with { DictationOutputMode = DictationOutputModeIndex == 1 ? DictationOutputModes.VoiceNote : DictationOutputModes.Paste },
        nameof(ShareUsageAnalytics) => settings with { ShareUsageAnalytics = ShareUsageAnalytics },
        nameof(ShowFloatingIndicator) => settings with { ShowFloatingIndicator = ShowFloatingIndicator },
        nameof(SoundEnabled) => settings with { SoundEnabled = SoundEnabled },
        nameof(ShowLiveWaveformOnHover) => settings with { ShowLiveWaveformOnHover = ShowLiveWaveformOnHover },
        // The picker lists PasteShortcuts.All in order.
        nameof(PasteShortcutIndex) when PasteShortcutIndex >= 0 && PasteShortcutIndex < PasteShortcuts.All.Count =>
            settings with { PasteShortcut = PasteShortcuts.All[PasteShortcutIndex] },
        nameof(ThemeIndex) when AppThemes.All.ElementAtOrDefault(ThemeIndex) is { } theme => settings with { Theme = theme },
        // A preset moves the pill; the dragged spot stays saved so Custom can return to it.
        nameof(IndicatorPosition) when IndicatorPositionChoices.Contains(IndicatorPosition) =>
            settings with { IndicatorAnchor = IndicatorPosition },
        nameof(IndicatorStyleIndex) when IndicatorStyleIndex >= 0 =>
            settings with { IndicatorStyle = IndicatorStyleIndex == 1 ? "minimal" : "classic" },
        nameof(RecordingColorIndex) when RecordingColorIndex >= 0 && RecordingColorIndex < RecordingColors.Length =>
            settings with { RecordingColorHex = RecordingColors[RecordingColorIndex].Hex },
        nameof(SelectedMicrophone) when SelectedMicrophone is { Length: > 0 } microphone && Microphones.Contains(microphone) =>
            settings with { MicrophoneName = MicrophoneChoices.Normalize(microphone) },
        nameof(SelectedMeetingMicrophone) when SelectedMeetingMicrophone is { Length: > 0 } meetingMicrophone && Microphones.Contains(meetingMicrophone) =>
            settings with { MeetingMicrophoneName = MicrophoneChoices.Normalize(meetingMicrophone) ?? "" },
        nameof(SelectedDictationModel) when TranscriptionModelId(SelectedDictationModel) is { } id =>
            settings with { DictationModelId = id },
        nameof(SelectedMeetingModel) when TranscriptionModelId(SelectedMeetingModel) is { } id =>
            settings with { FinalMeetingModelId = id },
        nameof(SelectedLiveModel) when SelectedLiveModel == "Off" => settings with { LiveMeetingModelId = null },
        nameof(SelectedLiveModel) when StreamingModelCatalog.Models
            .FirstOrDefault(model => model.DisplayName == SelectedLiveModel)?.Id is { } id =>
            settings with { LiveMeetingModelId = id },
        nameof(SelectedChatGptModel) when SelectedChatGptModel is { } model => settings with { ChatGptModel = model.Id },
        nameof(SelectedClaudeCodeModel) when SelectedClaudeCodeModel is { } model => settings with { ClaudeCodeModel = model.Id },
        nameof(SelectedDictationProvider) when SelectedDictationProvider is { } provider =>
            settings with { DictationProvider = provider.Id },
        nameof(SelectedOpenAIDictationModel) when SelectedOpenAIDictationModel is { } model =>
            settings with { OpenAIDictationModel = model.Id },
        nameof(SelectedSummaryProvider) when SelectedSummaryProvider is { } provider =>
            settings with { MeetingSummaryProvider = provider.Id },
        nameof(ComputerUseEnabled) => settings with { ComputerUseEnabled = ComputerUseEnabled },
        nameof(CleanupSourceIndex) when CleanupSourceIndex >= 0 =>
            settings with { CleanupSource = CleanupSourceId },
        nameof(CleanupPresetIndex) when CleanupPresetIndex >= 0 =>
            settings with { ActiveCleanupPromptId = _cleanupPresets[Math.Clamp(CleanupPresetIndex, 0, _cleanupPresets.Count - 1)].Id },
        nameof(EnableAppContext) => settings with { EnableAppContext = EnableAppContext, EnableDictationOcrContext = EnableAppContext && EnableDictationOcrContext },
        nameof(EnableDictationOcrContext) => settings with { EnableDictationOcrContext = EnableAppContext && EnableDictationOcrContext },
        nameof(RecordingFormatIndex) when RecordingFormatIndex >= 0 =>
            settings with { MeetingRecordingFormat = RecordingFormatIndex == 1 ? "m4a" : "wav" },
        nameof(MeetingSummaryRetryCount) => settings with { MeetingSummaryRetryCount = MeetingSummaryRetryPolicy.Clamp(MeetingSummaryRetryCount) },
        nameof(ComputerUseModelIndex) when ComputerUseModelIndex >= 0 => settings with
        {
            ComputerUsePlannerProvider = "chatgpt",
            ComputerUsePlannerModel = SelectedPlannerModel.Id,
            ComputerUseReasoningEffort = ComputerUseConfiguration.Effort(SelectedPlannerModel, _computerUseEffort)
        },
        nameof(ComputerUseEffortIndex) when ComputerUseEffortIndex >= 0 =>
            settings with { ComputerUseReasoningEffort = ComputerUseConfiguration.Effort(SelectedPlannerModel, _computerUseEffort) },
        nameof(ComputerUseTimeoutSeconds) => settings with { ComputerUseTimeoutSeconds = Math.Clamp(ComputerUseTimeoutSeconds, 1, 600) },
        _ => null
    };

    [RelayCommand]
    private async Task ToggleChatGptSignInAsync()
    {
        if (_computerUse.ChatGpt.IsSignedIn) _computerUse.SignOutOfChatGpt();
        else await _computerUse.SignInToChatGptAsync();
        ComputerUseSignedIn = _computerUse.ChatGpt.IsSignedIn;
    }

    private ComputerUseConfiguration.PlannerModel SelectedPlannerModel =>
        ComputerUseConfiguration.PlannerModels[Math.Clamp(ComputerUseModelIndex, 0, ComputerUseConfiguration.PlannerModels.Count - 1)];

    private static int IndexOfPlannerModel(string id) =>
        ComputerUseConfiguration.PlannerModels.ToList().IndexOf(ComputerUseConfiguration.Model(id));

    /// <summary>macOS keeps the chosen thinking level when the new model supports it, else its default.</summary>
    partial void OnComputerUseModelIndexChanged(int value) => ShowComputerUseEfforts();

    partial void OnComputerUseEffortIndexChanged(int value)
    {
        if (value >= 0 && value < SelectedPlannerModel.Efforts.Count) _computerUseEffort = SelectedPlannerModel.Efforts[value];
    }

    private void ShowComputerUseEfforts()
    {
        var model = SelectedPlannerModel;
        var effort = ComputerUseConfiguration.Effort(model, _computerUseEffort);
        ComputerUseEfforts = BoundLists.Same(ComputerUseEfforts, model.Efforts.Select(ComputerUseConfiguration.EffortLabel).ToList());
        ComputerUseEffortIndex = model.Efforts.ToList().IndexOf(effort);
    }

    private static string? TranscriptionModelId(string? displayName) =>
        TranscriptionModelCatalog.Models.FirstOrDefault(model => model.DisplayName == displayName)?.Id;

    /// <summary>
    /// Writes <paramref name="draft"/> when it differs from <paramref name="current"/> and applies
    /// what depends on the setting that changed. Unchanged values write nothing, so a setting's
    /// side effects run once, when that setting changes.
    /// </summary>
    private void Persist(string name, MuesliSettings current, MuesliSettings draft)
    {
        string? computerUseProblem = null;
        if (name.StartsWith("ComputerUse", StringComparison.Ordinal))
        {
            if (draft.ComputerUseEnabled &&
                !ComputerUseConfiguration.TryValidate(draft, _computerUse.ChatGpt.IsSignedIn, out var error))
            {
                draft = draft with { ComputerUseEnabled = false };
                computerUseProblem = $"Computer Use was turned off: {error}";
            }
        }

        if (draft != current)
        {
            _settingsContext.Save(draft);
            if (draft.AutoMeetingDetectionEnabled != current.AutoMeetingDetectionEnabled)
            {
                _applyDetection(draft.AutoMeetingDetectionEnabled);
            }
        }

        if (computerUseProblem is null)
        {
            ClearFieldError(name);
            return;
        }

        Untracked(() => ComputerUseEnabled = false);
        ShowFieldError(nameof(ComputerUseEnabled), computerUseProblem);
    }

    /// <summary>
    /// Windows owns the startup task and can refuse it (for example when it was disabled in Task
    /// Manager), so the task is changed first and the toggle is put back if Windows says no.
    /// </summary>
    private async Task ApplyStartAtLoginAsync(bool enabled)
    {
        if (!IsStartupAvailable) return;
        try
        {
            await _startup.SetEnabledAsync(enabled);
        }
        catch (Exception exception)
        {
            Untracked(() => StartAtLogin = !enabled);
            ShowFieldError(nameof(StartAtLogin), $"Launch at login could not be changed: {exception.Message}");
            return;
        }

        CommitChoice(nameof(StartAtLogin));
    }

    private void RestoreSavedValues()
    {
        _pendingText.Clear();
        Untracked(() =>
        {
            ApplySnapshot(_settingsContext.Load());
            ReapplyPickerSelections();
        });
    }

    private void Untracked(Action change)
    {
        var tracking = _tracking;
        _tracking = false;
        try
        {
            change();
        }
        finally
        {
            _tracking = tracking;
        }
    }

    private void ShowFieldError(string name, string message)
    {
        ShowStatus(message, isError: true);
        _errorField = name;
    }

    public bool HasFieldError(string fieldPrefix) =>
        _errorField?.StartsWith(fieldPrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Closes the error once the field it was about has been saved.</summary>
    private void ClearFieldError(string name)
    {
        if (_errorField != name) return;
        _errorField = null;
        IsStatusOpen = false;
    }

    public async Task LoadAsync()
    {
        _tracking = false;
        var settings = _settingsContext.Load();
        ApplySnapshot(settings);
        try
        {
            StartAtLogin = await _startup.IsEnabledAsync();
            IsStartupAvailable = true;
            StartupAvailabilityNotice = "";
        }
        catch (Exception)
        {
            // The Windows startup task lives in the MSIX manifest, so it is only reachable
            // when the shell runs with package identity. Say so instead of leaving a dead toggle.
            StartAtLogin = false;
            IsStartupAvailable = false;
            StartupAvailabilityNotice = "Launch at login isn't available in this build.";
        }

        ShowMicrophonePermission();
        NotifySections();
    }

    /// <summary>Fills every field from saved settings. Launch at login comes from Windows, not from here.</summary>
    private void ApplySnapshot(MuesliSettings settings)
    {
        UserName = settings.UserName;
        OpenDashboardOnLaunch = settings.OpenDashboardOnLaunch;
        AutoMeetingDetectionEnabled = settings.AutoMeetingDetectionEnabled;
        DiarizeMicrophoneAudio = settings.DiarizeMicrophoneAudio;
        MeetingAutoStopEnabled = settings.MeetingAutoStopEnabled;
        QuillBackendIndex = QuillBackends.Normalize(settings.QuillBackend) == QuillBackends.ChatGpt ? 1 : 0;
        UseVocabularyInMeetings = settings.UseVocabularyInMeetings;
        RetainLongDictationAudio = settings.RetainLongDictationAudio;
        DictationAudioThresholdMinutes = settings.DictationAudioThresholdMinutes;
        EnableBufferedLiveDictation = settings.EnableBufferedLiveDictation;
        var savedLimit = MeetingSummaryOutputPolicy.NormalizedLimit(settings.MeetingSummaryMaxOutputTokens);
        _summaryOutputLimitValues = [0, .. MeetingSummaryOutputPolicy.Presets.Append(savedLimit ?? 0).Where(v => v > 0).Distinct().Order()];
        SummaryOutputLimits = BoundLists.Same(SummaryOutputLimits, [.. _summaryOutputLimitValues.Select(v => v == 0 ? "No added limit (default)" : $"{v:N0} tokens")]);
        SummaryOutputLimitIndex = Math.Max(0, Array.IndexOf(_summaryOutputLimitValues, savedLimit ?? 0));
        var muted = new HashSet<string>(settings.MutedMeetingDetectionApps ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var app in MutedDetectionApps) app.IsMuted = muted.Contains(app.Id);
        var recordingPolicy = MeetingRecordingSavePolicies.Resolve(settings);
        SelectedMeetingRecordingSavePolicy = MeetingRecordingSavePolicyChoices.First(choice => choice.Id == recordingPolicy);
        AutoExportMarkdownEnabled = settings.AutoExportMarkdownEnabled;
        AutoExportMarkdownDirectory = settings.AutoExportMarkdownDirectory;
        SelectedAutoExportContent = AutoExportContentChoices.FirstOrDefault(choice => choice.Id == settings.AutoExportMarkdownContent)
            ?? AutoExportContentChoices[0];
        var autoExportFormat = AutoExportFileFormats.Resolve(settings);
        SelectedAutoExportFileFormat = AutoExportFileFormatChoices.First(choice => choice.Id == autoExportFormat);
        PostMeetingHookEnabled = settings.PostMeetingHookEnabled;
        PostMeetingHookExecutablePath = settings.PostMeetingHookExecutablePath;
        PostMeetingHookTimeoutSeconds = settings.PostMeetingHookTimeoutSeconds;
        MeetingTemplates = MeetingSummaryService.BuiltInTemplateNames.Concat(_library.LoadMeetingTemplates().Select(item => item.Name)).Distinct().ToList();
        MeetingSummaryTemplate = MeetingSummaryService.NormalizeTemplateName(settings.MeetingSummaryTemplate);
        RemoveFillerWords = settings.RemoveFillerWords;
        EnableDictionaryCorrectionPrompts = settings.EnableDictionaryCorrectionPrompts;
        EnableLocalCleanup = settings.EnableLocalCleanup;
        _cleanupPresets = CleanupPrompts.All(settings.CustomCleanupPrompts);
        OnPropertyChanged(nameof(CleanupPresetNames));
        CleanupSourceIndex = CleanupSources.IndexOf(settings.CleanupSource);
        CleanupPresetIndex = Math.Max(0, _cleanupPresets.ToList().FindIndex(preset => preset.Id == settings.ActiveCleanupPromptId));
        EnableAppContext = settings.EnableAppContext;
        EnableDictationOcrContext = settings.EnableDictationOcrContext;
        RecordingFormatIndex = settings.MeetingRecordingFormat == "m4a" ? 1 : 0;
        MeetingSummaryRetryCount = MeetingSummaryRetryPolicy.Clamp(settings.MeetingSummaryRetryCount);
        _computerUseEffort = settings.ComputerUseReasoningEffort;
        ComputerUseModelIndex = IndexOfPlannerModel(settings.ComputerUsePlannerModel);
        ShowComputerUseEfforts();
        ComputerUseTimeoutSeconds = settings.ComputerUseTimeoutSeconds;
        ComputerUseSignedIn = _computerUse.ChatGpt.IsSignedIn;
        PauseMediaDuringDictation = settings.PauseMediaDuringDictation;
        MuteSystemAudioDuringDictation = settings.MuteSystemAudioDuringDictation;
        ShowHotkeyOnFloatingIndicator = settings.ShowHotkeyOnFloatingIndicator;
        DictationOutputModeIndex = DictationOutputModes.IsVoiceNote(settings) ? 1 : 0;
        ComputerUseEnabled = settings.ComputerUseEnabled;
        _fillingAnalyticsChoice = true;
        try { ShareUsageAnalytics = settings.ShareUsageAnalytics; }
        finally { _fillingAnalyticsChoice = false; }
        ShowFloatingIndicator = settings.ShowFloatingIndicator;
        SoundEnabled = settings.SoundEnabled;
        ShowLiveWaveformOnHover = settings.ShowLiveWaveformOnHover;
        PasteShortcutIndex = PasteShortcuts.All.ToList().IndexOf(PasteShortcuts.Normalize(settings.PasteShortcut));
        ThemeIndex = AppThemes.IndexOf(settings.Theme);
        IndicatorStyleIndex = settings.IndicatorStyle == "minimal" ? 1 : 0;
        IndicatorPositionChoices = FloatingIndicatorLayout.PositionChoices(settings);
        IndicatorPosition = FloatingIndicatorLayout.PositionChoice(settings);
        RecordingColorIndex = Array.FindIndex(RecordingColors, color => color.Hex == settings.RecordingColorHex);
        Microphones = MicrophoneChoices.PickerRows(_dictation.ListMicrophones());
        SelectedMicrophone = MicrophoneChoices.PickerRow(settings.MicrophoneName);
        SelectedMeetingMicrophone = MicrophoneChoices.PickerRow(settings.MeetingMicrophoneName);
        // macOS lists only installed models; the Models page owns downloads. The saved selections
        // stay listed so the picker never shows blank (dictation then fails closed with guidance).
        DictationModels = TranscriptionModelCatalog.Models
            .Where(model => TranscriptionModelReadiness.IsVerified(model) ||
                model.Id == settings.DictationModelId || model.Id == settings.FinalMeetingModelId)
            .Select(model => model.DisplayName).ToList();
        MeetingModels = DictationModels;
        SelectedDictationModel = TranscriptionModelCatalog.Get(settings.DictationModelId).DisplayName;
        SelectedMeetingModel = TranscriptionModelCatalog.Get(settings.FinalMeetingModelId).DisplayName;
        LiveModels = new[] { "Off" }.Concat(StreamingModelCatalog.Models.Select(model => model.DisplayName)).ToList();
        SelectedLiveModel = string.IsNullOrWhiteSpace(settings.LiveMeetingModelId)
            ? "Off"
            : StreamingModelCatalog.Get(settings.LiveMeetingModelId)?.DisplayName ?? "Off";
        SelectedSummaryProvider = SummaryProviderDisclosure.For(settings.MeetingSummaryProvider);
        OllamaEndpoint = settings.OllamaEndpoint;
        OllamaModel = settings.OllamaModel;
        LmStudioEndpoint = settings.LmStudioEndpoint;
        LmStudioModel = settings.LmStudioModel;
        CustomLlmEndpoint = settings.CustomLlmEndpoint;
        CustomLlmModel = settings.CustomLlmModel;
        CustomLlmApiKey = settings.ResolvedCustomLlmApiKey;
        foreach (var menu in ModelMenus) menu.Show(settings);
        ShowThinkingLevels();
        SelectedChatGptModel = ChatGptModels.FirstOrDefault(choice => choice.Id.Equals(ChatGptResponsesClient.NormalizeModel(settings.ChatGptModel), StringComparison.OrdinalIgnoreCase)) ?? ChatGptModels[0];
        SelectedClaudeCodeModel = ClaudeCodeModels.FirstOrDefault(choice => choice.Id.Equals(settings.ClaudeCodeModel, StringComparison.OrdinalIgnoreCase)) ?? ClaudeCodeModels[0];
        ClaudeCodeExecutablePath = settings.ClaudeCodeExecutablePath;
        AnthropicApiKey = settings.ResolvedAnthropicApiKey;
        SelectedDictationProvider = DictationProviderChoices.First(choice => choice.Id == DictationProviders.Normalize(settings.DictationProvider));
        SelectedOpenAIDictationModel = OpenAIDictationModels.FirstOrDefault(choice => choice.Id.Equals(OpenAIRealtimeProtocol.NormalizeModel(settings.OpenAIDictationModel), StringComparison.OrdinalIgnoreCase)) ?? OpenAIDictationModels[0];
        OpenRouterDictationModel = settings.OpenRouterDictationModel;
        RefreshChatGptAccount();
        OpenRouterModel = settings.OpenRouterModel;
        OpenAIApiKey = settings.ResolvedOpenAIApiKey;
        OpenRouterApiKey = settings.ResolvedOpenRouterApiKey;
        GeminiApiKey = settings.ResolvedGeminiApiKey;
    }

    partial void OnSectionIndexChanged(int value) => NotifySections();

    [RelayCommand]
    private async Task TestMicrophoneAsync()
    {
        MicrophoneProbeResult probe;
        try { probe = await _microphone.ProbeAsync(MicrophoneChoices.Normalize(SelectedMicrophone)); }
        catch (Exception exception) { ShowStatus($"Microphone test failed: {exception.Message}", true); return; }
        AssignPermissions(WindowsPermissionStatus.Build(
            true,
            probe.Captured,
            probe.Captured ? "Capture verified" : probe.Failure.ToString(),
            string.Join(" ", new[] { probe.PolicyHint, probe.Message }.Where(text => !string.IsNullOrWhiteSpace(text)))));
        ShowStatus(probe.Captured ? "Microphone capture verified. No audio was retained." : probe.Message, !probe.Captured);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ClearDictationsAsync()
    {
        if (_dictation.IsRecording || _dictation.IsBusy || _dictation.IsTranscribing ||
            _dictation.Recovery.RetryingId is not null || _dictation.RetranscribingId is not null)
        {
            await _dialogs.ShowWarningAsync(
                "Finish or cancel the current dictation, recovery, or audio import before clearing history.",
                "Dictation is in progress");
            return;
        }
        var choice = await _dialogs.ConfirmDestructiveAsync(
            "This will permanently remove all saved dictations and failed dictation recordings. This cannot be undone.",
            "Clear dictation history?",
            "Clear Dictations",
            "Cancel");
        if (choice != AppDialogChoice.Primary) return;
        int count;
        bool recordingsRemain;
        try { count = _library.ClearDictations(out recordingsRemain); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await _dialogs.ShowWarningAsync(exception.Message, "Couldn't Clear Dictation History");
            return;
        }
        if (recordingsRemain)
            await _dialogs.ShowWarningAsync("History could not be completely cleared.", "Couldn't Clear Dictation History");
        var cleared = count switch
        {
            0 => "No dictations to clear.",
            1 => "Cleared 1 dictation.",
            _ => $"Cleared {count} dictations."
        };
        ShowStatus(recordingsRemain ? $"{cleared} Some recordings could not be removed." : cleared, recordingsRemain);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ClearMeetingsAsync()
    {
        if (!await CanClearMeetingsAsync()) return;
        var choice = await _dialogs.ConfirmDestructiveAsync(
            "This will permanently remove all saved meetings, notes, transcripts, audio, and screen recordings. This cannot be undone.",
            "Clear meeting history?",
            "Clear Meetings",
            "Cancel");
        if (choice != AppDialogChoice.Primary || !await CanClearMeetingsAsync()) return;
        try
        {
            var count = _library.ClearMeetings();
            (App.Window as MainWindow)?.ShellPage?.RefreshMeetingFolders();
            ShowStatus(count == 0 ? "No meetings to clear." : count == 1 ? "Cleared 1 meeting." : $"Cleared {count} meetings.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await _dialogs.ShowWarningAsync(exception.Message, CouldNotClearMeetings);
        }
    }

    private const string CouldNotClearMeetings = "Couldn't Clear Meeting History";

    private async Task<bool> CanClearMeetingsAsync()
    {
        var meetings = App.Meetings;
        if (!meetings.IsRecording && !meetings.IsPaused && !meetings.IsStarting && !meetings.IsBusy &&
            !meetings.HasNotesInProgress && !meetings.DocumentWork.IsRunning && !MeetingMediaImports.Shared.IsRunning) return true;
        await _dialogs.ShowWarningAsync(
            "A meeting is recording or still being processed. Please wait before clearing saved meetings.",
            CouldNotClearMeetings);
        return false;
    }

    /// <summary>
    /// ComboBox SelectedItem two-way bindings can clear when ItemsSource is assigned.
    /// Re-apply the current selections after load and when a hidden tab is shown.
    /// </summary>
    /// <remarks>
    /// P5-11. <see cref="MeetingSummaryTemplate"/> was missing from this list, which is exactly why
    /// "Default notes template" rendered as an empty ComboBox while the drop-down listed twelve
    /// templates. Its field initialiser is already "Standard Meeting Notes" and
    /// <see cref="LoadAsync"/> assigns the same normalised value, so <c>SetProperty</c> no-ops, no
    /// PropertyChanged is raised, and the selection is never pushed back after the ItemsSource
    /// assignment cleared it. Round-tripping through an empty value forces that push.
    /// </remarks>
    public void ReapplyPickerSelections()
    {
        var tracking = _tracking;
        _tracking = false;
        try
        {
            var live = string.IsNullOrWhiteSpace(SelectedLiveModel) ? "Off" : SelectedLiveModel;
            var microphone = string.IsNullOrWhiteSpace(SelectedMicrophone) ? MicrophoneChoices.Automatic : SelectedMicrophone;
            var meetingMicrophone = string.IsNullOrWhiteSpace(SelectedMeetingMicrophone) ? MicrophoneChoices.Automatic : SelectedMeetingMicrophone;
            var dictation = SelectedDictationModel;
            var meeting = SelectedMeetingModel;
            var template = MeetingSummaryService.NormalizeTemplateName(MeetingSummaryTemplate);
            var summary = SelectedSummaryProvider ?? SummaryProviderDisclosure.For("local");
            var dictationProvider = SelectedDictationProvider;
            var openAIDictationModel = SelectedOpenAIDictationModel;
            var indicatorPosition = IndicatorPosition;
            IndicatorPosition = "";
            IndicatorPosition = IndicatorPositionChoices.Contains(indicatorPosition) ? indicatorPosition : "Middle Right";
            SelectedLiveModel = "";
            SelectedMicrophone = "";
            SelectedMeetingMicrophone = "";
            SelectedDictationModel = "";
            SelectedMeetingModel = "";
            MeetingSummaryTemplate = "";
            SelectedSummaryProvider = null;
            SelectedDictationProvider = null;
            SelectedOpenAIDictationModel = null;
            SelectedLiveModel = LiveModels.Contains(live) ? live : "Off";
            SelectedMicrophone = Microphones.Contains(microphone) ? microphone : MicrophoneChoices.Automatic;
            SelectedMeetingMicrophone = Microphones.Contains(meetingMicrophone) ? meetingMicrophone : MicrophoneChoices.Automatic;
            if (!string.IsNullOrWhiteSpace(dictation)) SelectedDictationModel = dictation;
            if (!string.IsNullOrWhiteSpace(meeting)) SelectedMeetingModel = meeting;
            MeetingSummaryTemplate = MeetingTemplates.Contains(template)
                ? template
                : MeetingSummaryService.NormalizeTemplateName(null);
            SelectedSummaryProvider = SummaryProviders.Contains(summary)
                ? summary
                : SummaryProviderDisclosure.For(summary.Id);
            // A cleared provider picker would show the local disclosure while a hosted provider is in use.
            SelectedDictationProvider = DictationProviderChoices.FirstOrDefault(choice => choice.Id == dictationProvider?.Id)
                ?? DictationProviderChoices[0];
            SelectedOpenAIDictationModel = OpenAIDictationModels.FirstOrDefault(choice => choice.Id == openAIDictationModel?.Id)
                ?? OpenAIDictationModels[0];
            foreach (var menu in ModelMenus) menu.ShowChoices(_settingsContext.Load());
            ShowThinkingLevels();
        }
        finally
        {
            _tracking = tracking;
        }
    }

    partial void OnAutoExportMarkdownDirectoryChanged(string value) =>
        OnPropertyChanged(nameof(AutoExportFolderHelp));

    /// <summary>
    /// Re-assigns the permission list so value converters re-run after a theme switch.
    /// </summary>
    public void RefreshPermissionPresentation()
    {
        if (Permissions.Count == 0) return;
        var current = Permissions;
        Permissions = [];
        Permissions = current;
    }

    private void ShowMicrophonePermission()
    {
        var access = _microphoneCapability.CheckAccess();
        AssignPermissions(WindowsPermissionStatus.Build(true, access == AppCapabilityAccessStatus.Allowed, access.ToString(), ""));
    }

    private void OnMicrophoneAccessChanged(AppCapability sender, AppCapabilityAccessChangedEventArgs args) =>
        _uiQueue?.TryEnqueue(ShowMicrophonePermission);

    private void AssignPermissions(IReadOnlyList<WindowsPermissionRow> rows)
    {
        Permissions = BoundLists.Same(Permissions, rows.Select((row, index) => new SettingsPermissionItem(
            row.Name,
            row.Status,
            row.Granted,
            row.Help,
            CanOpenSystemSettings: string.Equals(row.Name, "Microphone", StringComparison.OrdinalIgnoreCase),
            IsLast: index == rows.Count - 1)).ToList());
    }

    private void NotifySections()
    {
        OnPropertyChanged(nameof(ShowGeneral));
        OnPropertyChanged(nameof(ShowDictation));
        OnPropertyChanged(nameof(ShowComputerUse));
        OnPropertyChanged(nameof(ShowMeetings));
        OnPropertyChanged(nameof(ShowAppearance));
        OnPropertyChanged(nameof(ShowExperimental));
    }

    private void ShowStatus(string message, bool isError = false)
    {
        _errorField = null;
        StatusMessage = message;
        IsStatusError = isError;
        IsStatusOpen = true;
    }

    // ─── Account-backed notes providers (ChatGPT sign-in, Claude Code) ───────────────────────

    public IReadOnlyList<SettingsChoice> ChatGptModels { get; } =
        ChatGptResponsesClient.Models.Select(model => new SettingsChoice(model.Id, model.Label)).ToList();

    public IReadOnlyList<SettingsChoice> ClaudeCodeModels { get; } =
        ClaudeCodeSummarizer.Models.Select(model => new SettingsChoice(model.Id, model.Label)).ToList();

    [ObservableProperty] public partial SettingsChoice? SelectedChatGptModel { get; set; }
    [ObservableProperty] public partial SettingsChoice? SelectedClaudeCodeModel { get; set; }
    [ObservableProperty] public partial string ClaudeCodeExecutablePath { get; set; } = "";

    [NotifyPropertyChangedFor(nameof(IsChatGptSignedOut))]
    [ObservableProperty] public partial bool IsChatGptSignedIn { get; private set; }
    [ObservableProperty] public partial bool IsChatGptSigningIn { get; private set; }
    [ObservableProperty] public partial string ChatGptAccountStatus { get; private set; } = "Not signed in";
    [ObservableProperty] public partial string ClaudeCodeAccountStatus { get; private set; } = "Checking Claude Code…";

    /// <summary>True once the last check found Claude Code installed and signed in.</summary>
    [ObservableProperty] public partial bool IsClaudeCodeConnected { get; private set; }

    public bool IsChatGptSignedOut => !IsChatGptSignedIn;

    private CancellationTokenSource? _chatGptSignIn;

    private void RefreshChatGptAccount(string? error = null)
    {
        IsChatGptSignedIn = ChatGptAuthManager.Shared?.IsSignedIn == true;
        ChatGptAccountStatus = error ?? (IsChatGptSigningIn ? "Signing in… finish in your browser."
            : IsChatGptSignedIn ? "Signed in" : "Not signed in");
    }

    [RelayCommand]
    private async Task SignInChatGptAsync()
    {
        if (ChatGptAuthManager.Shared is not { } auth || IsChatGptSigningIn) return;
        _chatGptSignIn = new CancellationTokenSource();
        IsChatGptSigningIn = true;
        RefreshChatGptAccount();
        string? error = null;
        try
        {
            await auth.SignInAsync(uri => global::Windows.System.Launcher.LaunchUriAsync(uri).AsTask(), _chatGptSignIn.Token);
        }
        catch (OperationCanceledException) { }
        catch (ChatGptAuthException exception) { error = exception.Message; }
        catch (Exception exception) { error = $"Sign-in failed: {exception.GetType().Name}"; }
        finally
        {
            IsChatGptSigningIn = false;
            _chatGptSignIn = null;
            RefreshChatGptAccount(error);
        }
    }

    [RelayCommand]
    private void SignOutChatGpt()
    {
        _chatGptSignIn?.Cancel();
        ChatGptAuthManager.Shared?.SignOut();
        RefreshChatGptAccount();
    }

    [RelayCommand]
    private async Task CheckClaudeCodeAsync()
    {
        ClaudeCodeAccountStatus = "Checking Claude Code…";
        IsClaudeCodeConnected = false;
        var path = ClaudeCodeExecutablePath;
        var status = await Task.Run(() => ClaudeCodeSummarizer.CheckStatusAsync(path));
        IsClaudeCodeConnected = status == ClaudeCodeStatus.SignedIn;
        ClaudeCodeAccountStatus = status switch
        {
            ClaudeCodeStatus.SignedIn => "Connected to Claude Code",
            ClaudeCodeStatus.SignedOut => "Claude Code is installed but not signed in. Run \"claude auth login\" in a terminal, then check again.",
            ClaudeCodeStatus.Unknown => "muesli could not check Claude Code's sign-in status.",
            _ => string.IsNullOrWhiteSpace(path)
                ? "Claude Code was not found on this PC. Install it, or enter the path to claude.exe below."
                : "Claude Code was not found at that path."
        };
    }

    partial void OnSelectedSummaryProviderChanged(SummaryProviderInfo? value)
    {
        RefreshProviderAccount(value?.Id);
    }

    partial void OnCleanupSourceIndexChanged(int value) => RefreshProviderAccount(CleanupSourceId);

    private void RefreshProviderAccount(string? providerId)
    {
        if (providerId == SummaryProviderDisclosure.ClaudeCode) _ = CheckClaudeCodeAsync();
        if (providerId == SummaryProviderDisclosure.ChatGpt) RefreshChatGptAccount();
    }

    [ObservableProperty] public partial string AnthropicApiKey { get; set; } = "";

    public ModelMenuViewModel OpenAIModel { get; } = new(nameof(OpenAIModel), "OpenAI model",
        SummaryModelPreset.OpenAIModels, settings => settings.OpenAIModel, (settings, id) => settings with { OpenAIModel = id });

    public ModelMenuViewModel AnthropicModel { get; } = new(nameof(AnthropicModel), "Anthropic model",
        AnthropicMessagesClient.Models.Select(model => new SummaryModelPreset(model.Id, model.Label)).ToList(),
        settings => settings.AnthropicModel, (settings, id) => settings with { AnthropicModel = id });

    public ModelMenuViewModel GeminiModel { get; } = new(nameof(GeminiModel), "Gemini model",
        SummaryModelPreset.GeminiModels, settings => settings.GeminiModel, (settings, id) => settings with { GeminiModel = id });

    public ModelMenuViewModel GeminiDictationModel { get; } = new(nameof(GeminiDictationModel), "Gemini dictation model",
        GeminiTranscriptionClient.ModelPresets.Select(model => new SummaryModelPreset(model, model)).ToList(),
        settings => settings.GeminiDictationModel, (settings, id) => settings with { GeminiDictationModel = id });

    public IReadOnlyList<ModelMenuViewModel> ModelMenus => [OpenAIModel, AnthropicModel, GeminiModel, GeminiDictationModel];

    private void OnModelMenuChanged(ModelMenuViewModel menu, string? property)
    {
        if (!_tracking) return;
        if (property == nameof(ModelMenuViewModel.CustomId))
        {
            _pendingText.Add(menu.Key);
            ScheduleFlush();
        }
        else if (property == nameof(ModelMenuViewModel.Selected) && menu.Selected is not null)
        {
            CommitSelectedModel(menu);
        }
    }

    private void CommitSelectedModel(ModelMenuViewModel menu)
    {
        try
        {
            var current = _settingsContext.Load();
            _pendingText.Remove(menu.Key);
            Persist(menu.Key, current, menu.WithSelected(current));
            Untracked(() =>
            {
                menu.ShowCustomId(_settingsContext.Load());
                ShowThinkingLevels();
            });
        }
        catch (Exception exception)
        {
            RestoreSavedValues();
            ShowFieldError(menu.Key, $"{menu.Label} could not be saved: {exception.Message}");
        }
    }

    private void CommitCustomModel(ModelMenuViewModel menu, bool syncText)
    {
        try
        {
            var current = _settingsContext.Load();
            Persist(menu.Key, current, menu.WithCustom(current));
        }
        catch (Exception exception)
        {
            _pendingText.Add(menu.Key);
            ShowFieldError(menu.Key, $"{menu.Label} could not be saved: {exception.Message}");
            return;
        }

        Untracked(() =>
        {
            var saved = _settingsContext.Load();
            menu.ShowChoices(saved);
            if (syncText) menu.ShowCustomId(saved);
            ShowThinkingLevels();
        });
    }

    private void ShowThinkingLevels()
    {
        var settings = _settingsContext.Load();
        var provider = MeetingSummaryModels.Provider(settings);
        _summaryEffortIds = provider is SummaryProviderDisclosure.ChatGpt or SummaryProviderDisclosure.OpenAI
            ? ReasoningEffortPolicy.SelectableEfforts(MeetingSummaryModels.Model(settings))
            : [];
        SummaryEfforts = BoundLists.Same(SummaryEfforts, _summaryEffortIds.Select(ReasoningEffortPolicy.Label).ToList());
        SummaryEffortIndex = -1;
        SummaryEffortIndex = _summaryEffortIds.ToList().IndexOf(MeetingSummaryModels.Effort(settings) ?? "");
        ShowSummaryThinking = _summaryEffortIds.Count > 0;
    }

    // ─── Dictation provider (macOS Speech Recognition → Provider) ────────────────────────────
    // Local is the default. Choosing OpenAI or OpenRouter is what sends dictation audio off this
    // PC, so the disclosure under the picker changes with the choice.

    public IReadOnlyList<SettingsChoice> DictationProviderChoices { get; } =
        DictationProviders.All
            .Select(id => new SettingsChoice(id, id == DictationProviders.Local ? "Local (on this PC)" : DictationProviders.Label(id)))
            .ToList();

    public IReadOnlyList<SettingsChoice> OpenAIDictationModels { get; } =
        OpenAIRealtimeProtocol.ModelPresets.Select(model => new SettingsChoice(model, model)).ToList();

    [NotifyPropertyChangedFor(nameof(IsDictationHosted))]
    [NotifyPropertyChangedFor(nameof(ShowBufferedLiveDictation))]
    [NotifyPropertyChangedFor(nameof(ShowOpenAIDictationSettings))]
    [NotifyPropertyChangedFor(nameof(ShowOpenRouterDictationSettings))]
    [NotifyPropertyChangedFor(nameof(ShowGeminiDictationSettings))]
    [NotifyPropertyChangedFor(nameof(DictationDisclosure))]
    [NotifyPropertyChangedFor(nameof(DictationModelRowTitle))]
    [NotifyPropertyChangedFor(nameof(DictationModelHelp))]
    [ObservableProperty] public partial SettingsChoice? SelectedDictationProvider { get; set; }
    [ObservableProperty] public partial SettingsChoice? SelectedOpenAIDictationModel { get; set; }
    [ObservableProperty] public partial string OpenRouterDictationModel { get; set; } = "";

    public bool IsDictationHosted => DictationProviders.IsHosted(SelectedDictationProvider?.Id);
    public bool ShowOpenAIDictationSettings => SelectedDictationProvider?.Id == DictationProviders.OpenAI;
    public bool ShowOpenRouterDictationSettings => SelectedDictationProvider?.Id == DictationProviders.OpenRouter;
    public bool ShowGeminiDictationSettings => SelectedDictationProvider?.Id == DictationProviders.Gemini;
    public string GeminiDictationPlaceholder => GeminiTranscriptionClient.DefaultModel;
    // Hosted text is delivered as it came (WinUiDictationContext.StopAsync), so the cleanup settings
    // below do not touch it; the row says so rather than letting them look broken.
    public string DictationDisclosure =>
        DictationProviders.Disclosure(SelectedDictationProvider?.Id, IsFallbackModelInstalled) +
        (IsDictationHosted
            ? $" Text from {DictationProviders.Label(SelectedDictationProvider?.Id)} is pasted as it comes: filler removal, cleanup and your vocabulary are not applied."
            : "");
    public string DictationModelRowTitle => IsDictationHosted ? "Fallback model" : "Dictation model";
    public string DictationModelHelp => IsFallbackModelInstalled
        ? $"Used on this PC if {DictationProviders.Label(SelectedDictationProvider?.Id)} transcription fails."
        : "Not downloaded, so there is no fallback. Download it in Models.";

    /// <summary>Whether the selected local model can take over when the hosted provider fails.</summary>
    private bool IsFallbackModelInstalled =>
        TranscriptionModelCatalog.Models.FirstOrDefault(model => model.DisplayName == SelectedDictationModel) is { } model &&
        TranscriptionModelReadiness.IsVerified(model);

    partial void OnSelectedDictationModelChanged(string value)
    {
        OnPropertyChanged(nameof(DictationDisclosure));
        OnPropertyChanged(nameof(DictationModelHelp));
    }
    // ─── Connect OpenRouter (browser sign-in, as on macOS) ───────────────────────────────────
    // Approving access in the browser gives muesli its own API key, stored where a pasted key
    // goes, so meeting summaries and dictation both use it.

    [NotifyPropertyChangedFor(nameof(IsOpenRouterDisconnected))]
    [ObservableProperty] public partial bool IsOpenRouterConnected { get; private set; }
    [ObservableProperty] public partial bool IsOpenRouterConnecting { get; private set; }
    [ObservableProperty] public partial string OpenRouterAccountStatus { get; private set; } = "Not connected";

    public bool IsOpenRouterDisconnected => !IsOpenRouterConnected;

    private CancellationTokenSource? _openRouterSignIn;

    partial void OnOpenRouterApiKeyChanged(string value) => RefreshOpenRouterAccount();

    private void RefreshOpenRouterAccount(string? message = null)
    {
        IsOpenRouterConnected = !string.IsNullOrWhiteSpace(OpenRouterApiKey);
        OpenRouterAccountStatus = message ?? (IsOpenRouterConnecting ? "Connecting… approve access in your browser."
            : IsOpenRouterConnected ? "OpenRouter connected" : "Not connected");
    }

    [RelayCommand]
    private async Task ConnectOpenRouterAsync()
    {
        if (IsOpenRouterConnecting) return;
        _openRouterSignIn = new CancellationTokenSource();
        IsOpenRouterConnecting = true;
        RefreshOpenRouterAccount();
        string? error = null;
        try
        {
            var key = await new OpenRouterAuthFlow().SignInAsync(
                uri => global::Windows.System.Launcher.LaunchUriAsync(uri).AsTask(), _openRouterSignIn.Token);
            _pendingText.Remove(nameof(OpenRouterApiKey));
            _settingsContext.SaveProviderKey(SettingsStore.OpenRouterSecretKey, key);
            Untracked(() => OpenRouterApiKey = key);
        }
        catch (OperationCanceledException) { }
        catch (OpenRouterAuthException exception) { error = exception.Message; }
        catch (Exception exception) { error = $"OpenRouter sign-in failed: {exception.GetType().Name}"; }
        finally
        {
            IsOpenRouterConnecting = false;
            _openRouterSignIn = null;
            RefreshOpenRouterAccount(error);
        }
    }

    [RelayCommand]
    private void DisconnectOpenRouter()
    {
        _openRouterSignIn?.Cancel();
        try
        {
            _pendingText.Remove(nameof(OpenRouterApiKey));
            _settingsContext.SaveProviderKey(SettingsStore.OpenRouterSecretKey, "");
            Untracked(() => OpenRouterApiKey = "");
            // As on macOS, only this PC's copy is removed.
            RefreshOpenRouterAccount("Disconnected. The key stays active at OpenRouter until you delete it there.");
        }
        catch (Exception exception)
        {
            RefreshOpenRouterAccount($"Could not remove the OpenRouter key: {exception.Message}");
        }
    }
}

/// <summary>An id with the label a picker shows for it.</summary>
/// <summary>One checkbox under "Don't notify me when a call is detected in these apps:".</summary>
public sealed partial class MutedDetectionAppOption(string id, string name) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    [ObservableProperty] public partial bool IsMuted { get; set; }
}

public sealed record SettingsChoice(string Id, string Label)
{
    public override string ToString() => Label;
}
