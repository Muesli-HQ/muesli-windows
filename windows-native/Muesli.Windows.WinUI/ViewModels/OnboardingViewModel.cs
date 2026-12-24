using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed record OnboardingLiveChoice(string? Id, string Label)
{
    public static OnboardingLiveChoice Off { get; } = new(null, "Off");
    public override string ToString() => Label;
}

public sealed record OnboardingStepNavItem(int Index, string Number, string Title, bool IsCurrent, bool IsComplete)
{
    public bool ShowCurrentNumber => IsCurrent && !IsComplete;
    public bool ShowUpcomingNumber => !IsCurrent && !IsComplete;
}

public sealed record OnboardingPermissionItem(
    string Name,
    string Status,
    bool Granted,
    string Help,
    bool CanOpenSettings,
    bool IsLast)
{
    public bool ShowGrant => !Granted && CanOpenSettings;
    public bool ShowGranted => Granted;
    public bool ShowUnavailable => !Granted && !CanOpenSettings;
}

/// <summary>One macOS-style model radio card: name, size, description, recommended badge.</summary>
/// <summary>A macOS use-case card on the Welcome screen.</summary>
public sealed partial class OnboardingUseCaseCard(string id, string glyph, string title, string subtitle) : ObservableObject
{
    public string Id { get; } = id;
    public string Glyph { get; } = glyph;
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
    [ObservableProperty] public partial bool IsSelected { get; set; }
}

public sealed partial class OnboardingShortcutKey(string gesture) : ObservableObject
{
    public string Gesture { get; } = gesture;
    public string Legend { get; } = gesture.Split(' ')[^1];
    public string AutomationId { get; } = "OnboardingKey" + gesture.Replace(" ", "", StringComparison.Ordinal);
    [ObservableProperty] public partial bool IsSelected { get; set; }
}

public sealed partial class OnboardingModelChoice : ObservableObject
{
    public OnboardingModelChoice(TranscriptionModelDefinition model, bool isRecommended)
    {
        Model = model;
        IsRecommended = isRecommended;
    }

    public TranscriptionModelDefinition Model { get; }
    public bool IsRecommended { get; }
    public string Name => Model.DisplayName;
    public string SizeLabel => Model.SizeLabel;
    public string Description => Model.Summary;
    public string AccessibleName => IsRecommended ? $"{Name}, recommended, {SizeLabel}" : $"{Name}, {SizeLabel}";

    [ObservableProperty] public partial bool IsSelected { get; set; }
}

public sealed partial class OnboardingModelRoleItem : ObservableObject
{
    public OnboardingModelRoleItem(string role, string id, bool isLive)
    {
        Role = role;
        Id = id;
        IsLive = isLive;
    }

    public string Role { get; }
    public string Id { get; }
    public bool IsLive { get; }

    [ObservableProperty] public partial string Heading { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsReady { get; set; }
    [ObservableProperty] public partial bool CanPrepare { get; set; }
    [ObservableProperty] public partial bool CanVerify { get; set; }
    [ObservableProperty] public partial bool CanRetry { get; set; }
    [ObservableProperty] public partial bool CanCancel { get; set; }
    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial int? ProgressPercent { get; set; }

    public double ProgressValue => ProgressPercent ?? 0;
    public bool IsProgressIndeterminate => IsBusy && ProgressPercent is null;
    public string ProgressLabel => ProgressPercent is int value ? $"{value}%" : StatusText;
    public bool HasActions => CanPrepare || CanVerify || CanRetry || CanCancel;
    public bool ShowState => IsBusy || CanRetry || IsPaused;
    public string AccessibleName => $"{Role} model {Id}. {StatusText}";

    public void NotifyProgressBindings()
    {
        OnPropertyChanged(nameof(ProgressValue));
        OnPropertyChanged(nameof(IsProgressIndeterminate));
        OnPropertyChanged(nameof(ProgressLabel));
        OnPropertyChanged(nameof(HasActions));
        OnPropertyChanged(nameof(ShowState));
        OnPropertyChanged(nameof(AccessibleName));
    }
}

public partial class OnboardingViewModel : ObservableObject, IDisposable
{
    private readonly WinUiSettingsContext _settings;
    private readonly IStartupRegistrationService _startup;
    private readonly WinUiDictationContext _dictation;
    private bool _meetingsFollowDictation;
    private string _followedMeetingMicrophone = "";
    private readonly WinUiModelsContext _models;
    private readonly OnboardingProgressStore _progressStore;
    private readonly WindowsMicrophoneAccessService _microphone = new();
    private readonly StreamingModelLifecycleService _liveLifecycle;
    private readonly ObservableCollection<OnboardingModelRoleItem> _modelRoles = [];
    private OnboardingProgress _progress;
    private MuesliSettings _draft;
    private bool _isRendering;
    private bool _disposed;
    private (string Id, bool Live)? _activeModelOperation;
    private int _modelRolesRefreshQueued;
    private volatile bool _testArmed;
    private bool _returnToReady;
    private volatile bool _testModelReady;

    public OnboardingViewModel(
        WinUiSettingsContext settings,
        IStartupRegistrationService startup,
        WinUiDictationContext dictation,
        WinUiModelsContext models,
        OnboardingProgressStore progressStore)
    {
        _settings = settings;
        _startup = startup;
        _dictation = dictation;
        _models = models;
        _progressStore = progressStore;
        _draft = settings.Load();
        // Setup asks for one microphone. Meetings follow it unless Settings had already given them
        // their own; decided once here, because every step saves the draft as it goes.
        _meetingsFollowDictation = string.Equals(
            MicrophoneChoices.Normalize(_draft.MeetingMicrophoneName) ?? "",
            MicrophoneChoices.Normalize(_draft.MicrophoneName) ?? "",
            StringComparison.OrdinalIgnoreCase);
        _followedMeetingMicrophone = _draft.MeetingMicrophoneName ?? "";
        UseCase = OnboardingUseCases.Resolve(_draft.OnboardingUseCase);
        _progress = progressStore.Load();
        _liveLifecycle = new StreamingModelLifecycleService(
            () => SelectedLiveModel?.Id,
            _ => Task.CompletedTask);
        _models.ModelChanged += OnOfflineModelChanged;
        _liveLifecycle.ModelChanged += OnLiveModelChanged;

        Microphones = _dictation.ListMicrophones()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (Microphones.Count == 0)
        {
            Microphones = [AudioCaptureService.SystemDefaultMicrophone];
        }

        DictationModels = TranscriptionModelCatalog.Models;
        MeetingModels = TranscriptionModelCatalog.Models;
        var recommended = TranscriptionModelCatalog.RecommendedOnThisPc;
        RecommendedModelChoice = new OnboardingModelChoice(recommended, isRecommended: true);
        OtherModelChoices = TranscriptionModelCatalog.Models
            .Where(model => model.Id != recommended.Id && TranscriptionModelCatalog.IsSupportedOnThisPc(model))
            .Select(model => new OnboardingModelChoice(model, isRecommended: false))
            .ToList();
        LiveModels = [OnboardingLiveChoice.Off, .. StreamingModelCatalog.Models.Select(model => new OnboardingLiveChoice(model.Id, model.PickerLabel))];
        SummaryProviders = SummaryProviderDisclosure.Available;

        var startupSnapshots = OfflineSnapshotsById();
        if (OnboardingModelDefault.Applies(_draft, _progress, id => OfflineReady(id, startupSnapshots)))
        {
            _draft = _draft with { DictationModelId = recommended.Id, FinalMeetingModelId = recommended.Id };
            SaveDraft();
        }
        ApplyDraftToFields();
        ShowOtherModels = !recommended.Id.Equals(_draft.DictationModelId, StringComparison.OrdinalIgnoreCase);
        _progress = OnboardingProgressReconciler.Reconcile(
            _progress,
            ToSelection(_draft),
            id => OfflineReady(id, startupSnapshots),
            id => LiveReady(id)) with { LastStatus = "" };
        _ = RefreshStartupAvailabilityAsync();
        // macOS defers the hotkey monitor until setup ends, except for the dictation test: while
        // this window is open the shortcut never dictates or pastes, and only the test step records.
        MicrophoneAccessGranted = MicrophoneOk;
        _dictation.RouteHotkeyToTest(new DictationTestRoute(
            ProbeMicrophoneName,
            () => _testArmed && _testModelReady && !IsRecordingHotkey,
            OnTestListening,
            OnTestCaptured,
            OnTestFailed));
        Render();
    }

    [ObservableProperty] public partial int Step { get; private set; }
    [ObservableProperty] public partial string StepLabel { get; private set; } = "";
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Description { get; private set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool StatusIsError { get; private set; }
    [ObservableProperty] public partial string UserName { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<string> Microphones { get; private set; } = [];
    [ObservableProperty] public partial string? SelectedMicrophone { get; set; }
    [ObservableProperty] public partial IReadOnlyList<TranscriptionModelDefinition> DictationModels { get; private set; } = [];
    [ObservableProperty] public partial TranscriptionModelDefinition? SelectedDictationModel { get; set; }
    [ObservableProperty] public partial IReadOnlyList<TranscriptionModelDefinition> MeetingModels { get; private set; } = [];
    [ObservableProperty] public partial TranscriptionModelDefinition? SelectedMeetingModel { get; set; }
    [ObservableProperty] public partial IReadOnlyList<OnboardingLiveChoice> LiveModels { get; private set; } = [];
    [ObservableProperty] public partial OnboardingLiveChoice SelectedLiveModel { get; set; } = OnboardingLiveChoice.Off;
    [ObservableProperty] public partial string SelectedHotkey { get; set; } = "F8";
    [ObservableProperty] public partial IReadOnlyList<SummaryProviderInfo> SummaryProviders { get; private set; } = [];
    [ObservableProperty] public partial SummaryProviderInfo? SelectedSummaryProvider { get; set; }
    [ObservableProperty] public partial bool StartAtLogin { get; set; }
    [ObservableProperty] public partial bool ShowIndicator { get; set; } = true;
    [ObservableProperty] public partial bool IsStartupAvailable { get; private set; } = true;
    [ObservableProperty] public partial string StartupAvailabilityNotice { get; private set; } = "";
    [ObservableProperty] public partial bool CanGoBack { get; private set; }
    [ObservableProperty] public partial bool CanGoNext { get; private set; }
    [ObservableProperty] public partial bool CanFinish { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool IsPipelineRunning { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<OnboardingStepNavItem> StepNavItems { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<OnboardingPermissionItem> Permissions { get; private set; } = [];
    [ObservableProperty] public partial string CloudKeyStatus { get; private set; } = "";

    public ObservableCollection<OnboardingModelRoleItem> ModelRoles => _modelRoles;
    public int StepCount => OnboardingUseCases.Steps(UseCase).Count;
    public int ProgressMaximum => OnboardingProgress.LastStep;
    public double ProgressValue => Step;
    public string SummaryDisclosure => SummaryProviderDisclosure.DisclosureFor(SelectedSummaryProvider?.Id, _draft.OllamaEndpoint);
    public bool ShowStartupNotice => !IsStartupAvailable && !string.IsNullOrWhiteSpace(StartupAvailabilityNotice);
    public bool ShowStatus => !string.IsNullOrWhiteSpace(Status);
    public bool ShowStatusError => ShowStatus && StatusIsError;
    public bool ShowStatusInfo => ShowStatus && !StatusIsError;

    /// <summary>macOS model step: the recommended card, then "Other models" behind a disclosure.</summary>
    public OnboardingModelChoice RecommendedModelChoice { get; }
    public IReadOnlyList<OnboardingModelChoice> RecommendedModelChoices => [RecommendedModelChoice];

    public IReadOnlyList<OnboardingShortcutKey> ModifierKeys { get; } =
        OnboardingPresentation.ModifierKeys.Select(key => new OnboardingShortcutKey(key)).ToList();

    public IReadOnlyList<OnboardingShortcutKey> FunctionKeys { get; } =
        OnboardingPresentation.FunctionKeys.Select(key => new OnboardingShortcutKey(key)).ToList();

    public bool ShowOtherShortcut => !OnboardingPresentation.IsListedKey(SelectedHotkey);

    private void RefreshShortcutKeys()
    {
        foreach (var key in ModifierKeys.Concat(FunctionKeys))
        {
            key.IsSelected = key.Gesture.Equals(SelectedHotkey, StringComparison.OrdinalIgnoreCase);
        }

        OnPropertyChanged(nameof(ShowOtherShortcut));
        RefreshHeading();
    }

    /// <summary>macOS "Change Shortcut" turns into a listening control until a key is pressed.</summary>
    [ObservableProperty] public partial bool IsRecordingHotkey { get; private set; }
    public string ChangeShortcutLabel => IsRecordingHotkey ? "Cancel key capture" : "Press shortcut keys…";

    partial void OnIsRecordingHotkeyChanged(bool value)
    {
        OnPropertyChanged(nameof(ChangeShortcutLabel));
        RefreshHeading();
        // Pressing the current shortcut must record it, not start a dictation.
        _dictation.PauseHotkey(value);
    }

    [RelayCommand]
    private void ToggleHotkeyRecording()
    {
        IsRecordingHotkey = !IsRecordingHotkey;
        if (IsRecordingHotkey) ApplyStatus("");
    }

    public void CancelHotkeyRecording() => IsRecordingHotkey = false;

    /// <summary>A key the recorder captured becomes the shortcut and is checked straight away.</summary>
    public void ApplyRecordedHotkey(string gesture)
    {
        IsRecordingHotkey = false;
        try
        {
            SelectedHotkey = HotkeyGestureParser.Parse(gesture).DisplayName;
        }
        catch (Exception exception)
        {
            ApplyStatus(exception.Message, isError: true);
            return;
        }
        CheckHotkey();
    }

    /// <summary>The dictation test's prompt under the result box, as macOS words it.</summary>
    [ObservableProperty] public partial string PipelineHint { get; private set; } = "";
    public IReadOnlyList<OnboardingModelChoice> OtherModelChoices { get; }
    [ObservableProperty] public partial bool ShowOtherModels { get; set; }
    public string OtherModelsGlyph => ShowOtherModels ? "\uE70E" : "\uE70D";

    /// <summary>The transcript of the last setup dictation test, shown in the result box.</summary>
    [ObservableProperty] public partial string PipelineTranscript { get; private set; } = "";
    public bool HasPipelineTranscript => !string.IsNullOrWhiteSpace(PipelineTranscript);

    /// <summary>
    /// macOS primary button wording: "Download &amp; Continue" on the model step while the chosen model
    /// still needs downloading (the download keeps going on later steps), otherwise "Continue".
    /// </summary>
    public string NextLabel => Step == OnboardingSteps.Model && !SelectedModelReady ? "Download & Continue" : "Continue";

    private bool SelectedModelReady =>
        _modelRoles.Where(role => !role.IsLive).All(role => role.IsReady || role.IsBusy);

    /// <summary>Selecting a card sets the model for dictation and for meetings, as macOS does.</summary>
    [RelayCommand]
    private void SelectModelChoice(OnboardingModelChoice? choice)
    {
        if (choice is null) return;
        SelectedDictationModel = choice.Model;
        SelectedMeetingModel = choice.Model;
        RefreshModelChoiceSelection();
    }

    [RelayCommand]
    private void ToggleOtherModels() => ShowOtherModels = !ShowOtherModels;

    partial void OnShowOtherModelsChanged(bool value) => OnPropertyChanged(nameof(OtherModelsGlyph));

    partial void OnPipelineTranscriptChanged(string value) => OnPropertyChanged(nameof(HasPipelineTranscript));

    private void RefreshModelChoiceSelection()
    {
        var selectedId = SelectedDictationModel?.Id ?? _draft.DictationModelId;
        foreach (var choice in OtherModelChoices.Prepend(RecommendedModelChoice))
        {
            choice.IsSelected = choice.Model.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase);
        }

        OnPropertyChanged(nameof(NextLabel));
    }

    public bool CanContinue => OnboardingPresentation.CanContinue(Step, UserName, _progress.PipelineVerified, SummariesReady);

    public bool EverythingReady =>
        MicrophoneOk && _progress.ModelsVerified && (!UsesDictation || (_progress.HotkeyVerified && _progress.PipelineVerified));

    private OnboardingSecondaryAction SecondaryAction =>
        OnboardingPresentation.SecondaryAction(Step, _progress.PipelineVerified, EverythingReady);

    public bool ShowSecondaryAction => SecondaryAction != OnboardingSecondaryAction.None;
    public string SecondaryLabel => SecondaryAction == OnboardingSecondaryAction.Skip ? "Skip" : "Set up later";
    public string SecondaryName => SecondaryAction == OnboardingSecondaryAction.Skip ? "Skip this step" : "Pause setup and resume later";

    private void RefreshActions()
    {
        OnPropertyChanged(nameof(CanContinue));
        OnPropertyChanged(nameof(EverythingReady));
        OnPropertyChanged(nameof(ShowSecondaryAction));
        OnPropertyChanged(nameof(SecondaryLabel));
        OnPropertyChanged(nameof(SecondaryName));
    }

    private void RefreshHeading()
    {
        var definition = OnboardingStepCatalog.Get(Step);
        (Title, Description) = Step switch
        {
            OnboardingSteps.Shortcut => (definition.Title, OnboardingPresentation.ShortcutPrompt(SelectedHotkey, IsRecordingHotkey)),
            OnboardingSteps.Test => (definition.Title, OnboardingPresentation.TestPrompt(SelectedHotkey, PipelineModelLabel, _testModelReady, _modelRoles.Any(role => role.IsBusy))),
            OnboardingSteps.Ready => OnboardingPresentation.ReadyHeading(EverythingReady),
            _ => (definition.Title, definition.Description)
        };
    }

    public bool ShowName => Step == OnboardingSteps.Welcome;
    public bool ShowModels => Step == OnboardingSteps.Model;
    public bool ShowHotkey => Step == OnboardingSteps.Shortcut;
    public bool ShowMicrophone => Step == OnboardingSteps.Microphone;
    public bool ShowPipeline => Step == OnboardingSteps.Test;
    public bool ShowOptional => Step == OnboardingSteps.Summaries;
    public bool ShowReady => Step == OnboardingSteps.Ready;

    /// <summary>macOS "What will you use muesli for?": the answer decides which steps follow.</summary>
    public string UseCase { get; private set; } = OnboardingUseCases.Everything;
    public bool UsesDictation => OnboardingUseCases.IncludesDictation(UseCase);
    public bool UsesMeetings => OnboardingUseCases.IncludesMeetings(UseCase);
    public bool UsesEverything => UsesDictation && UsesMeetings;

    public IReadOnlyList<OnboardingUseCaseCard> UseCaseCards { get; } =
    [
        new(OnboardingUseCases.Dictation, "", "Dictation", "Paste into apps"),
        new(OnboardingUseCases.Meetings, "", "Meetings", "Notes and summaries"),
        new(OnboardingUseCases.Everything, "", "Everything", "All workflows")
    ];

    private void RefreshUseCaseCards()
    {
        foreach (var card in UseCaseCards)
        {
            card.IsSelected = card.Id switch
            {
                OnboardingUseCases.Dictation => UsesDictation,
                OnboardingUseCases.Meetings => UsesMeetings,
                _ => UsesEverything
            };
        }
    }

    [RelayCommand]
    private void ToggleUseCase(string? workflow)
    {
        var next = workflow == OnboardingUseCases.Everything
            ? OnboardingUseCases.Everything
            : OnboardingUseCases.Toggle(UseCase, workflow ?? "");
        if (next == UseCase) return;
        UseCase = next;
        _draft = _draft with { OnboardingUseCase = next };
        SaveDraft();
        Render();
    }
    /// <summary>
    /// A transcript from the test step proves the microphone captures speech, which is stronger
    /// evidence than the capture probe, so either one satisfies the microphone check.
    /// </summary>
    private bool MicrophoneOk => _progress.MicrophoneVerified || _progress.PipelineVerified;
    public bool MicrophoneReady => MicrophoneOk;
    public bool ModelsReady => _progress.ModelsVerified;
    public bool HotkeyReady => _progress.HotkeyVerified;
    public bool PipelineReady => _progress.PipelineVerified;

    // The Ready checklist names what to do next; the row takes you to that step.
    public string MicrophoneGateLabel => MicrophoneOk ? "ready" : "Test microphone";
    public string ModelsGateLabel => _progress.ModelsVerified ? "ready" : "Prepare model";
    public string HotkeyGateLabel => _progress.HotkeyVerified ? "ready" : "Set shortcut";
    public string PipelineGateLabel => _progress.PipelineVerified ? "passed" : "Run test";

    /// <summary>Jumps straight to a step from the Ready checklist instead of paging back.</summary>
    [RelayCommand]
    private void GoToStep(string? step)
    {
        if (!int.TryParse(step, out var target) || target < 0 || target > OnboardingProgress.LastStep) return;
        PersistDraft();
        CancelActiveOperations();
        _returnToReady = _progress.Step == OnboardingSteps.Ready && target != OnboardingSteps.Ready;
        _progress = _progress with { Step = target, LastStatus = "" };
        PersistProgress();
        Render();
    }

    /// <summary>
    /// P8-05: the live-dictation card used to open by repeating the step subtitle verbatim. These
    /// two read back the choices the test will actually use, so the card states the real
    /// configuration instead of restating the heading above it.
    /// </summary>
    public string PipelineMicrophoneLabel =>
        string.IsNullOrWhiteSpace(SelectedMicrophone)
            ? AudioCaptureService.SystemDefaultMicrophone
            : SelectedMicrophone;

    /// <inheritdoc cref="PipelineMicrophoneLabel" />
    public string PipelineModelLabel =>
        SelectedDictationModel?.DisplayName
        ?? (string.IsNullOrWhiteSpace(_draft.DictationModelId) ? "not selected" : _draft.DictationModelId);

    [RelayCommand]
    private void Back()
    {
        if (_progress.Step <= 0) return;
        PersistDraft();
        CancelActiveOperations();
        _returnToReady = false;
        var steps = OnboardingUseCases.Steps(UseCase).ToList();
        _progress = _progress with { Step = steps[Math.Max(steps.IndexOf(_progress.Step) - 1, 0)], LastStatus = "" };
        PersistProgress();
        Render();
    }

    [RelayCommand]
    private void Next()
    {
        if (_progress.Step >= OnboardingProgress.LastStep || !CanContinue) return;
        if (_progress.Step == OnboardingSteps.Shortcut && !ConfirmShortcut()) return;
        Advance();
    }

    private bool ConfirmShortcut()
    {
        CancelHotkeyRecording();
        if (!_progress.HotkeyVerified) CheckHotkey();
        return _progress.HotkeyVerified;
    }

    [RelayCommand]
    private void Secondary()
    {
        if (SecondaryAction == OnboardingSecondaryAction.SetUpLater) Skip();
        else if (SecondaryAction == OnboardingSecondaryAction.Skip) SkipStep();
    }

    private void SkipStep()
    {
        if (Step == OnboardingSteps.Summaries && !SummariesReady)
        {
            SelectedSummaryProvider = SummaryProviderDisclosure.For(SummaryProviderDisclosure.Local);
        }

        Advance();
    }

    private void Advance()
    {
        PersistDraft();
        if (_progress.Step == OnboardingSteps.Model && _activeModelOperation is null &&
            _modelRoles.FirstOrDefault(role => !role.IsLive && role.CanPrepare && !role.IsReady) is { } pending)
        {
            // Download & Continue: the app-scoped download keeps going on the next steps; the
            // sidebar and the model gate follow it.
            _ = PrepareModelCommand.ExecuteAsync(pending);
        }
        CancelActiveOperations();
        // A step opened from the Ready checklist returns there instead of walking the steps between.
        var steps = OnboardingUseCases.Steps(UseCase).ToList();
        var next = _returnToReady ? OnboardingSteps.Ready : steps[Math.Min(steps.IndexOf(_progress.Step) + 1, steps.Count - 1)];
        _returnToReady = false;
        _progress = _progress with { Step = next, LastStatus = "" };
        PersistProgress();
        Render();
    }

    private void Skip()
    {
        PersistDraft();
        CancelActiveOperations();
        _progress = _progress with { Deferred = true, LastStatus = "Setup paused. Resume anytime from About or the tray." };
        PersistProgress();
        Completed?.Invoke(this, false);
    }

    [RelayCommand]
    private async Task FinishAsync()
    {
        PersistDraft();
        if (!EverythingReady)
        {
            ApplyStatus("Complete each required check before finishing setup.", isError: true);
            return;
        }

        CancelActiveOperations();
        _progress = _progress with { Completed = true, Deferred = false, LastStatus = "Setup finished." };
        PersistProgress();
        var withMicrophone = WithMicrophone(_settings.Load(), _draft.MicrophoneName);
        var current = withMicrophone with
        {
            OnboardingCompleted = true,
            UserName = _draft.UserName,
            OnboardingUseCase = UseCase,
            DictationModelId = _draft.DictationModelId,
            FinalMeetingModelId = _draft.FinalMeetingModelId,
            LiveMeetingModelId = _draft.LiveMeetingModelId,
            Hotkey = _draft.Hotkey,
            StartAtLogin = StartAtLogin,
            ShowFloatingIndicator = ShowIndicator,
            IndicatorAnchor = _draft.IndicatorAnchor,
            MeetingSummaryProvider = SelectedSummaryProvider?.Id ?? _draft.MeetingSummaryProvider
        };
        _settings.Save(current);
        _dictation.PrepareMicrophone();
        if (IsStartupAvailable)
        {
            try { await _startup.SetEnabledAsync(StartAtLogin); }
            catch (Exception exception) { ApplyStatus(exception.Message, isError: true); }
        }
        _ = App.Telemetry?.OnboardingCompleted();
        Completed?.Invoke(this, true);
    }

    /// <summary>
    /// Step one of the microphone screen: a short capture, which is what makes Windows ask for
    /// access the first time. Hearing speech on the meter afterwards is the real test.
    /// </summary>
    [RelayCommand]
    private async Task AllowMicrophoneAsync()
    {
        IsBusy = true;
        try
        {
            var probe = await _microphone.ProbeAsync(ProbeMicrophoneName());
            var failure = probe.IsUsable ? "" : MicrophoneFailureText(probe.Failure);
            MicrophoneAccessGranted = probe.IsUsable;
            ApplyStatus(failure, isError: !probe.IsUsable);
            if (probe.IsUsable) StartMicrophoneMeter();
        }
        catch (Exception) { ApplyStatus(MicrophoneFailureText(MicrophoneProbeFailure.Unknown), isError: true); }
        finally { IsBusy = false; }
    }

    /// <summary>Access is granted (or was proven by a passed test): the live meter is showing.</summary>
    [ObservableProperty] public partial bool MicrophoneAccessGranted { get; private set; }

    /// <summary>The meter's fill, 0..1: the loudest recent buffer, falling back smoothly.</summary>
    [ObservableProperty] public partial double MicrophoneLevel { get; private set; }

    public string MicrophoneMeterHint => MicrophoneReady
        ? "Your microphone is working."
        : IsMeterRunning
            ? "Say something to check muesli can hear you."
            : "Check your microphone, then say something.";

    partial void OnMicrophoneAccessGrantedChanged(bool value)
    {
        OnPropertyChanged(nameof(MicrophoneMeterHint));
        OnPropertyChanged(nameof(ShowCheckMicrophone));
    }

    private const double SpeechLevel = 0.45;
    private const int SpeechBuffersToPass = 4;
    private MicrophoneLevelMonitor? _meter;
    private double _pendingLevel;
    private int _levelQueued;
    private int _speechBuffers;

    /// <summary>The live meter is listening; otherwise a granted microphone shows Check Microphone.</summary>
    [ObservableProperty] public partial bool IsMeterRunning { get; private set; }

    public bool ShowCheckMicrophone => MicrophoneAccessGranted && !IsMeterRunning;

    partial void OnIsMeterRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCheckMicrophone));
        OnPropertyChanged(nameof(MicrophoneMeterHint));
    }

    [RelayCommand]
    private void CheckMicrophone() => StartMicrophoneMeter();

    private void StartMicrophoneMeter()
    {
        StopMicrophoneMeter();
        var meter = new MicrophoneLevelMonitor();
        meter.LevelChanged += OnMeterLevel;
        meter.Failed += _ => App.UiDispatcher.TryEnqueue(() =>
        {
            StopMicrophoneMeter();
            ApplyStatus(MicrophoneFailureText(MicrophoneProbeFailure.Disconnected), isError: true);
        });
        try
        {
            meter.Start(ProbeMicrophoneName());
            IsMeterRunning = true;
            _meter = meter;
        }
        catch (Exception exception)
        {
            meter.Dispose();
            ApplyStatus(MicrophoneFailureText(WindowsMicrophoneAccessService.ClassifyFailure(exception)), isError: true);
        }
    }

    private void StopMicrophoneMeter()
    {
        _meter?.Dispose();
        _meter = null;
        _speechBuffers = 0;
        MicrophoneLevel = 0;
        IsMeterRunning = false;
    }

    /// <summary>Capture thread: keep the loudest level and post at most one UI update at a time.</summary>
    private void OnMeterLevel(double level)
    {
        lock (_meterGate) _pendingLevel = Math.Max(_pendingLevel, level);
        if (Interlocked.Exchange(ref _levelQueued, 1) == 0 && !App.UiDispatcher.TryEnqueue(ApplyMeterLevel))
        {
            Interlocked.Exchange(ref _levelQueued, 0);
        }
    }

    private readonly object _meterGate = new();

    private void ApplyMeterLevel()
    {
        Interlocked.Exchange(ref _levelQueued, 0);
        double level;
        lock (_meterGate)
        {
            level = _pendingLevel;
            _pendingLevel = 0;
        }
        if (_meter is null || _disposed) return;
        MicrophoneLevel = Math.Max(level, MicrophoneLevel * 0.8);
        if (level < SpeechLevel || _progress.MicrophoneVerified) return;
        if (++_speechBuffers < SpeechBuffersToPass) return;
        _progress = _progress with
        {
            MicrophoneVerified = true,
            VerifiedMicrophone = NormalizeMicrophone(SelectedMicrophone) ?? "",
            LastStatus = ""
        };
        PersistProgress();
        RefreshPermissionsFromProgress();
        NotifyReadyBindings();
        OnPropertyChanged(nameof(MicrophoneMeterHint));
    }

    [RelayCommand]
    private void OpenMicrophonePrivacy()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true });
            ApplyStatus("");
        }
        catch (Exception exception)
        {
            ApplyStatus(exception.Message, isError: true);
        }
    }

    [RelayCommand]
    private void OpenPermissionSettings(OnboardingPermissionItem? item)
    {
        if (item?.CanOpenSettings == true)
        {
            OpenMicrophonePrivacy();
        }
    }

    [RelayCommand]
    private void CheckHotkey()
    {
        try
        {
            var parsed = HotkeyGestureParser.Parse(SelectedHotkey);
            if (HotkeyGestureParser.IsEscape(parsed.VirtualKey))
            {
                _progress = _progress with { HotkeyVerified = false, VerifiedHotkey = "", LastStatus = "Escape is reserved for pausing setup." };
                ApplyStatus(_progress.LastStatus, isError: true);
                PersistProgress();
                NotifyReadyBindings();
                return;
            }

            var previous = _settings.Load();
            _settings.Save(previous with { Hotkey = parsed.DisplayName });
            var usable = false;
            try
            {
                _dictation.RegisterHotkey();
                usable = _dictation.IsHotkeyRegistered;
            }
            finally
            {
                if (!usable)
                {
                    _settings.Save(previous);
                    _dictation.RegisterHotkey();
                }
            }

            SelectedHotkey = parsed.DisplayName;
            _progress = _progress with
            {
                HotkeyVerified = usable,
                VerifiedHotkey = usable ? parsed.DisplayName : "",
                // "Shortcut ready" under the key cap says it worked; only Right Alt needs a word.
                LastStatus = !usable
                    ? "Windows reports this shortcut is currently in use. Choose another key."
                    : HotkeyGestureParser.IsRightAlt(parsed)
                        ? ShortcutsPageViewModel.AltGrNote.Trim()
                        : ""
            };
            ApplyStatus(_progress.LastStatus, isError: !usable);
        }
        catch (Exception exception)
        {
            _progress = _progress with { HotkeyVerified = false, LastStatus = exception.Message };
            ApplyStatus(exception.Message, isError: true);
        }
        PersistProgress();
        NotifyReadyBindings();
    }

    /// <summary>The shortcut went down on the test step: the microphone is open.</summary>
    private void OnTestListening()
    {
        IsPipelineRunning = true;
        ApplyStatus("");
        RefreshPipelineHint();
    }

    /// <summary>The shortcut came up and the test was transcribed; nothing was saved or pasted.</summary>
    private void OnTestCaptured(string text)
    {
        var passed = !string.IsNullOrWhiteSpace(text);
        IsPipelineRunning = false;
        _progress = _progress with
        {
            PipelineVerified = passed || _progress.PipelineVerified,
            MicrophoneVerified = passed || _progress.MicrophoneVerified,
            VerifiedMicrophone = passed ? NormalizeMicrophone(SelectedMicrophone) ?? "" : _progress.VerifiedMicrophone,
            LastStatus = passed ? "" : "No speech detected. Hold the shortcut and try again."
        };
        PersistProgress();
        if (passed) PipelineTranscript = text.Trim();
        ApplyStatus(_progress.LastStatus, isError: !passed);
        RefreshPipelineHint();
        NotifyReadyBindings();
    }

    private void OnTestFailed(string message)
    {
        IsPipelineRunning = false;
        ApplyStatus(message, isError: true);
        RefreshPipelineHint();
    }

    /// <summary>macOS keeps the dictation test disabled until the model is downloaded and ready.</summary>
    public bool TestModelReady => _testModelReady;

    public bool ShowTestDownload => !_testModelReady && !_modelRoles.Any(role => role.ShowState);

    [RelayCommand]
    private async Task DownloadTestModelAsync() =>
        await PrepareModelAsync(_modelRoles.FirstOrDefault(role => !role.IsLive && !role.IsReady));

    private void RefreshPipelineHint() =>
        PipelineHint = IsPipelineRunning ? "Listening… release to finish" : "Hold to start";

    /// <summary>
    /// The meter opens the microphone only from a press (Allow or Check Microphone), never by
    /// arriving on the step, and stops as soon as the step is left.
    /// </summary>
    private void UpdateMicrophoneMeter()
    {
        if (_meter is not null && (Step != OnboardingSteps.Microphone || _disposed)) StopMicrophoneMeter();
    }

    /// <summary>
    /// Arms the shortcut for the test while its step is showing. Registering here also covers a
    /// shortcut chosen before the hook was installed, and one changed on a Back trip.
    /// </summary>
    private void UpdateTestArming()
    {
        var armed = Step == OnboardingSteps.Test && !_disposed;
        if (armed && !_testArmed)
        {
            _dictation.RegisterHotkey();
            if (!_dictation.IsHotkeyRegistered)
            {
                ApplyStatus($"{SelectedHotkey} is not listening: {_dictation.Status}. Go back and choose another key.", isError: true);
            }
        }
        _testArmed = armed;
        RefreshPipelineHint();
    }

    [RelayCommand]
    private async Task PrepareModelAsync(OnboardingModelRoleItem? item) =>
        await RunModelOperationAsync(item, "Prepare", (role, progress, token) =>
            role.IsLive
                ? _liveLifecycle.PrepareAsync(role.Id, progress, token)
                : _models.PrepareAsync(role.Id, progress, token));

    [RelayCommand]
    private async Task VerifyModelAsync(OnboardingModelRoleItem? item) =>
        await RunModelOperationAsync(item, "Verify", (role, progress, token) =>
            role.IsLive
                ? _liveLifecycle.VerifyAsync(role.Id, progress, token)
                : _models.VerifyAsync(role.Id, progress, token));

    [RelayCommand]
    private async Task RetryModelAsync(OnboardingModelRoleItem? item) =>
        await RunModelOperationAsync(item, "Retry", (role, progress, token) =>
            role.IsLive
                ? _liveLifecycle.RetryAsync(role.Id, token)
                : _models.RetryAsync(role.Id, token));

    [RelayCommand]
    private void CancelModel(OnboardingModelRoleItem? item)
    {
        if (item is null) return;
        if (item.IsLive) _liveLifecycle.Cancel(item.Id);
        else _models.Cancel(item.Id);
        item.StatusText = "Pausing…";
        item.NotifyProgressBindings();
    }

    [RelayCommand]
    private void OpenSummaryProviderSettings()
    {
        PersistDraft();
        if (App.Window is MainWindow mainWindow)
        {
            mainWindow.ShowDashboard("settings");
            ApplyStatus("Set up the provider in Settings, then come back here.");
        }
        else
        {
            ApplyStatus("Add summary keys in Settings.");
        }
    }

    private static string MicrophoneFailureText(MicrophoneProbeFailure failure) => failure switch
    {
        MicrophoneProbeFailure.Denied => "Windows is blocking the microphone. Allow it in Settings, then test again.",
        MicrophoneProbeFailure.NoEndpoint => "No microphone found. Connect one, then test again.",
        MicrophoneProbeFailure.Busy => "Another app is using the microphone. Close it, then test again.",
        MicrophoneProbeFailure.Disconnected => "The microphone was disconnected. Reconnect it, then test again.",
        _ => "muesli couldn't hear your microphone. Check it's connected, then test again."
    };

    public event EventHandler<bool>? Completed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelActiveOperations();
        _models.ModelChanged -= OnOfflineModelChanged;
        _liveLifecycle.ModelChanged -= OnLiveModelChanged;
        _liveLifecycle.Dispose();
        _testArmed = false;
        _dictation.RouteHotkeyToTest(null);
        if (IsRecordingHotkey) _dictation.PauseHotkey(false);
        StopMicrophoneMeter();
        StopReadyNotice();
    }

    partial void OnSelectedMicrophoneChanged(string? value)
    {
        if (_isRendering) return;
        ApplySelectionChange(WithMicrophone(_draft, value));
        if (_meter is not null) StartMicrophoneMeter();
    }

    partial void OnSelectedDictationModelChanged(TranscriptionModelDefinition? value)
    {
        if (_isRendering || value is null) return;
        ApplySelectionChange(_draft with { DictationModelId = value.Id });
    }

    partial void OnSelectedMeetingModelChanged(TranscriptionModelDefinition? value)
    {
        if (_isRendering || value is null) return;
        ApplySelectionChange(_draft with { FinalMeetingModelId = value.Id });
    }

    partial void OnSelectedLiveModelChanged(OnboardingLiveChoice value)
    {
        if (_isRendering) return;
        ApplySelectionChange(_draft with { LiveMeetingModelId = value.Id });
    }

    partial void OnSelectedHotkeyChanged(string value)
    {
        RefreshShortcutKeys();
        if (_isRendering || string.IsNullOrWhiteSpace(value)) return;
        ApplySelectionChange(_draft with { Hotkey = value });
    }

    partial void OnSelectedSummaryProviderChanged(SummaryProviderInfo? value)
    {
        if (_isRendering || value is null) return;
        _draft = _draft with { MeetingSummaryProvider = value.Id };
        SaveDraft();
        OnPropertyChanged(nameof(SummaryDisclosure));
        RefreshCloudKeyStatus();
    }

    partial void OnStartAtLoginChanged(bool value)
    {
        if (_isRendering) return;
        _draft = _draft with { StartAtLogin = value };
        SaveDraft();
    }

    partial void OnShowIndicatorChanged(bool value)
    {
        if (_isRendering) return;
        _draft = _draft with { ShowFloatingIndicator = value };
        SaveDraft();
    }

    partial void OnUserNameChanged(string value)
    {
        RefreshActions();
        if (_isRendering) return;
        _draft = _draft with { UserName = value.Trim() };
        SaveDraft();
    }

    private void ApplyDraftToFields()
    {
        _isRendering = true;
        try
        {
            UserName = _draft.UserName;
            SelectedMicrophone = string.IsNullOrWhiteSpace(_draft.MicrophoneName)
                ? AudioCaptureService.SystemDefaultMicrophone
                : _draft.MicrophoneName;
            if (!Microphones.Contains(SelectedMicrophone, StringComparer.OrdinalIgnoreCase))
            {
                Microphones = Microphones.Append(SelectedMicrophone).ToList();
            }
            SelectedDictationModel = TranscriptionModelCatalog.Get(_draft.DictationModelId);
            SelectedMeetingModel = TranscriptionModelCatalog.Get(_draft.FinalMeetingModelId);
            SelectedLiveModel = LiveModels.FirstOrDefault(choice => string.Equals(choice.Id, _draft.LiveMeetingModelId, StringComparison.OrdinalIgnoreCase))
                ?? OnboardingLiveChoice.Off;
            SelectedHotkey = string.IsNullOrWhiteSpace(_draft.Hotkey) ? "F8" : _draft.Hotkey;
            SelectedSummaryProvider = SummaryProviderDisclosure.For(_draft.MeetingSummaryProvider);
            StartAtLogin = _draft.StartAtLogin;
            ShowIndicator = _draft.ShowFloatingIndicator;
            RefreshCloudKeyStatus();
        }
        finally { _isRendering = false; }
    }

    private void PersistDraft()
    {
        _draft = WithMicrophone(_draft, SelectedMicrophone) with
        {
            UserName = UserName.Trim(),
            OnboardingUseCase = UseCase,
            DictationModelId = SelectedDictationModel?.Id ?? _draft.DictationModelId,
            FinalMeetingModelId = SelectedMeetingModel?.Id ?? _draft.FinalMeetingModelId,
            LiveMeetingModelId = SelectedLiveModel.Id,
            Hotkey = SelectedHotkey,
            StartAtLogin = StartAtLogin,
            ShowFloatingIndicator = ShowIndicator,
            IndicatorAnchor = _draft.IndicatorAnchor,
            MeetingSummaryProvider = SelectedSummaryProvider?.Id ?? _draft.MeetingSummaryProvider
        };
        SaveDraft();
    }

    /// <summary>
    /// Saves the setup draft. The draft was copied when setup opened, so the analytics choice is
    /// re-read first: an opt-out made in Settings while setup is open must never be undone here.
    /// </summary>
    private void SaveDraft()
    {
        _draft = _draft with { ShareUsageAnalytics = _settings.Load().ShareUsageAnalytics };
        _settings.Save(_draft);
    }

    private void PersistProgress() => _progressStore.Save(_progress);

    private void Render()
    {
        // Only the steps this use case needs are shown, counted and dotted (macOS orderedSteps).
        _progress = _progress with { Step = OnboardingUseCases.Normalize(_progress.Step, UseCase) };
        Step = _progress.Step;
        var steps = OnboardingUseCases.Steps(UseCase).ToList();
        var position = steps.IndexOf(Step);
        StepLabel = $"SETUP · {position + 1} OF {steps.Count}";
        RefreshHeading();
        Status = _progress.LastStatus;
        StatusIsError = LooksLikeError(Status);
        CanGoBack = position > 0;
        CanGoNext = Step < OnboardingProgress.LastStep;
        CanFinish = Step == OnboardingProgress.LastStep;
        StepNavItems = steps
            .Select((step, index) => new OnboardingStepNavItem(
                step,
                $"{index + 1}",
                OnboardingStepCatalog.Get(step).Title,
                step == Step,
                index < position))
            .ToList();
        OnPropertyChanged(nameof(UsesDictation));
        OnPropertyChanged(nameof(UsesMeetings));
        OnPropertyChanged(nameof(UsesEverything));
        RefreshUseCaseCards();
        RefreshShortcutKeys();
        RefreshPermissionsFromProgress();
        RefreshModelRoles();
        RefreshCloudKeyStatus();
        OnPropertyChanged(nameof(ShowName));
        OnPropertyChanged(nameof(ShowMicrophone));
        OnPropertyChanged(nameof(ShowModels));
        OnPropertyChanged(nameof(ShowHotkey));
        OnPropertyChanged(nameof(ShowPipeline));
        OnPropertyChanged(nameof(ShowOptional));
        OnPropertyChanged(nameof(ShowReady));
        OnPropertyChanged(nameof(ShowStatus));
        OnPropertyChanged(nameof(ShowStatusError));
        OnPropertyChanged(nameof(ShowStatusInfo));
        OnPropertyChanged(nameof(ShowStartupNotice));
        RefreshModelChoiceSelection();
        OnPropertyChanged(nameof(ProgressValue));
        UpdateTestArming();
        UpdateMicrophoneMeter();
        OnPropertyChanged(nameof(SummaryDisclosure));
        NotifyReadyBindings();
    }

    private void NotifyReadyBindings()
    {
        OnPropertyChanged(nameof(MicrophoneReady));
        OnPropertyChanged(nameof(MicrophoneMeterHint));
        OnPropertyChanged(nameof(ModelsReady));
        OnPropertyChanged(nameof(HotkeyReady));
        OnPropertyChanged(nameof(PipelineReady));
        OnPropertyChanged(nameof(MicrophoneGateLabel));
        OnPropertyChanged(nameof(ModelsGateLabel));
        OnPropertyChanged(nameof(HotkeyGateLabel));
        OnPropertyChanged(nameof(PipelineGateLabel));
        OnPropertyChanged(nameof(PipelineMicrophoneLabel));
        OnPropertyChanged(nameof(PipelineModelLabel));
        RefreshHeading();
        RefreshActions();
    }

    private void ApplySelectionChange(MuesliSettings draft)
    {
        var before = ToSelection(_draft);
        var after = ToSelection(draft);
        if (before == after) return;
        _draft = draft;
        SaveDraft();
        _progress = OnboardingProgressReconciler.InvalidateForSelectionChange(_progress, before, after) with { LastStatus = "" };
        PersistProgress();
        RefreshModelRoles();
        ApplyStatus("");
        NotifyReadyBindings();
    }

    private static OnboardingSelection ToSelection(MuesliSettings draft) =>
        new(draft.MicrophoneName, draft.DictationModelId, draft.FinalMeetingModelId, draft.LiveMeetingModelId, draft.Hotkey);

    private void RefreshModelRoles()
    {
        // One catalog snapshot per refresh. Each snapshot set reads settings and probes the model
        // cache on disk, so resolving it per role (and again per gate check) multiplied the cost of
        // every refresh and starved the UI thread during downloads.
        var offline = OfflineSnapshotsById();
        var desired = SelectedModelRoles().ToList();
        for (var index = _modelRoles.Count - 1; index >= 0; index--)
        {
            var existing = _modelRoles[index];
            if (!desired.Any(role => role.Id.Equals(existing.Id, StringComparison.OrdinalIgnoreCase) && role.Live == existing.IsLive))
            {
                _modelRoles.RemoveAt(index);
            }
        }

        foreach (var role in desired)
        {
            var item = _modelRoles.FirstOrDefault(existing =>
                existing.Id.Equals(role.Id, StringComparison.OrdinalIgnoreCase) && existing.IsLive == role.Live);
            if (item is null)
            {
                item = new OnboardingModelRoleItem(role.Role, role.Id, role.Live);
                _modelRoles.Add(item);
            }

            ApplySnapshot(item, offline);
        }

        RefreshCurrentModelGate(announce: false, offline);
        var dictationId = SelectedDictationModel?.Id ?? _draft.DictationModelId;
        _testModelReady = offline.TryGetValue(dictationId, out var dictation) &&
            dictation.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
        OnPropertyChanged(nameof(TestModelReady));
        OnPropertyChanged(nameof(ShowTestDownload));
        RefreshPipelineHint();
        RefreshHeading();
        RefreshModelBanner();
        OnPropertyChanged(nameof(NextLabel));
    }

    private Dictionary<string, TranscriptionModelSnapshot> OfflineSnapshotsById() =>
        _models.Snapshots().ToDictionary(entry => entry.Model.Id, StringComparer.OrdinalIgnoreCase);

    private IEnumerable<(string Id, bool Live, string Role)> SelectedModelRoles()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dictationId = SelectedDictationModel?.Id ?? _draft.DictationModelId;
        var meetingId = SelectedMeetingModel?.Id ?? _draft.FinalMeetingModelId;
        var liveId = SelectedLiveModel?.Id;
        if (ids.Add(dictationId)) yield return (dictationId, false, "Dictation");
        if (ids.Add(meetingId)) yield return (meetingId, false, "Final meeting/import");
        if (!string.IsNullOrWhiteSpace(liveId) && ids.Add($"live:{liveId}"))
            yield return (liveId!, true, "Live preview");
    }

    private void ApplySnapshot(OnboardingModelRoleItem item) => ApplySnapshot(item, OfflineSnapshotsById());

    private void ApplySnapshot(OnboardingModelRoleItem item, IReadOnlyDictionary<string, TranscriptionModelSnapshot> offline)
    {
        if (item.IsLive)
        {
            var snapshot = _liveLifecycle.Snapshot(item.Id);
            item.Heading = $"{item.Role}: {snapshot.Model.PickerLabel}";
            item.StatusText = snapshot.StatusText;
            item.IsBusy = snapshot.IsBusy || (_activeModelOperation?.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) == true && _activeModelOperation?.Live == true);
            item.IsReady = snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
            item.CanPrepare = snapshot.CanPrepare && _activeModelOperation is null;
            item.CanVerify = snapshot.CanVerify && _activeModelOperation is null;
            item.CanRetry = snapshot.CanRetry && _activeModelOperation is null;
            item.CanCancel = snapshot.CanCancel || (_activeModelOperation?.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) == true && _activeModelOperation?.Live == true);
            if (!item.IsBusy) item.ProgressPercent = null;
        }
        else
        {
            var snapshot = offline[item.Id];
            item.Heading = $"{item.Role}: {snapshot.Model.PickerLabel}";
            item.StatusText = (snapshot.IsBusy ? DownloadText(item, snapshot.Download) : null) ?? snapshot.StatusText;
            item.IsBusy = snapshot.IsBusy || (_activeModelOperation?.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) == true && _activeModelOperation?.Live == false);
            item.IsPaused = !item.IsBusy && snapshot.Download?.Phase == ModelDownloadPhase.Paused;
            item.IsReady = snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
            item.CanPrepare = snapshot.CanPrepare && _activeModelOperation is null;
            item.CanVerify = snapshot.CanVerify && _activeModelOperation is null;
            item.CanRetry = snapshot.CanRetry && _activeModelOperation is null;
            item.CanCancel = snapshot.CanCancel || (_activeModelOperation?.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) == true && _activeModelOperation?.Live == false);
            item.ProgressPercent = item.IsBusy && snapshot.Download?.Fraction is { } fraction ? (int)Math.Round(fraction * 100) : null;
        }

        item.NotifyProgressBindings();
    }

    private void RefreshCurrentModelGate(bool announce) => RefreshCurrentModelGate(announce, OfflineSnapshotsById());

    private void RefreshCurrentModelGate(bool announce, IReadOnlyDictionary<string, TranscriptionModelSnapshot> offline)
    {
        var roles = SelectedModelRoles().ToList();
        var ready = roles.Count > 0 && roles.All(role => role.Live ? LiveReady(role.Id) : OfflineReady(role.Id, offline));
        _progress = _progress with
        {
            ModelsVerified = ready,
            VerifiedDictationModelId = ready ? SelectedDictationModel?.Id ?? "" : "",
            VerifiedFinalModelId = ready ? SelectedMeetingModel?.Id ?? "" : "",
            VerifiedLiveModelId = ready ? SelectedLiveModel?.Id : null,
            LastStatus = announce
                ? ready
                    ? ""
                    : "The selected model isn't ready yet."
                : _progress.LastStatus
        };
        PersistProgress();
        NotifyReadyBindings();
    }

    private static bool OfflineReady(string id, IReadOnlyDictionary<string, TranscriptionModelSnapshot> offline) =>
        offline.TryGetValue(id, out var snapshot) &&
        snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;

    private bool LiveReady(string id)
    {
        var snapshot = _liveLifecycle.Snapshot(id);
        return snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
    }

    private async Task RunModelOperationAsync(
        OnboardingModelRoleItem? item,
        string action,
        Func<OnboardingModelRoleItem, IProgress<ModelDownloadProgress>, CancellationToken, Task> operation)
    {
        if (item is null) return;
        if (_activeModelOperation is not null)
        {
            ApplyStatus("Another download is already running. Wait for it to finish.", isError: true);
            return;
        }

        PersistDraft();
        _activeModelOperation = (item.Id, item.IsLive);
        IsBusy = true;
        item.IsBusy = true;
        item.CanPrepare = item.CanVerify = item.CanRetry = false;
        item.CanCancel = true;
        item.NotifyProgressBindings();
        RefreshModelRoles();
        var progress = new Progress<ModelDownloadProgress>(value =>
        {
            App.UiDispatcher.TryEnqueue(() =>
            {
                if (_disposed) return;
                var text = DownloadText(item, value.Snapshot) ?? value.DisplayText;
                item.StatusText = text;
                item.ProgressPercent = value.Snapshot?.Fraction is { } fraction ? (int)Math.Round(fraction * 100) : value.Percent;
                item.IsBusy = true;
                item.NotifyProgressBindings();
                RefreshModelBanner();
            });
        });
        var failure = "";
        try
        {
            await operation(item, progress, CancellationToken.None);
            if (!_disposed)
            {
                RefreshCurrentModelGate(announce: true);
                ApplySnapshot(item);
                if (!item.IsReady) failure = item.StatusText;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            failure = exception.Message;
        }
        finally
        {
            _activeModelOperation = null;
            // A download started here may finish after setup has closed; the window is gone by then.
            if (!_disposed)
            {
                IsBusy = false;
                RefreshModelRoles();
                PersistProgress();
                if (failure.Length > 0 && !item.ShowState) ApplyStatus(failure, isError: true);
            }
        }
    }

    /// <summary>"Downloading Parakeet v3 · 42% · ~4m 05s left" while bytes are moving; null otherwise.</summary>
    private static string? DownloadText(OnboardingModelRoleItem item, ModelDownloadSnapshot? download) =>
        download is { Phase: ModelDownloadPhase.Downloading }
            ? ModelDownloadFormatting.Compact(ModelName(item), download)
            : null;

    // Live models are not in the transcription catalog; their heading already carries the picker label.
    private static string ModelName(OnboardingModelRoleItem item) =>
        !item.IsLive && TranscriptionModelCatalog.TryGet(item.Id, out var model)
            ? model.DisplayName
            : item.Heading is { } heading && heading.IndexOf(": ", StringComparison.Ordinal) is var split and >= 0
                ? heading[(split + 2)..]
                : item.Id;

    private void RefreshPermissionsFromProgress()
    {
        RefreshPermissions(
            microphoneChecked: MicrophoneOk,
            microphoneGranted: MicrophoneOk,
            MicrophoneOk ? "Ready" : "Not tested",
            "");
    }

    private void RefreshPermissions(bool microphoneChecked, bool microphoneGranted, string microphoneStatus, string microphoneHelp)
    {
        var rows = WindowsPermissionStatus.Build(microphoneChecked, microphoneGranted, microphoneStatus, microphoneHelp);
        Permissions = rows.Select((row, index) => new OnboardingPermissionItem(
            row.Name,
            row.Status,
            row.Granted,
            row.Help,
            CanOpenSettings: string.Equals(row.Name, "Microphone", StringComparison.OrdinalIgnoreCase),
            IsLast: index == rows.Count - 1)).ToList();
    }

    private void RefreshCloudKeyStatus()
    {
        RefreshProviderSetup();
        var current = _settings.Load();
        var keys = new[]
        {
            string.IsNullOrWhiteSpace(current.ResolvedOpenAIApiKey) ? null : "OpenAI",
            string.IsNullOrWhiteSpace(current.ResolvedOpenRouterApiKey) ? null : "OpenRouter"
        }.OfType<string>().ToList();
        CloudKeyStatus = keys.Count == 0
            ? "This provider's server address and model are set in Settings."
            : $"{string.Join(" and ", keys)} key added.";
    }

    private async Task RefreshStartupAvailabilityAsync()
    {
        try
        {
            StartAtLogin = await _startup.IsEnabledAsync();
            IsStartupAvailable = true;
            StartupAvailabilityNotice = "";
        }
        catch (Exception exception)
        {
            IsStartupAvailable = false;
            StartAtLogin = false;
            StartupAvailabilityNotice =
                "Launch at sign-in is unavailable: this build is running without package identity, " +
                $"so the Windows startup task cannot be read ({exception.GetType().Name}). " +
                "Install the packaged build to manage it here.";
        }
        OnPropertyChanged(nameof(ShowStartupNotice));
    }

    private void ApplyStatus(string message, bool isError = false)
    {
        Status = message;
        StatusIsError = isError || LooksLikeError(message);
        OnPropertyChanged(nameof(ShowStatus));
        OnPropertyChanged(nameof(ShowStatusError));
        OnPropertyChanged(nameof(ShowStatusInfo));
    }

    private static bool LooksLikeError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        return message.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("error", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("not ready", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("in use", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("could not", StringComparison.OrdinalIgnoreCase);
    }

    private string? ProbeMicrophoneName()
    {
        var selected = SelectedMicrophone;
        if (string.IsNullOrWhiteSpace(selected) ||
            selected.Equals("Automatic", StringComparison.OrdinalIgnoreCase) ||
            selected.Equals(AudioCaptureService.SystemDefaultMicrophone, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return selected;
    }

    /// <summary>The dictation microphone setup chose, and the meeting one with it when meetings follow.</summary>
    private MuesliSettings WithMicrophone(MuesliSettings settings, string? choice)
    {
        // Setup links to the live Settings page. A meeting microphone chosen there since setup last
        // wrote one is the user's own choice: stop following and keep it.
        var saved = _settings.Load().MeetingMicrophoneName ?? "";
        if (_meetingsFollowDictation && !string.Equals(saved, _followedMeetingMicrophone, StringComparison.OrdinalIgnoreCase))
            _meetingsFollowDictation = false;
        if (!_meetingsFollowDictation)
            return settings with { MicrophoneName = NormalizeMicrophone(choice), MeetingMicrophoneName = saved };

        var microphone = NormalizeMicrophone(choice);
        _followedMeetingMicrophone = microphone ?? "";
        return settings with { MicrophoneName = microphone, MeetingMicrophoneName = _followedMeetingMicrophone };
    }

    private static string? NormalizeMicrophone(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            name.Equals("Automatic", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(AudioCaptureService.SystemDefaultMicrophone, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return name;
    }

    /// <summary>
    /// Stops work owned by setup when the user moves on. Dictation and meeting model downloads run in
    /// the app-scoped lifecycle and keep going (macOS "Download &amp; Continue"): the sidebar shows
    /// their progress, and the model gate updates when they finish. Only the live model, whose
    /// lifecycle belongs to this window, and the pipeline test are cancelled.
    /// </summary>
    private void CancelActiveOperations()
    {
        CancelProviderSignIns();
        if (_activeModelOperation is { Live: true } active)
        {
            _liveLifecycle.Cancel(active.Id);
            _activeModelOperation = null;
        }

        if (IsPipelineRunning)
        {
            _ = _dictation.CancelAsync();
            IsPipelineRunning = false;
        }
    }

    private void OnOfflineModelChanged(object? sender, string modelId) => QueueModelRolesRefresh();

    private void OnLiveModelChanged(object? sender, string modelId) => QueueModelRolesRefresh();

    /// <summary>
    /// Model lifecycle events fire for every download/verification progress tick, often from a
    /// worker thread. Queuing one full refresh per event let the dispatcher backlog grow faster
    /// than it drained, which froze onboarding. Coalesce: at most one refresh is ever queued, and it
    /// reads the latest state when it runs, so no update is lost.
    /// </summary>
    private void QueueModelRolesRefresh()
    {
        if (Interlocked.Exchange(ref _modelRolesRefreshQueued, 1) != 0) return;
        if (!App.UiDispatcher.TryEnqueue(RunQueuedModelRolesRefresh))
        {
            Interlocked.Exchange(ref _modelRolesRefreshQueued, 0);
        }
    }

    private void RunQueuedModelRolesRefresh()
    {
        // Clear first so an event raised during the refresh schedules a follow-up pass.
        Interlocked.Exchange(ref _modelRolesRefreshQueued, 0);
        if (_disposed) return;
        RefreshModelRoles();
    }
}
