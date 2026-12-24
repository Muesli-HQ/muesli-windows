using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Insights;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed record Acknowledgement(string Name, string Description, bool HasDivider = true);

public partial class AboutPageViewModel(
    WinUiLibraryContext library,
    WinUiSettingsContext settings,
    IClipboardService clipboard,
    IFilePickerService filePickers,
    IAppDialogService dialogs,
    Action resumeSetup,
    Action replayTour) : ObservableObject
{
    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly RuntimeDiagnosticsService _diagnostics = new();
    private readonly AppLogService _log = new();
    private readonly SupportBundleService _supportBundle = new();
    private readonly SignedUpdateService _updates = new(UpdateHttp);

    private readonly string _assemblyVersion = typeof(App).Assembly.GetName().Version?.ToString() ?? "unavailable";
    private bool _fillingChoices;

    [ObservableProperty] public partial string Version { get; private set; } = "";
    [ObservableProperty] public partial string VersionTooltip { get; private set; } = "";
    [ObservableProperty] public partial string ProfilePath { get; private set; } = library.Profile.RootDirectory;
    [ObservableProperty] public partial string LogDirectory { get; private set; } = library.Profile.LogDirectory;
    [ObservableProperty] public partial string ModelCachePath { get; private set; } = "";
    [ObservableProperty] public partial string RuntimeSummary { get; private set; } = "Loading diagnostics…";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial UpdateGuidance Updates { get; private set; } = UpdateGuidance.For(false, false);
    [ObservableProperty] public partial string UpdateStatus { get; private set; } = "";
    [ObservableProperty] public partial int? WordMilestone { get; private set; }
    [ObservableProperty] public partial bool PromptsForReports { get; set; }
    [ObservableProperty] public partial bool SharesUsageAnalytics { get; set; }

    public bool CanShare => WordMilestone is not null;
    public bool HasUpdateStatus => UpdateStatus.Length > 0;

    public IReadOnlyList<Acknowledgement> Acknowledgements { get; } =
    [
        new("sherpa-onnx by the Next-gen Kaldi team",
            "On-device speech stack powering Parakeet, Whisper, Qwen3 ASR and Cohere transcription, Silero VAD, and speaker diarization.", HasDivider: false),
        new("ONNX Runtime by Microsoft", "Runs the speech models on this PC."),
        new("Whisper.net and whisper.cpp", "Shows words while you are still dictating."),
        new("LLamaSharp and llama.cpp", "Runs the optional transcript cleanup models on this PC."),
        new("NAudio by Mark Heath", "Microphone and system audio capture."),
        new("MCP C# SDK", "Connects chat to MCP servers and reads streamed tool replies."),
        new("Windows App SDK and WinUI by Microsoft", "The app’s interface and Windows integration."),
        new("Nunito Sans by the Nunito Sans Project Authors",
            "The app’s typeface, shared with muesli.works. SIL Open Font License included with the app.")
    ];

    public async Task LoadAsync()
    {
        var assembly = typeof(App).Assembly;
        Version = assembly.GetName().Version is { } parsed ? $"v{parsed.ToString(3)}" : "Version unavailable";
        VersionTooltip = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Trim() is { Length: > 0 } product
            ? $"Build {product}"
            : $"Build {_assemblyVersion}";
        ModelCachePath = _diagnostics.ModelCacheDirectory;

        var current = settings.Load();
        _fillingChoices = true;
        PromptsForReports = current.EnableAutomaticDiagnosticIssuePrompts;
        SharesUsageAnalytics = current.ShareUsageAnalytics;
        _fillingChoices = false;
        Updates = UpdateGuidance.For(
            hasSignedChannel: !string.IsNullOrWhiteSpace(current.UpdateManifestUrl) && !string.IsNullOrWhiteSpace(current.UpdatePublisherPublicKeySha256),
            IsStoreInstall());
        UpdateStatus = Updates.Message;

        WordMilestone = ContributionShare.CompletedWordMilestone(await Task.Run(() => library.ReadSnapshot().DictationWords));
        await RefreshAsync();
    }

    partial void OnWordMilestoneChanged(int? value) => OnPropertyChanged(nameof(CanShare));

    partial void OnUpdateStatusChanged(string value) => OnPropertyChanged(nameof(HasUpdateStatus));

    partial void OnPromptsForReportsChanged(bool value) => Save(current => current with { EnableAutomaticDiagnosticIssuePrompts = value });

    partial void OnSharesUsageAnalyticsChanged(bool value) => Save(current => current with { ShareUsageAnalytics = value });

    private void Save(Func<MuesliSettings, MuesliSettings> change)
    {
        if (_fillingChoices) return;
        try
        {
            settings.Save(change(settings.Load()));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Report($"The setting couldn’t be saved: {exception.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task PostOnLinkedInAsync()
    {
        if (WordMilestone is not { } words) return;
        try
        {
            await clipboard.SetTextAsync(ContributionShare.Message(words));
            Report("The post is on your clipboard. Paste it into LinkedIn.");
        }
        catch (Exception exception)
        {
            Report($"The post couldn’t be copied: {WinUiClipboardService.DescribeFailure(exception)}", isError: true);
        }

        await OpenAsync(ContributionShare.LinkedInUrl(words));
    }

    [RelayCommand]
    private Task PostOnXAsync() => WordMilestone is { } words ? OpenAsync(ContributionShare.TweetUrl(words)) : Task.CompletedTask;

    [RelayCommand]
    private Task DonateAsync() => OpenAsync(new Uri(ContributionShare.DonateUrl));

    [RelayCommand]
    private Task OpenSourceCodeAsync() => OpenAsync(new Uri(ContributionShare.GitHubUrl));

    [RelayCommand]
    private Task UpdateAsync(CancellationToken cancellationToken) =>
        Updates.Link is { } link ? OpenAsync(link) : CheckForUpdatesAsync(cancellationToken);

    private async Task OpenAsync(Uri link)
    {
        if (!await global::Windows.System.Launcher.LaunchUriAsync(link)) Report($"{link.Host} couldn’t be opened.", isError: true);
    }

    private void Report(string message, bool isError = false)
    {
        IsStatusError = isError;
        StatusMessage = message;
        IsStatusOpen = true;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            IsBusy = true;
            var current = settings.Load();
            var result = await _diagnostics.InspectAsync(
                current.EnableLocalCleanup,
                current.DictationModelId,
                current.FinalMeetingModelId,
                current.LiveMeetingModelId);
            RuntimeSummary = result.Summary;
            ModelCachePath = result.ModelCacheDirectory;
        }
        catch (Exception exception)
        {
            RuntimeSummary = $"Diagnostics could not be completed: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenLogs() => _log.OpenLogDirectory();

    [RelayCommand]
    private void OpenDataDirectory()
    {
        Directory.CreateDirectory(ProfilePath);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = ProfilePath, UseShellExecute = true });
    }

    [RelayCommand]
    private void OpenModelCache() => _diagnostics.OpenModelCacheDirectory();

    [RelayCommand]
    private async Task CopyDiagnosticsAsync(CancellationToken cancellationToken)
    {
        // Prompt 9 CR-01: Clipboard.SetContent throws COMException 0x800401D0 while another
        // process holds the clipboard open. Uncaught, AsyncRelayCommand rethrows it on the UI
        // context and App.UnhandledException (App.xaml.cs:89-90) lets the shell terminate.
        try
        {
            await clipboard.SetTextAsync(RuntimeSummary, cancellationToken);
            Report("Diagnostics copied to the clipboard.");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Report($"Could not copy diagnostics: {WinUiClipboardService.DescribeFailure(exception)}", isError: true);
        }
    }

    private async Task CheckForUpdatesAsync(CancellationToken cancellationToken)
    {
        try
        {
            UpdateStatus = "Checking…";
            var current = settings.Load();
            var result = await _updates.CheckAsync(
                _assemblyVersion,
                current.UpdateManifestUrl,
                current.UpdateSignatureUrl,
                current.UpdatePublisherPublicKeySha256,
                cancellationToken);
            UpdateStatus = result.Message ?? result.Availability.ToString();
        }
        catch (OperationCanceledException)
        {
            UpdateStatus = "";
        }
        catch (Exception exception)
        {
            UpdateStatus = $"The update check could not complete: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportSupportBundleAsync(CancellationToken cancellationToken)
    {
        try
        {
            IsBusy = true;
            var current = settings.Load();
            var runtime = await _diagnostics.InspectAsync(
                current.EnableLocalCleanup,
                current.DictationModelId,
                current.FinalMeetingModelId,
                current.LiveMeetingModelId);
            var request = new SupportBundleRequest(
                new SupportBundleEnvironment(
                    Version,
                    RuntimeInformation.FrameworkDescription,
                    RuntimeInformation.OSDescription,
                    RuntimeInformation.ProcessArchitecture.ToString(),
                    DescribePackageIdentity()),
                WindowsSupportBundleFacts.CollectAudioDevices(),
                new SupportBundleSettingsSummary(
                    current.Theme,
                    current.DictationModelId,
                    current.FinalMeetingModelId,
                    current.LiveMeetingModelId,
                    current.EnableLocalCleanup,
                    current.MeetingSummaryProvider,
                    current.CrashReportingEnabled,
                    !string.IsNullOrWhiteSpace(current.ResolvedOpenAIApiKey),
                    !string.IsNullOrWhiteSpace(current.ResolvedOpenRouterApiKey),
                    !string.IsNullOrWhiteSpace(current.OllamaEndpoint)),
                runtime);
            var bundle = _supportBundle.Build(request, _log.LogDirectory, DateTimeOffset.Now);

            var choice = await dialogs.ShowPreviewAsync(
                bundle.Text,
                "Support bundle preview",
                "Save bundle…",
                "Cancel",
                cancellationToken);
            if (choice != AppDialogChoice.Primary)
            {
                return;
            }

            var target = await filePickers.PickSaveFileAsync(
                new FilePickerRequest(
                    "Save support bundle",
                    [".txt"],
                    $"muesli-support-{DateTime.Now:yyyyMMdd-HHmmss}.txt"),
                cancellationToken);
            if (target is null)
            {
                return;
            }

            await File.WriteAllTextAsync(target.Path, bundle.Text, cancellationToken);
            Report($"Support bundle saved to {target.Path}.");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Report($"Could not export support bundle: {exception.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool IsStoreInstall()
    {
        try
        {
            return global::Windows.ApplicationModel.Package.Current.SignatureKind == global::Windows.ApplicationModel.PackageSignatureKind.Store;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string DescribePackageIdentity()
    {
        try
        {
            var identity = global::Windows.ApplicationModel.Package.Current.Id;
            return $"{identity.Name} {identity.Version} ({identity.Architecture})";
        }
        catch
        {
            return "Unpackaged (no package identity)";
        }
    }

    [RelayCommand]
    private void ResumeSetup() => resumeSetup();

    [RelayCommand]
    private void ReplayFeatureTour() => replayTour();
}
