using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class AboutPageViewModel(
    WinUiLibraryContext library,
    WinUiSettingsContext settings,
    IClipboardService clipboard,
    IFilePickerService filePickers,
    IAppDialogService dialogs,
    Action resumeSetup,
    Action replayTour) : ObservableObject
{
#if !MUESLI_STORE
    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
#endif
    private readonly RuntimeDiagnosticsService _diagnostics = new();
    private readonly AppLogService _log = new();
    private readonly SupportBundleService _supportBundle = new();
#if !MUESLI_STORE
    private readonly SignedUpdateService _updates = new(UpdateHttp);
#endif
    [ObservableProperty] public partial string Version { get; private set; } = "";
    [ObservableProperty] public partial string AssemblyVersion { get; private set; } = "";
    [ObservableProperty] public partial string RuntimeVersion { get; private set; } = "";
    [ObservableProperty] public partial string VersionTooltip { get; private set; } = "";
    [ObservableProperty] public partial string ProfilePath { get; private set; } = library.Profile.RootDirectory;
    [ObservableProperty] public partial string LogDirectory { get; private set; } = library.Profile.LogDirectory;
    [ObservableProperty] public partial string DataDirectory { get; private set; } = library.Profile.DataDirectory;
    [ObservableProperty] public partial string SettingsFilePath { get; private set; } = library.Profile.SettingsPath;
    [ObservableProperty] public partial string ModelCachePath { get; private set; } = "";
    [ObservableProperty] public partial string RuntimeSummary { get; private set; } = "Loading diagnostics…";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string UpdateStatus { get; private set; } =
#if MUESLI_STORE
        "Updates are managed by Microsoft Store.";
#else
        "Updates are manual. Release notes are the update channel.";
#endif
    public async Task LoadAsync()
    {
        var assembly = typeof(App).Assembly;
        var version = assembly.GetName().Version;
        Version = version is { } parsed ? $"v{parsed.ToString(3)}" : "Version unavailable";
        AssemblyVersion = version?.ToString() ?? "unavailable";
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Trim();
        if (!string.IsNullOrWhiteSpace(informational) &&
            !string.Equals(informational, AssemblyVersion, StringComparison.Ordinal))
        {
            VersionTooltip = $"Product {informational} · Assembly {AssemblyVersion}";
        }
        else
        {
            VersionTooltip = $"Assembly {AssemblyVersion}";
        }

        RuntimeVersion = RuntimeInformation.FrameworkDescription;
        // Shown so the user can go there, so these are the places File Explorer can see. The log is a
        // file this installation wrote, so its folder is where Windows keeps the app's own files.
        LogDirectory = File.Exists(_log.CurrentLogPath) ? PhysicalPath.FolderOf(_log.CurrentLogPath) : library.Profile.LogDirectory;
        ProfilePath = Path.GetDirectoryName(LogDirectory) ?? library.Profile.RootDirectory;
        DataDirectory = library.Profile.DataDirectory;
        SettingsFilePath = PhysicalPath.Of(library.Profile.SettingsPath);
        ModelCachePath = _diagnostics.ModelCacheDirectory;

#if !MUESLI_STORE
        var update = settings.Load();
        UpdateStatus = string.IsNullOrWhiteSpace(update.UpdateManifestUrl) ||
                       string.IsNullOrWhiteSpace(update.UpdatePublisherPublicKeySha256)
            ? "Updates are manual. Release notes are the update channel."
            : "An automatic update channel is configured. Use Check for updates.";
#endif
        await RefreshAsync();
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
            IsStatusError = false;
            StatusMessage = "Diagnostics copied to the clipboard.";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            IsStatusError = true;
            StatusMessage = $"Could not copy diagnostics: {WinUiClipboardService.DescribeFailure(exception)}";
        }
        IsStatusOpen = true;
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync(CancellationToken cancellationToken)
    {
        try
        {
            IsBusy = true;
#if MUESLI_STORE
            UpdateStatus = "Checking Microsoft Store…";
            UpdateStatus = await StoreUpdates.CheckAsync();
#else
            var current = settings.Load();
            var result = await _updates.CheckAsync(
                AssemblyVersion,
                current.UpdateManifestUrl,
                current.UpdateSignatureUrl,
                current.UpdatePublisherPublicKeySha256,
                cancellationToken);
            UpdateStatus = result.Message ?? result.Availability.ToString();
#endif
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            UpdateStatus = $"The update check could not complete: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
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
                    RuntimeVersion,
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
            IsStatusError = false;
            StatusMessage = $"Support bundle saved to {target.Path}.";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            IsStatusError = true;
            StatusMessage = $"Could not export support bundle: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        IsStatusOpen = true;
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
