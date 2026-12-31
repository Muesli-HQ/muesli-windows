using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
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
    [ObservableProperty] public partial int? ProgressPercent { get; set; }

    public bool CanResume => CanPrepare && !CanRetry && !IsReady &&
        StatusText == TranscriptionModelLifecycleService.PausedDetail;
    public bool ShowTransfer => IsBusy || CanRetry || CanResume;
    public double ProgressValue => ProgressPercent ?? 0;
    public bool IsProgressIndeterminate => IsBusy && ProgressPercent is null;
    public string ProgressLabel => ProgressPercent is int value ? $"{value}%" : StatusText;
    public bool HasActions => CanPrepare || CanVerify || CanRetry || CanCancel;
    public string AccessibleName => $"{Role} model {Id}. {StatusText}";

    public void NotifyProgressBindings()
    {
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(ShowTransfer));
        OnPropertyChanged(nameof(ProgressValue));
        OnPropertyChanged(nameof(IsProgressIndeterminate));
        OnPropertyChanged(nameof(ProgressLabel));
        OnPropertyChanged(nameof(HasActions));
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
    private readonly OnboardingDraft _draft;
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
        OnboardingProgressStore progressStore,
        SetupImportViewModel import)
    {
        _settings = settings;
        _startup = startup;
        _dictation = dictation;
        _models = models;
        _progressStore = progressStore;
        Import = import;
        Import.PropertyChanged += OnImportChanged;
        _draft = new OnboardingDraft(settings.Load());
        // Setup asks for one microphone. Meetings follow it unless Settings had already given them
        // their own; decided once here, because every step saves the draft as it goes.
        _meetingsFollowDictation = string.Equals(
            MicrophoneChoices.Normalize(_draft.Current.MeetingMicrophoneName) ?? "",
            MicrophoneChoices.Normalize(_draft.Current.MicrophoneName) ?? "",
            StringComparison.OrdinalIgnoreCase);
        _followedMeetingMicrophone = _draft.Current.MeetingMicrophoneName ?? "";
        UseCase = OnboardingUseCases.Resolve(_draft.Current.OnboardingUseCase);
        _progress = progressStore.Load();
        _liveLifecycle = new StreamingModelLifecycleService(
            () => SelectedLiveModel?.Id,
            _ => Task.CompletedTask);
        _models.ModelChanged += OnOfflineModelChanged;
        _models.MeetingSpeakers.Changed += QueueModelRolesRefresh;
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
        RecommendedModelChoice = new OnboardingModelChoice(TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.RecommendedModelId), isRecommended: true);
        OtherModelChoices = TranscriptionModelCatalog.Models
            .Where(model => !model.Id.Equals(TranscriptionModelCatalog.RecommendedModelId, StringComparison.OrdinalIgnoreCase))
            // Each TinyASR language is a model. Setup offers one of them, and the Models page the rest.
            .Where(model => model.Kind != NativeAsrModelKind.TinyAsr ||
                model.Id == TranscriptionModelCatalog.TinyAsrDefaultModelId || model.Id == _draft.Current.DictationModelId)
            .Select(model => new OnboardingModelChoice(model, isRecommended: false))
            .ToList();
        LiveModels = [OnboardingLiveChoice.Off, .. StreamingModelCatalog.Models.Select(model => new OnboardingLiveChoice(model.Id, model.PickerLabel))];
        SummaryProviders = SummaryProviderDisclosure.Available;

        ApplyDraftToFields();
        var startupSnapshots = OfflineSnapshotsById();
        _progress = OnboardingProgressReconciler.Reconcile(
            _progress,
            OnboardingDraft.SelectionOf(_draft.Current),
            id => OfflineReady(id, startupSnapshots),
            id => LiveReady(id));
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
        PersistProgress();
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
    [ObservableProperty] public partial string SelectedHotkey { get; private set; } = "F8";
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
    public int StepCount => SetupSteps.Count;
    public int ProgressMaximum => OnboardingProgress.LastStep;
    public double ProgressValue => Step;
    public string SummaryDisclosure => SummaryProviderDisclosure.DisclosureFor(SelectedSummaryProvider?.Id, _draft.Current.OllamaEndpoint, _draft.Current.LmStudioEndpoint,
        _draft.Current.CustomLlmEndpoint, _draft.Current.OllamaModel);
    public bool ShowStartupNotice => !IsStartupAvailable && !string.IsNullOrWhiteSpace(StartupAvailabilityNotice);
    public bool ShowStatus => !string.IsNullOrWhiteSpace(Status);
    public bool ShowStatusError => ShowStatus && StatusIsError;
    public bool ShowStatusInfo => ShowStatus && !StatusIsError;

    /// <summary>macOS model step: the recommended card, then "Other models" behind a disclosure.</summary>
    public OnboardingModelChoice RecommendedModelChoice { get; }
    // Keep the current model in view when the other models are collapsed.
    public IReadOnlyList<OnboardingModelChoice> FeaturedModelChoices => ShowOtherModels
        ? [RecommendedModelChoice]
        : [RecommendedModelChoice, .. OtherModelChoices.Where(model => model.IsSelected)];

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
    public string NextLabel => Step == OnboardingSteps.Model && !SelectedModelReady ? "Download & Continue"
        : ShowImport && Import.WouldSkip ? "Skip import" : "Continue";

    private SpeakerSetupState _speakers;
    private bool SpeakersReady => _speakers is SpeakerSetupState.NotRequired or SpeakerSetupState.Ready;
    public bool PreparingSpeakers => _speakers == SpeakerSetupState.Preparing;
    // After restarting the app, an interrupted setup can resume beyond the model step.
    public bool ShowSpeakerTransfer => (_speakers == SpeakerSetupState.Missing && Step > OnboardingSteps.Model)
        || PreparingSpeakers || _speakers is SpeakerSetupState.Paused
        or SpeakerSetupState.Failed or SpeakerSetupState.Unavailable;
    public bool CanChangeSpeakerTransfer => ShowSpeakerTransfer && _speakers != SpeakerSetupState.Unavailable;
    public string SpeakerAction => _speakers switch
    {
        SpeakerSetupState.Preparing => "Pause",
        SpeakerSetupState.Paused => "Resume",
        SpeakerSetupState.Missing => "Download",
        _ => "Retry"
    };
    public string SpeakerStatus => _speakers switch
    {
        SpeakerSetupState.Missing => "Download speaker labels for meetings (about 47 MB)",
        SpeakerSetupState.Paused => "Speaker download paused",
        SpeakerSetupState.Failed => "Couldn't set up speaker labels. Check your connection and disk space.",
        SpeakerSetupState.Unavailable => "Speaker labels are unavailable. Repair or update muesli.",
        _ => "Setting up speaker labels…"
    };
    public string SpeakerDetail => SpeakersReady ? "Speaker labels are ready on this PC"
        : "Includes offline speaker labels for meetings (about 47 MB)";
    public string ModelChecklistTitle => UsesMeetings ? "Transcription and speaker labels" : "Transcription model";

    [RelayCommand]
    private void ChangeSpeakerTransfer()
    {
        if (PreparingSpeakers) _models.MeetingSpeakers.Pause();
        else _ = _models.MeetingSpeakers.StartAsync(UseCase);
    }

    private bool SelectedModelReady =>
        (SpeakersReady || PreparingSpeakers || _speakers == SpeakerSetupState.Unavailable) &&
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

    partial void OnShowOtherModelsChanged(bool value)
    {
        OnPropertyChanged(nameof(OtherModelsGlyph));
        OnPropertyChanged(nameof(FeaturedModelChoices));
    }

    partial void OnPipelineTranscriptChanged(string value) => OnPropertyChanged(nameof(HasPipelineTranscript));

    private void RefreshModelChoiceSelection()
    {
        var active = SelectedModelRoles().Where(role => !role.Live).Select(role => role.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in OtherModelChoices.Prepend(RecommendedModelChoice))
            choice.IsSelected = active.Contains(choice.Model.Id);

        OnPropertyChanged(nameof(FeaturedModelChoices));
        OnPropertyChanged(nameof(NextLabel));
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
        _draft.Current = _draft.Current with { OnboardingUseCase = next };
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
    public string ModelsGateLabel => ModelsReady ? "ready"
        : PreparingSpeakers || _modelRoles.Any(item => item.IsBusy) ? "In progress"
        : !SpeakersReady ? "Set up speakers" : "Prepare model";
    public string HotkeyGateLabel => _progress.HotkeyVerified ? "ready" : "Set shortcut";
    public string PipelineGateLabel => _progress.PipelineVerified ? "passed" : "Run test";

    /// <summary>Jumps straight to a step from the Ready checklist instead of paging back.</summary>
    [RelayCommand]
    private void GoToStep(string? step)
    {
        if (!int.TryParse(step, out var target) || target != OnboardingSteps.Clamp(target)) return;
        SaveDraft();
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
        ?? (string.IsNullOrWhiteSpace(_draft.Current.DictationModelId) ? "not selected" : _draft.Current.DictationModelId);

    private bool CanLeaveStep => !ImportIsRunning;

    /// <summary>A shortcut that is only half chosen has to be finished, or its step left by going back.</summary>
    private bool CanContinue => CanLeaveStep && (Step != OnboardingSteps.Shortcut || _shortcut.CanContinue);

    [RelayCommand(CanExecute = nameof(CanLeaveStep))]
    private void Back()
    {
        if (_progress.Step <= 0) return;
        SaveDraft();
        CancelActiveOperations();
        _returnToReady = false;
        var steps = SetupSteps.ToList();
        _progress = _progress with { Step = steps[Math.Max(steps.IndexOf(_progress.Step) - 1, 0)], LastStatus = "" };
        PersistProgress();
        Render();
    }

    [RelayCommand(CanExecute = nameof(CanContinue))]
    private void Next()
    {
        if (_progress.Step == OnboardingSteps.Ready) return;
        SaveDraft();
        // The dictation test needs a shortcut that works, so an unchecked one is checked on the way.
        if (_progress.Step == OnboardingSteps.Shortcut && !HotkeyReady && !CommitShortcut(SelectedHotkey, _shortcut.Toggle)) return;
        if (_progress.Step == OnboardingSteps.Model)
        {
            // The same explicit action covers both files, even when transcription is cached.
            _ = _models.MeetingSpeakers.StartAsync(UseCase);
        }
        if (_progress.Step == OnboardingSteps.Model && _activeModelOperation is null &&
            _modelRoles.FirstOrDefault(role => !role.IsLive && role.CanPrepare && !role.IsReady) is { } pending)
        {
            // Transcription continues alongside speaker setup on the following steps.
            _ = PrepareModelCommand.ExecuteAsync(pending);
        }
        CancelActiveOperations();
        // A step opened from the Ready checklist returns there instead of walking the steps between.
        var steps = SetupSteps.ToList();
        var next = _returnToReady ? OnboardingSteps.Ready : steps[Math.Min(steps.IndexOf(_progress.Step) + 1, steps.Count - 1)];
        _returnToReady = false;
        _progress = _progress with { Step = next, LastStatus = "" };
        PersistProgress();
        Render();
    }

    [RelayCommand]
    private void Skip()
    {
        SaveDraft();
        CancelActiveOperations();
        _progress = _progress with { Deferred = true, LastStatus = "Setup paused. Resume anytime from About or the tray." };
        PersistProgress();
        // Only has an effect if the microphone or test step already heard the user.
        _dictation.PrepareMicrophone();
        Completed?.Invoke(this, false);
    }

    [RelayCommand]
    private async Task FinishAsync()
    {
        // First, so a microphone, model or shortcut changed in Settings is checked before setup ends.
        SaveDraft();
        RefreshModelRoles();
        var dictation = OnboardingUseCases.IncludesDictation(UseCase);
        if (!(MicrophoneOk && _progress.ModelsVerified && (!dictation || (_progress.HotkeyVerified && _progress.PipelineVerified))))
        {
            ApplyStatus("Complete each required check before finishing setup.", isError: true);
            return;
        }

        CancelActiveOperations();
        _progress = _progress with { Completed = true, Deferred = false, LastStatus = "Setup finished." };
        PersistProgress();
        // SaveDraft above saved every choice made in setup.
        var finished = _settings.Update(latest => latest with { OnboardingCompleted = true, LastCompletedFeatureTourVersion = 0 });
        _dictation.PrepareMicrophone();
        if (IsStartupAvailable)
        {
            try { await _draft.ApplyStartAtLoginAsync(_startup, finished); }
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

    /// <summary>The shortcut started the test: the microphone is open.</summary>
    private void OnTestListening()
    {
        if (!_testArmed)
        {
            // The step was left while the microphone was opening, and nothing else would close it.
            _ = _dictation.CancelAsync();
            return;
        }
        IsPipelineRunning = true;
        ApplyStatus("");
        RefreshPipelineHint();
    }

    /// <summary>The test was transcribed; nothing was saved or pasted.</summary>
    private void OnTestCaptured(string text)
    {
        var passed = !string.IsNullOrWhiteSpace(text);
        IsPipelineRunning = false;
        _progress = _progress with
        {
            PipelineVerified = passed || _progress.PipelineVerified,
            MicrophoneVerified = passed || _progress.MicrophoneVerified,
            VerifiedMicrophone = passed ? NormalizeMicrophone(SelectedMicrophone) ?? "" : _progress.VerifiedMicrophone,
            LastStatus = passed ? "" : $"No speech detected. {DictationRecordingModes.StartVerb(TogglesTest)} the shortcut and try again."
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

    private bool TogglesTest => DictationRecordingModes.IsToggleActive(_draft.Current);

    private void RefreshPipelineHint() =>
        PipelineHint = !_testModelReady
            ? $"The test unlocks once {PipelineModelLabel} finishes downloading."
            : IsPipelineRunning
                ? TogglesTest ? $"Listening… press {SelectedHotkey} again when done" : $"Listening… release {SelectedHotkey} when done"
                : $"{DictationRecordingModes.StartVerb(TogglesTest)} {SelectedHotkey} to start";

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
        if (item is null || !item.CanCancel) return;
        if (item.IsLive) _liveLifecycle.Cancel(item.Id);
        else _models.Cancel(item.Id);
    }

    [RelayCommand]
    private void OpenSummaryProviderSettings()
    {
        SaveDraft();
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
        _models.MeetingSpeakers.Changed -= QueueModelRolesRefresh;
        _liveLifecycle.ModelChanged -= OnLiveModelChanged;
        _liveLifecycle.Dispose();
        _testArmed = false;
        _dictation.RouteHotkeyToTest(null);
        if (IsRecordingHotkey) PauseShortcuts(false);
        Import.PropertyChanged -= OnImportChanged;
        Import.Dispose();
        StopMicrophoneMeter();
    }

    partial void OnSelectedMicrophoneChanged(string? value)
    {
        // The default microphone has its own row; null only means the list was replaced.
        if (_isRendering || value is null) return;
        ApplySelectionChange(WithMicrophone(_draft.Current, value));
        if (_meter is not null) StartMicrophoneMeter();
    }

    partial void OnSelectedDictationModelChanged(TranscriptionModelDefinition? value)
    {
        if (_isRendering || value is null) return;
        ApplySelectionChange(_draft.Current with { DictationModelId = value.Id });
    }

    partial void OnSelectedMeetingModelChanged(TranscriptionModelDefinition? value)
    {
        if (_isRendering || value is null) return;
        ApplySelectionChange(_draft.Current with { FinalMeetingModelId = value.Id });
    }

    partial void OnSelectedLiveModelChanged(OnboardingLiveChoice value)
    {
        if (_isRendering) return;
        ApplySelectionChange(_draft.Current with { LiveMeetingModelId = value.Id });
    }

    partial void OnSelectedSummaryProviderChanged(SummaryProviderInfo? value)
    {
        if (_isRendering || value is null) return;
        _draft.Current = _draft.Current with { MeetingSummaryProvider = value.Id };
        SaveDraft();
        OnPropertyChanged(nameof(SummaryDisclosure));
        RefreshCloudKeyStatus();
    }

    partial void OnStartAtLoginChanged(bool value)
    {
        if (_isRendering) return;
        _draft.ChooseStartAtLogin(value);
        SaveDraft();
    }

    partial void OnShowIndicatorChanged(bool value)
    {
        if (_isRendering) return;
        _draft.Current = _draft.Current with { ShowFloatingIndicator = value };
        SaveDraft();
    }

    partial void OnUserNameChanged(string value)
    {
        if (_isRendering) return;
        _draft.Current = _draft.Current with { UserName = value.Trim() };
        SaveDraft();
    }

    private void ApplyDraftToFields()
    {
        _isRendering = true;
        try
        {
            // The draft holds the trimmed name; a space just typed stays.
            if (UserName.Trim() != _draft.Current.UserName) UserName = _draft.Current.UserName;
            var microphone = string.IsNullOrWhiteSpace(_draft.Current.MicrophoneName)
                ? AudioCaptureService.SystemDefaultMicrophone
                : _draft.Current.MicrophoneName;
            // The list first: replacing it clears the picker's selection.
            if (!Microphones.Contains(microphone, StringComparer.OrdinalIgnoreCase))
            {
                Microphones = Microphones.Append(microphone).ToList();
            }
            SelectedMicrophone = microphone;
            SelectedDictationModel = TranscriptionModelCatalog.Get(_draft.Current.DictationModelId);
            SelectedMeetingModel = TranscriptionModelCatalog.Get(_draft.Current.FinalMeetingModelId);
            SelectedLiveModel = LiveModels.FirstOrDefault(choice => string.Equals(choice.Id, _draft.Current.LiveMeetingModelId, StringComparison.OrdinalIgnoreCase))
                ?? OnboardingLiveChoice.Off;
            ShowSavedShortcut();
            SelectedSummaryProvider = SummaryProviderDisclosure.For(_draft.Current.MeetingSummaryProvider);
            StartAtLogin = _draft.Current.StartAtLogin;
            ShowIndicator = _draft.Current.ShowFloatingIndicator;
            RefreshCloudKeyStatus();
        }
        finally { _isRendering = false; }
    }

    /// <summary>
    /// Saves what was edited in setup and shows what was changed elsewhere meanwhile: Settings stays
    /// usable beside this window. Every field updates the draft as it is edited, so this also runs
    /// before leaving a step or finishing, when there may be nothing of its own to save.
    /// </summary>
    private void SaveDraft()
    {
        var microphone = _draft.Current.MicrophoneName;
        _progress = _draft.Save(_settings.Update, _progress, out var changedElsewhere);
        if (!changedElsewhere) return;

        var microphoneChanged = !string.Equals(microphone ?? "", _draft.Current.MicrophoneName ?? "", StringComparison.OrdinalIgnoreCase);
        // Settings gave dictation its own microphone, so meetings no longer follow a choice made here.
        if (microphoneChanged && !string.Equals(_draft.Current.MicrophoneName ?? "", _draft.Current.MeetingMicrophoneName ?? "", StringComparison.OrdinalIgnoreCase))
            _meetingsFollowDictation = false;
        ApplyDraftToFields();
        PersistProgress();
        RefreshModelChoiceSelection();
        RefreshPermissionsFromProgress();
        // Also checks whether the models now selected are ready, and refreshes the checklist.
        RefreshModelRoles();
        if (microphoneChanged && _meter is not null) StartMicrophoneMeter();
    }

    private void PersistProgress() => _progressStore.Save(_progress);

    private void Render()
    {
        // Only the steps this use case needs are shown, counted and dotted (macOS orderedSteps).
        _progress = _progress with { Step = OnboardingUseCases.Normalize(_progress.Step, UseCase, IncludeImport) };
        // A shortcut left half chosen is dropped with its step.
        if (Step != _progress.Step) ShowSavedShortcut();
        Step = _progress.Step;
        if (ShowImport) Import.Show();
        var steps = SetupSteps.ToList();
        var position = steps.IndexOf(Step);
        var definition = OnboardingStepCatalog.Get(Step);
        StepLabel = $"SETUP · {position + 1} OF {steps.Count}";
        Title = definition.Title;
        Description = definition.Description;
        Status = ShowReady && _progress.Completed ? "" : _progress.LastStatus;
        StatusIsError = LooksLikeError(Status);
        CanGoBack = position > 0;
        CanGoNext = Step != OnboardingSteps.Ready;
        CanFinish = Step == OnboardingSteps.Ready;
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
        RefreshPermissionsFromProgress();
        RefreshModelRoles();
        RefreshCloudKeyStatus();
        OnPropertyChanged(nameof(ShowName));
        OnPropertyChanged(nameof(ShowMicrophone));
        OnPropertyChanged(nameof(ShowModels));
        OnPropertyChanged(nameof(ShowSpeakerTransfer));
        OnPropertyChanged(nameof(CanChangeSpeakerTransfer));
        OnPropertyChanged(nameof(ShowHotkey));
        OnPropertyChanged(nameof(ShowPipeline));
        OnPropertyChanged(nameof(ShowOptional));
        OnPropertyChanged(nameof(ShowImport));
        OnPropertyChanged(nameof(ShowReady));
        OnPropertyChanged(nameof(ShowStatus));
        OnPropertyChanged(nameof(ShowStatusError));
        OnPropertyChanged(nameof(ShowStatusInfo));
        OnPropertyChanged(nameof(ShowStartupNotice));
        RefreshModelChoiceSelection();
        OnPropertyChanged(nameof(ProgressValue));
        UpdateTestArming();
        UpdateMicrophoneMeter();
        BackCommand.NotifyCanExecuteChanged();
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
        OnPropertyChanged(nameof(ModelChecklistTitle));
        if (ShowReady)
        {
            var complete = MicrophoneOk && ModelsReady && (!UsesDictation || (HotkeyReady && PipelineReady));
            var ready = OnboardingStepCatalog.Get(OnboardingSteps.Ready);
            Title = complete ? ready.Title : "Check your setup";
            Description = complete ? ready.Description : "Select an unfinished step to complete it, or come back later.";
        }
        OnPropertyChanged(nameof(HotkeyGateLabel));
        OnPropertyChanged(nameof(PipelineGateLabel));
        OnPropertyChanged(nameof(PipelineMicrophoneLabel));
        OnPropertyChanged(nameof(PipelineModelLabel));
        NotifyShortcutBindings();
    }

    private void ApplySelectionChange(MuesliSettings draft)
    {
        var before = OnboardingDraft.SelectionOf(_draft.Current);
        var after = OnboardingDraft.SelectionOf(draft);
        if (before == after) return;
        _draft.Current = draft;
        SaveDraft();
        _progress = OnboardingProgressReconciler.InvalidateForSelectionChange(_progress, before, after);
        PersistProgress();
        RefreshModelRoles();
        ApplyStatus(_progress.LastStatus);
        NotifyReadyBindings();
    }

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

        RefreshCurrentModelGate(offline);
        var dictationId = SelectedDictationModel?.Id ?? _draft.Current.DictationModelId;
        _testModelReady = offline.TryGetValue(dictationId, out var dictation) &&
            dictation.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
        OnPropertyChanged(nameof(TestModelReady));
        RefreshPipelineHint();
        OnPropertyChanged(nameof(NextLabel));
    }

    private Dictionary<string, TranscriptionModelSnapshot> OfflineSnapshotsById() =>
        _models.Snapshots().ToDictionary(entry => entry.Model.Id, StringComparer.OrdinalIgnoreCase);

    private IEnumerable<(string Id, bool Live, string Role)> SelectedModelRoles()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dictationId = SelectedDictationModel?.Id ?? _draft.Current.DictationModelId;
        var meetingId = SelectedMeetingModel?.Id ?? _draft.Current.FinalMeetingModelId;
        var liveId = SelectedLiveModel?.Id;
        if (UsesDictation && ids.Add(dictationId)) yield return (dictationId, false, "Dictation");
        if (UsesMeetings && ids.Add(meetingId)) yield return (meetingId, false, "Final meeting/import");
        if (UsesMeetings && !string.IsNullOrWhiteSpace(liveId) && ids.Add($"live:{liveId}"))
            yield return (liveId!, true, "Live preview");
    }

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
            item.StatusText = DownloadText(item, snapshot.Download) ?? snapshot.StatusText;
            item.IsBusy = snapshot.IsBusy || (_activeModelOperation?.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) == true && _activeModelOperation?.Live == false);
            if (item.IsBusy && snapshot.Download?.Fraction is { } fraction)
                item.ProgressPercent = (int)Math.Round(fraction * 100);
            item.IsReady = snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
            item.CanPrepare = snapshot.CanPrepare && _activeModelOperation is null;
            item.CanVerify = snapshot.CanVerify && _activeModelOperation is null;
            item.CanRetry = snapshot.CanRetry && _activeModelOperation is null;
            item.CanCancel = snapshot.CanCancel || (_activeModelOperation?.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) == true && _activeModelOperation?.Live == false);
            if (!item.IsBusy) item.ProgressPercent = null;
        }

        item.NotifyProgressBindings();
    }

    private void RefreshCurrentModelGate(IReadOnlyDictionary<string, TranscriptionModelSnapshot> offline)
    {
        var state = _models.MeetingSpeakers.State(UseCase);
        if (state != _speakers)
        {
            _speakers = state;
            OnPropertyChanged(nameof(PreparingSpeakers));
            OnPropertyChanged(nameof(ShowSpeakerTransfer));
            OnPropertyChanged(nameof(CanChangeSpeakerTransfer));
            OnPropertyChanged(nameof(SpeakerAction));
            OnPropertyChanged(nameof(SpeakerStatus));
            OnPropertyChanged(nameof(SpeakerDetail));
            OnPropertyChanged(nameof(NextLabel));
        }
        // Speaker files do not invalidate a successful dictation test. Keep its evidence
        // separate from the combined readiness check when the window is closed and resumed.
        var transcriptionReady = _modelRoles.Count > 0 && _modelRoles.All(role => role.IsReady);
        var updated = _progress with
        {
            ModelsVerified = OnboardingSpeakerSetup.ModelsReady(transcriptionReady, _speakers),
            VerifiedDictationModelId = OfflineReady(_draft.Current.DictationModelId, offline) ? _draft.Current.DictationModelId : "",
            VerifiedFinalModelId = OfflineReady(_draft.Current.FinalMeetingModelId, offline) ? _draft.Current.FinalMeetingModelId : "",
            VerifiedLiveModelId = SelectedLiveModel?.Id is { } live && LiveReady(live) ? live : null
        };
        if (updated != _progress)
        {
            _progress = updated;
            PersistProgress();
        }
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

        SaveDraft();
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
                if (_disposed || _activeModelOperation != (item.Id, item.IsLive)) return;
                var text = DownloadText(item, value.Snapshot) ?? value.DisplayText;
                item.StatusText = text;
                item.ProgressPercent = value.Snapshot?.Fraction is { } fraction ? (int)Math.Round(fraction * 100) : value.Percent;
                item.IsBusy = true;
                item.NotifyProgressBindings();
            });
        });
        try
        {
            await operation(item, progress, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The lifecycle snapshot supplies the persistent Resume action on every step.
        }
        catch (Exception)
        {
            if (!_disposed && !_models.Snapshots().Any(entry => entry.Model.Id == item.Id && entry.CanRetry))
                ApplyStatus("Couldn't prepare the model. Return to model selection to try again.", isError: true);
        }
        finally
        {
            _activeModelOperation = null;
            // A download started here may finish after setup has closed; the window is gone by then.
            if (!_disposed)
            {
                IsBusy = false;
                RefreshModelRoles();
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
        var saved = _settings.Load().StartAtLogin;
        try
        {
            ShowStartAtLogin(await _startup.IsEnabledAsync(), saved);
            IsStartupAvailable = true;
            StartupAvailabilityNotice = "";
        }
        catch (Exception exception)
        {
            IsStartupAvailable = false;
            ShowStartAtLogin(false, saved);
            StartupAvailabilityNotice =
                "Launch at sign-in is unavailable: this build is running without package identity, " +
                $"so the Windows startup task cannot be read ({exception.GetType().Name}). " +
                "Install the packaged build to manage it here.";
        }
        OnPropertyChanged(nameof(ShowStartupNotice));
    }

    /// <summary>
    /// Shows and saves the state Windows reported, which is not a choice made in setup. A change made
    /// here or in Settings while Windows was answering is newer and stays.
    /// </summary>
    private void ShowStartAtLogin(bool enabled, bool savedWhenAsked)
    {
        if (_disposed || _draft.StartAtLoginChosen || _settings.Load().StartAtLogin != savedWhenAsked) return;
        _draft.Current = _draft.Current with { StartAtLogin = enabled };
        _isRendering = true;
        try { StartAtLogin = enabled; }
        finally { _isRendering = false; }
        SaveDraft();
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
