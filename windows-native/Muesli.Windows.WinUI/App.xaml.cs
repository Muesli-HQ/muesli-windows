using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;
using Windows.UI.ViewManagement;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Services;
using Muesli.Windows.WinUI.Services;
using Microsoft.Windows.AppLifecycle;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.Services.Text;

namespace Muesli.Windows.WinUI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// The main application window. Use <c>App.Window</c> from any class that needs
    /// the window reference (for dialogs, pickers, interop, etc.).
    /// </summary>
    public static Window Window { get; private set; } = null!;

    /// <summary>
    /// The UI thread dispatcher. Use <c>App.DispatcherQueue</c> to marshal calls
    /// to the UI thread. Fully qualified to avoid CS0104 ambiguity with
    /// <see cref="Windows.System.DispatcherQueue"/>.
    /// </summary>
    public static Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; private set; } = null!;

    /// <summary>The local history boundary used by WinUI pages and view-models.</summary>
    public static WinUiLibraryContext Library { get; private set; } = null!;

    public static IAppDialogService Dialogs { get; private set; } = null!;

    public static IClipboardService Clipboard { get; private set; } = null!;

    public static IFilePickerService FilePickers { get; private set; } = null!;

    public static IShareService Share { get; private set; } = null!;

    public static IUiDispatcher UiDispatcher { get; private set; } = null!;

    public static WinUiMeetingContext Meetings { get; private set; } = null!;

    public static WinUiModelsContext Models { get; private set; } = null!;

    /// <summary>macOS VisualMemoryController: meeting screen recording and its clip catalog.</summary>
    public static MeetingScreenRecording ScreenRecording { get; private set; } = null!;

    public static WinUiSettingsContext Settings { get; private set; } = null!;

    /// <summary>Null unless this build includes Cotypist and its text service is installed.</summary>
    public static CotypistSetup? Cotypist { get; private set; }

    /// <summary>Cotypist's suggestion history, for the Insights panel; null when Cotypist isn't running.</summary>
    public static Muesli.Windows.Cotypist.CotypistHistoryStore? CotypistHistory { get; private set; }

    public static WinUiDictationContext Dictation { get; private set; } = null!;

    public static WinUiComputerUseContext ComputerUse { get; private set; } = null!;
    public static WinUiQuillContext Quill { get; private set; } = null!;

    public static WinUiMeetingDetectionService MeetingDetection { get; private set; } = null!;

    public static IStartupRegistrationService Startup { get; private set; } = null!;

    public static WindowsTrayIconService Tray { get; private set; } = null!;

    /// <summary>Hosts the WPF indicator companion, the floating pill's only renderer.</summary>
    public static WinUiIndicatorHost? IndicatorHost { get; private set; }

    public static MeetingLiveTranscriptWindow LiveTranscript { get; private set; } = null!;

    /// <summary>The global shortcut that starts or stops a meeting (off unless turned on in Shortcuts).</summary>
    public static WinUiMeetingHotkey MeetingHotkey { get; private set; } = null!;

    internal static TelemetryDeckClient? Telemetry { get; private set; }
    private static readonly System.Net.Http.HttpClient TelemetryHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private AppInstance? _mainInstance;
    private SingleInstanceCoordinator? _desktopInstance;
    private MeetingAutoStopTracker? _autoStop;
    private string _lastMeetingTranscript = "";
    private string? _signalLossPromptId;
    private bool _meetingWasLive;
    private bool _meetingWasCapturing;
    private bool _ownAudioActive;
    private readonly HashSet<string> _repromptedMeetings = new(StringComparer.OrdinalIgnoreCase);
    private PersistedMeeting? _pendingCompletedMeeting;
    private DispatcherTimer? _completionRetry;
    private DateTimeOffset? _endSuggestionShownAt;
    private bool _silenceNoticeShown;
    private DispatcherTimer? _meetingEndMonitor;
    private bool _exiting;
    private bool _showsSettingsProblem;
    private readonly AppLogService _log = new();
    private CotypistPipeServer? _cotypistServer;

    /// <summary>macOS CotypistService.start: only in a build that bundles the TSF helper. Untaken
    /// suggestions are pruned at startup and daily.</summary>
    private void StartCotypist()
    {
        if (!Muesli.Windows.Cotypist.CotypistAvailability.IsHelperBundled ||
            (Library.History as Muesli.Windows.Services.Persistence.SqliteLibraryHistoryAdapter)?.Store.Database is not { } database) return;
        var history = CotypistHistory = new Muesli.Windows.Cotypist.CotypistHistoryStore(database);
        var service = new CotypistService(Settings.Load, history, _log.Info);
        Cotypist = new CotypistSetup(service, Settings.Load, _log.Info);
        var helper = Muesli.Windows.Cotypist.CotypistAvailability.HelperPath;
        _cotypistServer = new CotypistPipeServer(service.HandleAsync, processId => CotypistPipeServer.HasHelperLoaded(processId, helper), _log.Info);
        _ = Task.Run(async () =>
        {
            using var daily = new PeriodicTimer(TimeSpan.FromDays(1));
            do { try { history.Prune(DateTimeOffset.UtcNow); } catch (Exception error) { _log.Info($"Cotypist prune failed. category={error.GetType().Name}"); } }
            while (await daily.WaitForNextTickAsync());
        });
        _log.Info("Cotypist listening.");
    }
    private UiExceptionPolicy _uiExceptionPolicy = null!;
    private OnboardingWindow? _onboarding;
    private ComputerUseConfirmationWindow? _computerUseConfirmation;
    private WinUiMeetingNotificationService? _meetingNotifications;
    private DictionarySuggestionPrompts? _dictionarySuggestions;
    private System.Threading.Timer? _meetingDiskMonitor;
    private int _meetingDiskStopRequested;
    private Task _keepAudioQuestion = Task.CompletedTask;

    /// <summary>
    /// The native window handle (HWND). Use for file pickers,
    /// <c>DataTransferManager</c>, and any WinRT interop that requires
    /// <c>InitializeWithWindow</c>.
    /// </summary>
    public static nint WindowHandle =>
        WinRT.Interop.WindowNative.GetWindowHandle(Window);

    /// <summary>
    /// Initializes the singleton application object.
    /// </summary>
    public App()
    {
        InitializeComponent();
        _uiExceptionPolicy = new UiExceptionPolicy(
            logRecoverable: _log.Info,
            logFatal: message => _log.Error(message),
            requestShutdown: RequestFatalShutdown);
        UnhandledException += OnUnhandledException;
    }

    /// <summary>
    /// Documented exception-containment policy. Known transient failures (cancellation, timeout,
    /// permission denial, clipboard/shell/device COM failures) are contained so the dashboard stays
    /// usable; every other exception is fatal, logged once with a redacted diagnostic, and ends the
    /// process deliberately. Nothing is blanket-marked as handled.
    /// </summary>
    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs eventArgs)
    {
        var disposition = _uiExceptionPolicy.Handle(eventArgs.Exception);
        eventArgs.Handled = disposition == UiExceptionDisposition.Recoverable;
    }

    /// <summary>
    /// Opens the library, or tells the user why it cannot be opened and returns null. Nothing else
    /// in the app exists yet, so the explanation is a plain system dialog.
    /// </summary>
    private WinUiLibraryContext? OpenLibraryOrExplain(IMuesliProfilePaths profile)
    {
        try
        {
            return new WinUiLibraryContext(profile);
        }
        catch (LibraryUnavailableException unavailable)
        {
            _log.Error($"Library unavailable at startup. outcome={unavailable.Result.Outcome}");
            const uint ok = 0x0, warning = 0x30, setForeground = 0x10000, topMost = 0x40000;
            var title = MuesliDevSlot.Current is { } slot ? $"Muesli ({slot})" : "Muesli";
            MessageBoxW(IntPtr.Zero, unavailable.Result.Message, title, ok | warning | setForeground | topMost);
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    private static void RequestFatalShutdown()
    {
        try
        {
            Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() =>
            {
                try { (Window as MainWindow)?.CloseForExit(); }
                catch { /* shutdown must not throw */ }
                Environment.Exit(1);
            });
        }
        catch
        {
            Environment.Exit(1);
        }
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var currentInstance = AppInstance.GetCurrent();
        _mainInstance = AppInstance.FindOrRegisterForKey(
            MuesliDevSlot.Current is { } slot ? $"Muesli.WinUI.Primary.{slot}" : "Muesli.WinUI.Primary");
        if (!_mainInstance.IsCurrent)
        {
            // Unpackaged hosts do not raise AppInstance.Activated reliably, so the primary shell
            // would stay on whatever page it had open. Signal the desktop activation pipe as well,
            // then redirect as before; a duplicate request is harmless because it only re-shows the
            // dashboard.
            using var secondary = SingleInstanceCoordinator.AcquireForCurrentUser();
            if (!secondary.IsPrimary)
            {
                await secondary.SignalActivationAsync();
            }

            await _mainInstance.RedirectActivationToAsync(currentInstance.GetActivatedEventArgs());
            Exit();
            return;
        }
        _mainInstance.Activated += (_, _) => UiDispatcher?.TryEnqueue(() =>
        {
            if (Window is MainWindow mainWindow) mainWindow.ShowDashboard();
        });

        _desktopInstance = SingleInstanceCoordinator.AcquireForCurrentUser();
        if (!_desktopInstance.IsPrimary)
        {
            await _desktopInstance.SignalActivationAsync();
            _desktopInstance.Dispose();
            Exit();
            return;
        }

        // Register the shared Swift text processor before any dictation can complete. Loads only from
        // the application directory; falls back to the parity-tested managed implementation.
        TranscriptTextProcessingBootstrap.Initialize(_log.Info);

        if (OpenLibraryOrExplain(MuesliProfilePaths.Current()) is not { } library)
        {
            _desktopInstance.Dispose();
            Exit();
            return;
        }
        Library = library;
        Settings = new WinUiSettingsContext(Library);
        // ChatGPT sign-in for meeting notes keeps its tokens in the Windows credential store.
        ChatGptAuthManager.Shared = new ChatGptAuthManager(new WindowsCredentialSecretStore(Library.Profile.RootDirectory));
        // Execution-provider and cleanup-model choices are fixed before the first native recognizer
        // is created: the packaged CPU and the optional CUDA sherpa builds cannot be mixed inside
        // one process, so a provider change is applied on the next launch.
        var startupSettings = Settings.Load();
        // The channel is stamped at build time by the release packager. A build without a stamp,
        // which is every local, development-slot and CI build, sends no analytics at all.
        var debugBuild = false;
#if DEBUG
        debugBuild = true;
#endif
        var stampedChannel = typeof(App).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "MuesliTelemetryChannel")?.Value;
        var productionProfile = string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(Library.Profile.RootDirectory)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(MuesliProfilePaths.Production().RootDirectory)),
            StringComparison.OrdinalIgnoreCase);
        var telemetry = new TelemetryDeckClient(
            Library.Profile.RootDirectory,
            typeof(App).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            TelemetryChannelResolver.Resolve(stampedChannel, debugBuild, MuesliDevSlot.Current != null, productionProfile),
            () => Settings.Load().ShareUsageAnalytics,
            TelemetryHttp);
        Telemetry = telemetry;
        ExecutionProviderService.Configure(startupSettings.ExecutionProvider);
        NativeTextCleanupService.Configure(startupSettings.CleanupModelId);
        Themes.AccentPalette.Apply(startupSettings.RecordingColorHex);
        Startup = new WinUiStartupRegistrationService();
        Window = new MainWindow();
        TrackTheme(Window);
        DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        UiDispatcher = new WinUiDispatcher(DispatcherQueue);
        AppIcons.Initialize(Library.AppIcons, DispatcherQueue);
        Settings.Changed += (_, settings) => DispatcherQueue.TryEnqueue(() => Themes.AccentPalette.Apply(settings.RecordingColorHex));
        _desktopInstance.StartListening(() => UiDispatcher.TryEnqueue(() => ((MainWindow)Window).ShowDashboard()));
        Meetings = new WinUiMeetingContext(Library, Settings, UiDispatcher);
        Meetings.SettleInterruptedMeetings();
        ScreenRecording = new MeetingScreenRecording(
            (Library.History as Muesli.Windows.Services.Persistence.SqliteLibraryHistoryAdapter)?.Store.Database, () => Meetings, _log);
        Meetings.ScreenRecordingFinishing = discard => discard
            ? ScreenRecording.DiscardSessionAsync(Meetings.CaptureSessionId)
            : ScreenRecording.StopAsync();
        Meetings.HasScreenMedia = ScreenRecording.HasMedia;
        // Pausing the meeting pauses video; resuming it never overrides an explicit screen pause.
        Meetings.Changed += (_, _) => UiDispatcher.TryEnqueue(() => ScreenRecording.SetMeetingPaused(Meetings.IsPaused));
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, args) =>
        {
            if (args.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect
                or Microsoft.Win32.SessionSwitchReason.RemoteDisconnect)
                UiDispatcher.TryEnqueue(ScreenRecording.SuspendForPrivacy);
        };
        StartCotypist();
        Models = new WinUiModelsContext(Library, Settings);
        // Only a meeting that is capturing records system audio; a paused one leaves dictation free to quiet it.
        Dictation = new WinUiDictationContext(Library, Settings, UiDispatcher, () => Meetings.IsRecording);
        // Selecting a model, or finishing its download, warms it before the first dictation; the
        // Models page shows that state.
        Dictation.ModelPreparationChanged += Models.ReportPreparation;
        Models.ModelChanged += (_, modelId) => Dictation.OnModelFilesChanged(modelId);
        ComputerUse = new WinUiComputerUseContext(Library, Settings, Dictation, UiDispatcher);
        Quill = new WinUiQuillContext(Settings, Dictation, ComputerUse, UiDispatcher);
        ComputerUse.ConfirmActionAsync = ConfirmComputerUseActionAsync;
        ComputerUse.AskAsync = AskComputerUseQuestionAsync;
        ComputerUse.CaptureStarted = () => ((MainWindow)Window).HideDashboard();
        ComputerUse.RegisterVoiceShortcut();
        Quill.RegisterShortcut();
        StartMeetingChat();
        MeetingDetection = new WinUiMeetingDetectionService();
        _meetingNotifications = new WinUiMeetingNotificationService(
            UiDispatcher,
            _log,
            () => Settings.Load().AutoMeetingDetectionEnabled,
            () => Meetings.IsRecording || Meetings.IsPaused,
            () => Meetings.IsBusy);
        Dialogs = new WinUiDialogService(() => Window.Content as FrameworkElement);
        Settings.SaveFailed += problem => UiDispatcher.TryEnqueue(() => _ = ShowSettingsProblemAsync(problem));
        Clipboard = new WinUiClipboardService();
        FilePickers = new WinUiFilePickerService(() => WindowHandle);
        Share = new WinUiShareService(() => WindowHandle);
        IndicatorHost = new WinUiIndicatorHost(Dictation, Meetings, ComputerUse, Quill, UiDispatcher);
        IndicatorHost.Start();
        _dictionarySuggestions = new DictionarySuggestionPrompts(Dictation, Settings, Library, UiDispatcher, () => IndicatorHost?.CurrentFrame);
        LiveTranscript = new MeetingLiveTranscriptWindow(Meetings, UiDispatcher, Clipboard);
        TrackTheme(LiveTranscript);
        var mainWindow = (MainWindow)Window;
        Tray = new WindowsTrayIconService(
            UiDispatcher,
            () => Dictation.IsRecording,
            () => Meetings.IsRecording,
            () => Dictation.IsRecording ? Dictation.StopFromDashboardAsync() : Dictation.StartFromDashboardAsync(),
            ToggleMeetingRecordingAsync,
            mainWindow.ShowDashboard,
            () => _ = RequestExitAsync(),
            Path.Combine(AppContext.BaseDirectory, "Assets", "TrayIcon.ico"),
            () => Meetings.IsPaused,
            Meetings.PauseAsync,
            Meetings.ResumeAsync,
            () => ShowOnboarding(explicitResume: true),
            ShowFeatureTour,
            Path.Combine(AppContext.BaseDirectory, "Assets", "TrayIconLightTaskbar.ico"),
            // macOS "Recent Dictations": the last ten, clicking one copies it.
            () => Library.RecentDictations(10).Select(dictation => dictation.Text).ToList(),
            async text =>
            {
                try { await Clipboard.SetTextAsync(text); }
                catch (Exception exception) { _log.Error("Could not copy a recent dictation.", exception); }
            });
        Dictation.Changed += (_, _) =>
        {
            Tray.Refresh();
            // Dictation must never look like a call starting: detection is held while Muesli itself
            // uses the microphone and for the cooldown after (macOS suppressWhileActive).
            var ownAudio = Dictation.IsRecording || Dictation.IsBusy;
            if (ownAudio && !_ownAudioActive) MeetingDetection.SuppressForOwnAudio();
            else if (!ownAudio && _ownAudioActive) MeetingDetection.ResumeAfterOwnAudio();
            _ownAudioActive = ownAudio;
        };
        Meetings.MeetingCompleted += (_, meeting) => PresentMeetingCompleted(meeting);
        Meetings.AskToKeepRecordingAsync = AskToKeepRecordingAsync;
        Meetings.Changed += (_, _) =>
        {
            Tray.Refresh();
            // Capture going live (a start or a resume) hands the system audio back from dictation.
            if (Meetings.IsRecording && !_meetingWasCapturing) Dictation.OnMeetingStarted();
            _meetingWasCapturing = Meetings.IsRecording;
            // macOS opens the meeting document when a recording starts. The shell moves to the
            // meeting's own page as capture goes live; it does not raise or focus the window, so a
            // recording started from a detection prompt stays in the background with the pill.
            var live = Meetings.IsRecording || Meetings.IsPaused;
            if (live && !_meetingWasLive)
            {
                _meetingWasLive = true;
                mainWindow.ShellPage?.NavigateTo(MainPage.RecordingRoute);
            }
            // Resuming from a pause passes through a busy, not-live moment; that is not a new start.
            else if (!live && !Meetings.IsBusy) _meetingWasLive = false;
            if (Meetings.ActiveMeetingId is null && _signalLossPromptId is not null)
            {
                CloseMeetingEndSuggestion();
            }
            if (!string.Equals(_lastMeetingTranscript, Meetings.LiveTranscript, StringComparison.Ordinal))
            {
                _lastMeetingTranscript = Meetings.LiveTranscript;
                if (!string.IsNullOrWhiteSpace(_lastMeetingTranscript))
                {
                    _autoStop?.NoteTranscriptActivity(DateTimeOffset.UtcNow);
                    // Speech after the call, or in another one, does not mean the recorded one is still going.
                    if (Meetings.IsSourceMissing && _autoStop?.EndsDespiteSpeech != true)
                    {
                        _autoStop?.SuppressWarning();
                        CloseMeetingEndSuggestion();
                    }
                }
            }
            if (!Meetings.IsRecording && !Meetings.IsPaused && !Meetings.IsBusy)
            {
                _autoStop = null;
                MeetingDetection.TrackRecording(null);
                CloseMeetingEndSuggestion();
            }
        };
        Microsoft.Windows.System.Power.PowerManager.SystemSuspendStatusChanged += (_, _) =>
        {
            // Raised off the UI thread. Windows allows only a moment before sleeping, so checkpoint
            // synchronously here instead of queueing behind UI work.
            try
            {
                var status = Microsoft.Windows.System.Power.PowerManager.SystemSuspendStatus;
                if (status == Microsoft.Windows.System.Power.SystemSuspendStatus.Entering)
                {
                    UiDispatcher.TryEnqueue(ScreenRecording.SuspendForPrivacy);
                    Meetings.SuspendForPowerAsync().Wait(TimeSpan.FromSeconds(5));
                }
                else if (status is Microsoft.Windows.System.Power.SystemSuspendStatus.AutoResume
                    or Microsoft.Windows.System.Power.SystemSuspendStatus.ManualResume)
                    UiDispatcher.TryEnqueue(async () =>
                    {
                        try { await Meetings.ResumeAfterPowerAsync(); }
                        catch (Exception exception) { _log.Error("Meeting resume after sleep failed.", exception); }
                    });
            }
            catch (Exception exception) { _log.Error("Meeting sleep checkpoint failed; audio remains recoverable.", exception); }
        };
        // Shutdown or sign-out (WM_ENDSESSION, raised on SystemEvents' own thread): checkpoint like sleep
        // so the recording is recoverable on the next launch. Windows allows about five seconds.
        Microsoft.Win32.SystemEvents.SessionEnded += (_, _) =>
        {
            try { Meetings.SuspendForPowerAsync().Wait(TimeSpan.FromSeconds(4)); }
            catch (Exception exception) { _log.Error("Meeting shutdown checkpoint failed; audio remains recoverable.", exception); }
        };
        Meetings.SourceWarningDismissed += (_, _) =>
        {
            _autoStop?.DismissWarning();
            Meetings.EndSuggestions.Decline();
            CloseMeetingEndSuggestion();
        };
        ComputerUse.Changed += (_, _) => Tray.Refresh();
        MeetingDetection.MeetingDetected += (_, meeting) =>
            UiDispatcher.TryEnqueue(() => PresentDetectedMeeting(meeting));
        MeetingDetection.MeetingEnded += (_, key) =>
            UiDispatcher.TryEnqueue(() => { _meetingNotifications?.Forget(key); _repromptedMeetings.Remove(key); });
        MeetingDetection.ScanCompleted += (_, scan) => UiDispatcher.TryEnqueue(() =>
        {
            if (Meetings.IsRecording && !Meetings.IsBusy && _autoStop is { } tracker)
            {
                if (Meetings.EndSuggestions.LastMeetingActivity is { } activity) tracker.NoteTranscriptActivity(activity);
                var missing = tracker.Observe(scan.DetectedMeeting?.Key, DateTimeOffset.UtcNow,
                    scan.DetectedMeeting?.Platform, scan.DetectedMeeting?.BrowserUrl, scan.SourceAudio,
                    scan.DetectedMeeting?.Presence?.CandidateMicrophoneInUse == true);
                if (tracker.ShouldStop(Settings.Load().MeetingAutoStopEnabled))
                {
                    tracker.DismissWarning();
                    CloseMeetingEndSuggestion();
                    _ = StopDetectedMeetingAsync();
                }
                else if (missing && !Meetings.IsSourceMissing)
                    PresentMeetingEndSuggestion(sourceMissing: true, tracker.MovedToAnotherMeeting ? scan.DetectedMeeting?.Key : null, tracker.CallEnded);
                else if (!missing && Meetings.IsSourceMissing)
                {
                    CloseMeetingEndSuggestion();
                }
            }
        });
        // Runs for manual recordings too, even with automatic start detection disabled.
        _meetingEndMonitor = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _meetingEndMonitor.Tick += (_, _) => MonitorMeetingEndSuggestion();
        _meetingEndMonitor.Start();
        // This guard must run even when automatic meeting detection is disabled.
        _meetingDiskMonitor = new System.Threading.Timer(
            _ => MonitorMeetingDiskSpace(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        Window.Closed += (_, _) =>
        {
                _meetingDiskMonitor?.Dispose();
                _meetingEndMonitor?.Stop();
                _onboarding?.Close();
                _computerUseConfirmation?.Close();
                _meetingNotifications?.Dispose();
                _dictionarySuggestions?.Dispose();
                Tray.Dispose();
                IndicatorHost?.Dispose();
                LiveTranscript.Dispose();
                MeetingDetection.Dispose();
                ComputerUse.Dispose();
                MeetingHotkey?.Dispose();
                Quill.Dispose();
                Meetings.Dispose();
                Dictation.Dispose();
                Models.Dispose();
                Library.Dispose();
                _desktopInstance?.Dispose();
        };
        Window.Activate();
        _ = telemetry.SessionStarted();
        _log.Info($"Muesli WinUI starting. AppVersion={typeof(App).Assembly.GetName().Version}. Profile={Library.Profile.RootDirectory}.");
        Dictation.RegisterHotkey();
        MeetingHotkey = new WinUiMeetingHotkey(Settings, UiDispatcher, ToggleMeetingRecordingAsync);
        MeetingHotkey.Register();
        ApplyMeetingDetection(Settings.Load().AutoMeetingDetectionEnabled);
        StartFirstRunFlows();
        // macOS opens the dashboard at login too when "Open dashboard on launch" is on; a login
        // launch that showed nothing looked like Launch at login had not worked.
        var activation = currentInstance.GetActivatedEventArgs().Kind;
        _log.Info($"Launch activation={activation}.");
        if (Settings.Load().OnboardingCompleted &&
            (Environment.GetCommandLineArgs().Contains("--background") ||
             !Settings.Load().OpenDashboardOnLaunch))
            mainWindow.HideDashboard();

        // Development-only deterministic preview route for visual qualification. It never persists a
        // fake meeting and never starts capture. Compiled out of Release so shipped builds can never
        // show a made-up meeting.
#if DEBUG
        if (TryGetPreviewState("--preview-meeting-notification", "active", out var previewState))
        {
            UiDispatcher.TryEnqueue(() => ShowMeetingNotificationPreview(previewState));
        }
        if (TryGetPreviewState("--preview-meeting-recording", "recording", out var recordingState))
        {
            UiDispatcher.TryEnqueue(() => MeetingLivePreview.ShowRecordingPage(mainWindow, recordingState));
        }
        if (TryGetPreviewState("--preview-live-transcript", "recording", out var transcriptState))
        {
            UiDispatcher.TryEnqueue(() => MeetingLivePreview.ShowTranscriptWindow(LiveTranscript, transcriptState));
        }
        if (TryGetPreviewState("--preview-screen-picker", "windows", out _))
        {
            UiDispatcher.TryEnqueue(() => MeetingLivePreview.ShowScreenPicker(mainWindow));
        }
#endif
    }

    /// <summary>
    /// macOS shows "Transcription complete" with the meeting title and a "View Notes" button in the
    /// meeting panel once a meeting's notes are saved. A meeting-detected or signal-lost prompt
    /// already on screen is not replaced; the notice waits for it (macOS queues it the same way).
    /// </summary>
    private void PresentMeetingCompleted(PersistedMeeting meeting)
    {
        if (_meetingNotifications is null) return;
        if (_meetingNotifications.IsVisible)
        {
            _pendingCompletedMeeting = meeting;
            _completionRetry ??= CreateCompletionRetryTimer();
            _completionRetry.Start();
            return;
        }

        _pendingCompletedMeeting = null;
        _signalLossPromptId = null;
        var request = MeetingNotificationRequestFactory.Completed(meeting);
        _meetingNotifications.Forget(request.PromptId);
        _meetingNotifications.Present(request, new MeetingNotificationCallbacks(
            OnAction: action =>
            {
                if (action != MeetingNotificationAction.ViewNotes) return;
                var mainWindow = (MainWindow)Window;
                var inFront = mainWindow.BringToFront();
                _log.Info($"Meeting completed notice: View Notes. windowInFront={inFront}");
                mainWindow.ShellPage?.OpenMeeting(meeting.Id);
            },
            OnDismiss: () => { },
            OnAutoDismiss: () => { }), bypassSuppression: true);
    }

    /// <summary>
    /// macOS promptToSaveMeetingRecording, worded the same. The window is shown so the dialog is
    /// visible; if it cannot be shown the audio is kept, as on macOS.
    /// </summary>
    private Task<bool> AskToKeepRecordingAsync(string title)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _keepAudioQuestion = answer.Task;
        if (!UiDispatcher.TryEnqueue(async () =>
            {
                try
                {
                    if (Window is MainWindow main) main.BringToFront();
                    var name = string.IsNullOrWhiteSpace(title) ? "this meeting" : $"“{title.Trim()}”";
                    var choice = await Dialogs.ConfirmAsync(
                        $"Save an audio file for {name} for playback and re-transcription. Your notes and transcript are saved either way.",
                        "Keep meeting audio?", "Keep Audio", "Don't Keep Audio");
                    answer.TrySetResult(choice == AppDialogChoice.Primary);
                }
                catch (Exception exception)
                {
                    _log.Error("The keep-audio question could not be shown; the audio is kept.", exception);
                    answer.TrySetResult(true);
                }
            }))
        {
            answer.TrySetResult(true);
        }
        return answer.Task;
    }

    private DispatcherTimer CreateCompletionRetryTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            if (_pendingCompletedMeeting is not { } pending) { timer.Stop(); return; }
            if (_meetingNotifications?.IsVisible == true) return;
            timer.Stop();
            PresentMeetingCompleted(pending);
        };
        return timer;
    }

    /// <summary>
    /// The tray's Start/Stop Meeting and the meeting shortcut (macOS <c>toggleMeetingRecording</c>):
    /// stop the recording meeting, or start a Quick Note and open its page. A press while a meeting
    /// is starting or saving does nothing rather than queueing a second operation.
    /// </summary>
    private async Task ToggleMeetingRecordingAsync()
    {
        if (Meetings.IsRecording || Meetings.IsPaused)
        {
            if (!Meetings.IsBusy) await Meetings.StopAndSaveAsync();
            return;
        }
        if (Meetings.IsBusy) return;
        try { await Meetings.StartQuickNoteAsync(); }
        catch (OperationCanceledException) { return; }
        catch (MeetingModelNotReadyException exception)
        {
            await ShowMeetingModelNeededAsync(exception);
            return;
        }
        catch (Exception exception)
        {
            await ShowMeetingStartFailedAsync(exception);
            return;
        }
        ((MainWindow)Window).ShowDashboard(MainPage.RecordingRoute);
    }

    /// <summary>A meeting started away from the dashboard needs a model first: open Models and say so.</summary>
    private async Task ShowMeetingModelNeededAsync(MeetingModelNotReadyException exception)
    {
        (Window as MainWindow)?.ShowDashboard("models");
        await Dialogs.ShowWarningAsync(exception.Message, "Transcription model needed");
    }

    private async Task ShowMeetingStartFailedAsync(Exception exception)
    {
        _log.Error("The meeting could not be started.", exception);
        (Window as MainWindow)?.ShowDashboard("meetings");
        await Dialogs.ShowWarningAsync(exception.Message, "Meeting failed to start");
    }

    private async Task StopDetectedMeetingAsync(string? otherMeetingKey = null)
    {
        try { await Meetings.StopAndSaveAsync(); }
        catch (Exception exception) { _log.Error("Detected meeting finalization failed; captured audio remains recoverable.", exception); }
        // The meeting the user moved to was not offered while this one was recording.
        if (!Meetings.IsRecording) MeetingDetection.Reprompt(otherMeetingKey);
    }

    private void MonitorMeetingDiskSpace()
    {
        try
        {
            if (!Meetings.IsRecording)
            {
                Interlocked.Exchange(ref _meetingDiskStopRequested, 0);
                return;
            }
            if (!MeetingDiskSpaceSafetyPolicy.IsCriticallyLow(Library.Profile.CaptureDirectory) ||
                Interlocked.CompareExchange(ref _meetingDiskStopRequested, 1, 0) != 0)
                return;
            if (!UiDispatcher.TryEnqueue(async () => await StopMeetingForLowDiskSpaceAsync()))
                Interlocked.Exchange(ref _meetingDiskStopRequested, 0);
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _meetingDiskStopRequested, 0);
            _log.Error("Meeting capture disk-space check failed.", exception);
        }
    }

    private async Task StopMeetingForLowDiskSpaceAsync()
    {
        try
        {
            if (!Meetings.IsRecording || Meetings.IsBusy) return;
            _log.Info("Meeting recording stopped because the capture drive has less than 1 GB free.");
            var (message, title) = (
                "Less than 1 GB of disk space remains. muesli stopped and saved the meeting.",
                "Recording stopped");
            try { await Meetings.StopAndSaveAsync(); }
            catch (Exception exception)
            {
                _log.Error("Meeting finalization after a low-disk warning failed.", exception);
                (message, title) = (
                    "Less than 1 GB of disk space remains. The meeting could not be finalized; check Meetings for recoverable audio.",
                    "Recording needs attention");
            }
            // Windows shows one dialog at a time, and Stop may be asking whether to keep the audio.
            await _keepAudioQuestion;
            (Window as MainWindow)?.ShowDashboard("meetings");
            await Dialogs.ShowWarningAsync(message, title);
        }
        catch (Exception exception)
        {
            _log.Error("Could not show the low-disk meeting warning.", exception);
        }
        finally
        {
            Interlocked.Exchange(ref _meetingDiskStopRequested, 0);
        }
    }

    private void MonitorMeetingEndSuggestion()
    {
        if (!Meetings.IsRecording || Meetings.IsBusy)
        {
            CloseMeetingEndSuggestion();
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var quiet = Meetings.EndSuggestions.QuietFor(now);
        if (_silenceNoticeShown)
        {
            // Sustained sound or speech answers the question; a chime does not.
            if (!(quiet >= MeetingEndSuggestionTracker.SilenceNoticeAfter)) CloseMeetingEndSuggestion();
        }
        else if (_autoStop?.EndsDespiteSpeech != true && _endSuggestionShownAt is { } shown && Meetings.EndSuggestions.LastMeetingActivity is { } activity && activity > shown)
            CloseMeetingEndSuggestion();
        if (Meetings.EndSuggestions.ShouldSuggest(now)) PresentMeetingEndSuggestion(sourceMissing: false);
        // Started by hand, so there is no meeting app whose call could be seen to end.
        else if (_autoStop is null && _signalLossPromptId is null && Meetings.EndSuggestions.ShouldNoteSilence(now))
            PresentMeetingEndSuggestion(sourceMissing: false, quietFor: quiet);
    }

    private void CloseMeetingEndSuggestion()
    {
        if (_signalLossPromptId is not null) _meetingNotifications?.Close();
        _signalLossPromptId = null;
        _endSuggestionShownAt = null;
        _silenceNoticeShown = false;
        Meetings.SetSourceMissing(false);
    }

    private void PresentMeetingEndSuggestion(bool sourceMissing, string? otherMeetingKey = null, bool callEnded = false,
        TimeSpan? quietFor = null)
    {
        if (Meetings.ActiveMeetingId is not { } id || _meetingNotifications is null ||
            !Meetings.IsRecording || Meetings.IsBusy || !(callEnded || quietFor is not null || Meetings.EndSuggestions.CanOffer)) return;
        var request = MeetingNotificationRequestFactory.EndSuggestion(id, sourceMissing, otherMeetingKey is not null, callEnded, quietFor);
        var promptId = request.PromptId;
        _signalLossPromptId = promptId;
        // CanOffer allows one offer per recording, except that an ended call or a long silence is reported unless the
        // user chose to keep recording: an earlier guess they ignored must not hide it. Continuing a
        // finished meeting is a new recording with the same id, so an answer given last time must not silence this one.
        _meetingNotifications.Forget(promptId);
        var outcome = _meetingNotifications.Present(request, new MeetingNotificationCallbacks(
            OnAction: action =>
            {
                if (Meetings.ActiveMeetingId == id && action == MeetingNotificationAction.StopTranscribing)
                {
                    Meetings.KeepRecording();
                    _ = StopDetectedMeetingAsync(otherMeetingKey);
                }
            },
            OnDismiss: () => { if (Meetings.ActiveMeetingId == id) Meetings.KeepRecording(); },
            OnAutoDismiss: () =>
            {
                if (Meetings.ActiveMeetingId != id) return;
                // Nobody answered. That is not "keep recording", so a later end of the call is still reported.
                _autoStop?.SuppressWarning();
                CloseMeetingEndSuggestion();
            }));
        if (outcome is MeetingNotificationOutcome.MeetingEndingSuggested or MeetingNotificationOutcome.MeetingSignalLost)
        {
            _endSuggestionShownAt = DateTimeOffset.UtcNow;
            _silenceNoticeShown = quietFor is not null;
            if (_silenceNoticeShown) Meetings.EndSuggestions.MarkSilenceNoted(DateTimeOffset.UtcNow);
            else Meetings.EndSuggestions.MarkOffered();
            Meetings.SetSourceMissing(sourceMissing);
        }
        else _signalLossPromptId = null;
    }

    private async Task RequestExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            if (Meetings.IsBusy && MeetingMediaImports.Shared.IsRunning)
            {
                ((MainWindow)Window).ShowDashboard("meetings");
                if (await Dialogs.ConfirmAsync(
                        "An audio file is still being imported. If you quit now, that file is not imported.",
                        "Import in progress", "Cancel import and quit", "Keep muesli open") != AppDialogChoice.Primary)
                    return;
                MeetingMediaImports.Shared.Cancel();
            }
            else if (Meetings.IsBusy)
            {
                ((MainWindow)Window).ShowDashboard(MainPage.RecordingRoute);
                await Dialogs.ShowInfoAsync("Wait for the current meeting operation to finish before quitting.", "Meeting in progress");
                return;
            }
            // Notes are written after Stop; quitting stops them, but the transcript is already saved.
            if (Meetings.HasNotesInProgress)
            {
                ((MainWindow)Window).BringToFront();
                if (await Dialogs.ConfirmAsync(
                        "Meeting notes are still being written. If you quit now the transcript is kept, and you can generate the notes again from the meeting.",
                        "Notes in progress", "Quit anyway", "Keep muesli open") != AppDialogChoice.Primary)
                    return;
            }
            if (Meetings.DocumentWork.IsRunning)
            {
                ((MainWindow)Window).BringToFront();
                if (await Dialogs.ConfirmAsync(
                        "muesli is still working on a meeting's transcript or notes. If you quit now the current ones are kept, and you can start again from the meeting.",
                        "Meeting in progress", "Quit anyway", "Keep muesli open") != AppDialogChoice.Primary)
                    return;
            }
            // macOS 4a36479f: wait at most 8 s for shutdown, then quit anyway and log the step it was stuck on.
            // Each step runs even if the one before it failed, so a dictation fault can't skip the meeting checkpoint.
            var step = "starting";
            var finished = await ShutdownDeadline.RunAsync(ShutdownDeadline.Default, async () =>
            {
                step = "cancelling dictation";
                try { if (Dictation.IsRecording || Dictation.IsBusy) await Dictation.CancelAsync(); }
                catch (Exception exception) { _log.Error("Dictation could not be cancelled during shutdown.", exception); }
                step = "checkpointing the meeting";
                await Meetings.PreserveForShutdownAsync();
                step = "done";
            });
            if (!finished)
                _log.Error($"Shutdown still waiting on step={step} after {ShutdownDeadline.Default.TotalSeconds:0} s; quitting anyway.");
            ShutdownDeadline.ExitWithin(finished ? ShutdownDeadline.Default : ShutdownDeadline.AfterOverrun, () =>
            {
                _log.Error("Closing Muesli's services overran the shutdown deadline; exiting now.");
                Environment.Exit(0);
            });
            ((MainWindow)Window).CloseForExit();
        }
        catch (Exception exception)
        {
            _log.Error("muesli could not finish shutdown.", exception);
        }
        finally { _exiting = false; }
    }

    /// <summary>
    /// Maps the saved theme name onto a XAML theme. An unrecognised or empty value follows the
    /// Windows setting rather than silently forcing one of the two explicit themes.
    /// </summary>
    public static ElementTheme ResolveTheme(string? theme) =>
        theme?.Trim().ToLowerInvariant() switch
        {
            "light" => ElementTheme.Light,
            "dark" or Muesli.Windows.Services.Appearance.AppThemes.UltraDark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

    /// <summary>
    /// Applies the saved theme to a window's root element and keeps it in sync while the window
    /// lives. The root is used rather than an inner page so the custom title bar and every
    /// secondary window follow the same setting instead of staying on the system theme.
    /// </summary>
    public static void TrackTheme(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var closed = false;
        void Apply(string? theme)
        {
            // A save just before Close (setup's Finish) queues this after the window is gone.
            if (!closed && window.Content is FrameworkElement root)
            {
                root.RequestedTheme = ResolveTheme(theme);
            }
        }

        void OnSettingsChanged(object? sender, Muesli.Windows.Services.MuesliSettings settings) =>
            window.DispatcherQueue.TryEnqueue(() => Apply(settings.Theme));

        Apply(Settings.Load().Theme);
        Settings.Changed += OnSettingsChanged;
        window.Closed += (_, _) =>
        {
            closed = true;
            Settings.Changed -= OnSettingsChanged;
        };
    }

    /// <summary>
    /// Paints the OS caption buttons so they stay legible over an app-themed title bar. Shared by
    /// every window that sets <c>ExtendsContentIntoTitleBar</c>: the dashboard (P1-02) and, since
    /// P8-03, the setup window. High Contrast defers to the Windows colours rather than the app's.
    /// </summary>
    public static void ApplyCaptionButtonColors(AppWindow appWindow, ElementTheme actualTheme)
    {
        ArgumentNullException.ThrowIfNull(appWindow);
        var titleBar = appWindow.TitleBar;
        var uiSettings = new UISettings();
        var highContrast = new AccessibilitySettings().HighContrast;
        var isDark = actualTheme == ElementTheme.Dark;

        var foreground = highContrast
            ? uiSettings.GetColorValue(UIColorType.Foreground)
            : isDark ? Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xE6, 0x00, 0x00, 0x00);
        var hover = highContrast
            ? uiSettings.GetColorValue(UIColorType.Accent)
            : isDark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00);
        var pressed = highContrast
            ? uiSettings.GetColorValue(UIColorType.Accent)
            : isDark ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x2A, 0x00, 0x00, 0x00);

        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = pressed;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.InactiveBackgroundColor = Colors.Transparent;
        titleBar.InactiveForegroundColor = highContrast
            ? uiSettings.GetColorValue(UIColorType.Foreground)
            : isDark ? Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x66, 0x00, 0x00, 0x00);
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveForegroundColor = titleBar.InactiveForegroundColor;
    }

    public static void ApplyMeetingDetection(bool enabled)
    {
        if (enabled) MeetingDetection.Start();
        else MeetingDetection.Stop();
    }

    public static void ShowOnboarding(bool explicitResume = false)
    {
        if (Current is not App app) return;
        app.ShowOnboardingCore(explicitResume);
    }

    /// <summary>"What's New in Muesli": replays the walkthrough; a new release offers it with an invitation first.</summary>
    public static void ShowFeatureTour()
    {
        if (Window is MainWindow mainWindow)
        {
            mainWindow.ShowDashboard();
            mainWindow.StartFeatureTour();
        }
    }

    public static void ShowLiveTranscript() => LiveTranscript.ShowForActiveMeeting();

    public static void ShowComputerUseConfirmation(string preview, string notice)
    {
        if (Current is not App app) return;
        app._computerUseConfirmation?.Close();
        var window = new ComputerUseConfirmationWindow(preview, notice);
        TrackTheme(window);
        app._computerUseConfirmation = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(app._computerUseConfirmation, window))
            {
                app._computerUseConfirmation = null;
            }
        };
        window.Activate();
    }

    private async Task<bool> ConfirmComputerUseActionAsync(string question, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await UiDispatcher.EnqueueAsync(() =>
        {
            _computerUseConfirmation?.Close();
            var window = new ComputerUseConfirmationWindow(question, "Only this step is allowed. muesli asks again before any other risky step.");
            TrackTheme(window);
            _computerUseConfirmation = window;
            window.Closed += (_, _) =>
            {
                result.TrySetResult(window.Allowed);
                if (ReferenceEquals(_computerUseConfirmation, window)) _computerUseConfirmation = null;
            };
            window.Activate();
        }, token);
        using var registration = token.Register(() => UiDispatcher.TryEnqueue(() => _computerUseConfirmation?.Close()));
        return await result.Task.WaitAsync(token);
    }

    private async Task<string?> AskComputerUseQuestionAsync(string question, IReadOnlyList<string> options, CancellationToken token)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ComputerUseQuestionWindow? window = null;
        await UiDispatcher.EnqueueAsync(() =>
        {
            window = new ComputerUseQuestionWindow(question, options);
            TrackTheme(window);
            window.Closed += (_, _) => result.TrySetResult(window.Answer);
            window.Activate();
        }, token);
        using var registration = token.Register(() => UiDispatcher.TryEnqueue(() => window?.Close()));
        return await result.Task.WaitAsync(token);
    }

    private void StartFirstRunFlows()
    {
        var settings = Settings.Load();
        if (!settings.OnboardingCompleted)
        {
            var progress = new OnboardingProgressStore(Library.Profile.OnboardingProgressPath).Load();
            if (!progress.Deferred)
            {
                ShowOnboardingCore(explicitResume: false);
            }
        }
    }

    private async Task ShowSettingsProblemAsync(string problem)
    {
        if (_showsSettingsProblem) return;
        _showsSettingsProblem = true;
        try { await Dialogs.ShowWarningAsync(problem, "Settings Not Saved"); }
        catch (Exception exception) { _log.Error("The settings problem could not be shown.", exception); }
        finally { _showsSettingsProblem = false; }
    }

    private static bool SettingsCanBeSaved() => Settings.TrySave(static settings => settings);

    private void ShowOnboardingCore(bool explicitResume)
    {
        if (Settings.Load().OnboardingCompleted && !explicitResume)
        {
            return;
        }

        if (_onboarding is not null)
        {
            _onboarding.Activate();
            return;
        }

        var store = new OnboardingProgressStore(Library.Profile.OnboardingProgressPath);
        var progress = store.Load();
        if (progress.Deferred && !explicitResume)
        {
            return;
        }

        if (!SettingsCanBeSaved()) return;

        if (explicitResume && progress.Deferred)
        {
            store.Save(progress with
            {
                Deferred = false,
                LastStatus = ""
            });
        }

        // Setup is always dark, as on macOS (OnboardingWindow sets RequestedTheme on its root), so it
        // does not follow the app theme.
        _onboarding = new OnboardingWindow();
        _onboarding.Closed += (_, _) =>
        {
            var finished = _onboarding?.Completed == true;
            _onboarding = null;
            if (!finished)
            {
                // Closing setup defers it; the tray's "Resume setup" picks up at the saved step.
                store.Save(store.Load() with { Deferred = true });
                return;
            }
            // macOS skips the feature tour after a fresh setup and opens the workflow that was chosen.
            var useCase = OnboardingFlow.Parse(Settings.Load().OnboardingUseCase);
            // Open the dashboard once the setup window has finished closing.
            UiDispatcher.TryEnqueue(() =>
                (Window as MainWindow)?.ShowDashboard(useCase == OnboardingCapabilities.Meetings ? "meetings" : "dictations"));
        };
        _onboarding.Activate();
    }

    /// <summary>
    /// Presents the detected-meeting notification. The dedicated window owns its own surface, so a
    /// hidden or occluded dashboard no longer suppresses the prompt. For an already-joined meeting the
    /// only action is "Start Transcribing"; it never opens the meeting URL.
    /// </summary>
    private void PresentDetectedMeeting(WinUiDetectedMeeting detected)
    {
        if (detected.Meeting is not { } meeting || _meetingNotifications is null) return;
        if (MeetingDetectionApps.IsMuted(Settings.Load().MutedMeetingDetectionApps, meeting.ProcessName))
        {
            _log.Info($"Meeting detection muted for this app. app={MeetingDetectionApps.ForProcess(meeting.ProcessName)?.Id}");
            return;
        }
        var request = MeetingNotificationRequestFactory.FromDetectedMeeting(meeting);
        var callbacks = new MeetingNotificationCallbacks(
            OnAction: action => _ = HandleMeetingNotificationActionAsync(meeting, action),
            OnDismiss: () => { },
            OnAutoDismiss: () => _ = RepromptBrowserMeetingLaterAsync(meeting));
        _meetingNotifications.Present(request, callbacks);
    }

    /// <summary>
    /// A browser meeting whose prompt timed out unanswered is offered once more after the macOS
    /// cooldown, if it is still going on. Desktop meeting apps and dismissed prompts stay quiet.
    /// </summary>
    private async Task RepromptBrowserMeetingLaterAsync(DetectedMeeting meeting)
    {
        // Once per meeting: a prompt the user ignored twice is an answer.
        if (string.IsNullOrWhiteSpace(meeting.BrowserUrl) || !_repromptedMeetings.Add(meeting.Key)) return;
        await Task.Delay(MeetingDetectionSuppression.BrowserRepromptDelay);
        UiDispatcher.TryEnqueue(() =>
        {
            if (Meetings.IsRecording || Meetings.IsPaused || Meetings.IsBusy) return;
            _meetingNotifications?.Forget(meeting.Key);
            MeetingDetection.Reprompt(meeting.Key);
        });
    }

    private async Task HandleMeetingNotificationActionAsync(DetectedMeeting meeting, MeetingNotificationAction action)
    {
        try
        {
            if (action is MeetingNotificationAction.JoinAndRecord or MeetingNotificationAction.JoinOnly)
            {
                await LaunchMeetingUrlAsync(meeting);
            }

            // Join-only opens the meeting and never records or transcribes.
            if (action == MeetingNotificationAction.JoinOnly)
            {
                return;
            }

            await StartDetectedMeetingCaptureAsync(meeting);
        }
        catch (MeetingModelNotReadyException exception)
        {
            await ShowMeetingModelNeededAsync(exception);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            await ShowMeetingStartFailedAsync(exception);
        }
    }

    private static async Task LaunchMeetingUrlAsync(DetectedMeeting meeting)
    {
        if (MeetingUrlParser.TryParse(meeting.BrowserUrl) is { } url)
        {
            await global::Windows.System.Launcher.LaunchUriAsync(new Uri(url.JoinUrl));
        }
    }

    private async Task StartDetectedMeetingCaptureAsync(DetectedMeeting meeting)
    {
        await Meetings.StartMeetingAsync(meeting.Title, meeting.ProcessId);
        _autoStop = new MeetingAutoStopTracker(MeetingRecordingStartOrigin.DetectedMeeting, meeting.Key,
            sourcePlatform: meeting.Platform, sourceLink: meeting.BrowserUrl);
        _autoStop.Observe(meeting.Key, DateTimeOffset.UtcNow, meeting.Platform, meeting.BrowserUrl);
        MeetingDetection.TrackRecording(meeting);
        // macOS starts a detected meeting in the background (.backgroundPill): only the floating
        // pill appears. The live transcript is one hover or click away, not pushed over the call.
    }

#if DEBUG
    private static bool TryGetPreviewState(string option, string fallback, out string state)
    {
        state = fallback;
        var args = Environment.GetCommandLineArgs();
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!argument.StartsWith(option, StringComparison.OrdinalIgnoreCase)) continue;
            var separator = argument.IndexOf('=');
            if (separator >= 0 && separator < argument.Length - 1)
            {
                state = argument[(separator + 1)..];
            }
            else if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                state = args[index + 1];
            }

            return true;
        }

        return false;
    }

    private void ShowMeetingNotificationPreview(string state)
    {
        if (_meetingNotifications is null) return;
        // "completed" replays the real completion notice for the newest saved meeting, so View Notes
        // can be checked without recording. It shows a meeting that exists; it never invents one.
        if (string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
        {
            if (Library.History.LoadMeetings().MaxBy(meeting => meeting.CreatedAt) is { } newest)
                PresentMeetingCompleted(newest);
            else
                _log.Info("Meeting notification preview skipped: there is no saved meeting to show.");
            return;
        }

        var requests = MeetingNotificationRequestFactory.Preview(state);
        _log.Info($"Meeting notification preview requested. state={state}; count={requests.Count}");
        var callbacks = new MeetingNotificationCallbacks(
            OnAction: action => _log.Info($"Meeting notification preview action. state={state}; action={action}"),
            OnDismiss: () => { },
            OnAutoDismiss: () => { });
        _meetingNotifications.Present(requests[0], callbacks, bypassSuppression: true);
    }
#endif
}
