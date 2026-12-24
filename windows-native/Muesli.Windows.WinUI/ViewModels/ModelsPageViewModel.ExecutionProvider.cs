using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>One selectable execution provider.</summary>
public sealed record ProviderOption(
    string Value,
    string Label,
    string Description,
    bool IsEnabled);

public sealed partial class CleanupModelItem : ObservableObject
{
    private const string EnglishOnly = "Languages: English";

    private readonly CleanupModelDefinition _model;
    private CleanupModelSnapshot _files;
    private CleanupModelActivity _activity = CleanupModelActivity.Idle;
    private bool _cleansUpOnThisPc;

    public CleanupModelItem(CleanupModelSnapshot files)
    {
        _files = files;
        _model = files.Model;
        IsLegacy = _model.Id is CleanupModelCatalog.S1MiniId or CleanupModelCatalog.QwenBasicId;
        SizeLabel = ModelDownloadFormatting.Bytes(_model.SizeBytes);
        LanguageLine = IsLegacy ? $"{_model.LanguageSupport} · {_model.License}" : EnglishOnly;
        LogoPath = _model.Id switch
        {
            CleanupModelCatalog.QwenBasicId => "vendor/qwen-logo.png",
            CleanupModelCatalog.S1MiniId => "vendor/superwhisper-logo.png",
            _ => "Square44x44Logo.targetsize-256.png"
        };
    }

    public string Id => _model.Id;
    public string DisplayName => _model.DisplayName;
    public string Summary => _model.Summary;
    public string LanguageLine { get; }
    public string SizeLabel { get; }
    public string LogoPath { get; }
    public bool IsLegacy { get; }

    public bool IsActive => _files is { IsInstalled: true, IsSelected: true } && _cleansUpOnThisPc;
    public bool ShowDownloadedChip => _files.IsVerified && !IsActive;
    public bool IsDeleting => _activity.Running == CleanupOperationKind.Delete;
    public bool CanPause => _activity.Running == CleanupOperationKind.Download;
    public bool IsPauseEnabled => CanPause && !_activity.IsPausing;
    public string PauseLabel => _activity.IsPausing ? "Pausing…" : "Pause";
    public bool CanPrepare => !_activity.IsBusy && !_files.IsVerified;
    public string PrepareLabel => _files.IsInstalled ? "Repair" : "Download";
    public bool CanSelect => !_activity.IsBusy && _files.IsVerified && !IsActive;
    public bool CanDelete => !_activity.IsBusy && _files.IsInstalled && !IsActive;
    public string DeleteLabel => $"Delete {DisplayName}";
    public bool HasActions => CanPrepare || CanPause || CanSelect || CanDelete;

    public bool ShowStatusBlock => CanPause || _activity.IsPaused;
    public bool ShowProgressBar => _activity.Transfer is not null;
    public double ProgressValue => (_activity.Transfer?.Fraction ?? 0) * 100;
    public bool ShowProgressPaused => _activity.IsPaused;

    public string StatusPrimary => _activity switch
    {
        { IsPaused: true } => TranscriptionModelLifecycleService.PausedDetail,
        { Transfer: null } => "Preparing download…",
        { Transfer.Phase: ModelDownloadPhase.Downloading } => ModelTransferText.FileLine(_activity.Transfer),
        _ => "Verifying…"
    };

    public string StatusDetail => _activity.Transfer is { } transfer ? ModelTransferText.Detail(transfer) : "";
    public bool HasStatusDetail => StatusDetail.Length > 0;

    public string FailureMessage => _activity.Failure;
    public bool HasFailure => FailureMessage.Length > 0;

    public string StateNote => IsActive
        ? "In use for cleanup, so it can’t be deleted. Choose another model for that first."
        : _files is { IsInstalled: true, IsVerified: false } && !_activity.IsBusy
            ? "These files haven’t been checked. Repair checks them, and downloads the model again if something is wrong."
            : "";

    public bool HasStateNote => StateNote.Length > 0;

    public string AccessibleName => IsActive
        ? $"{DisplayName}. Cleanup active."
        : ShowDownloadedChip
            ? $"{DisplayName}. Downloaded."
            : DisplayName;

    internal void ShowFiles(CleanupModelSnapshot files, bool cleansUpOnThisPc)
    {
        _files = files;
        _cleansUpOnThisPc = cleansUpOnThisPc;
        ShowActivity(CleanupModelOperations.Shared.ActivityOf(Id));
    }

    internal void ShowActivity(CleanupModelActivity activity)
    {
        _activity = activity;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>
/// Execution-provider control and cleanup-model lifecycle for the Models page. Kept in its own
/// partial file so the family-card logic in <see cref="ModelsPageViewModel"/> stays readable.
/// </summary>
public partial class ModelsPageViewModel
{
    private readonly Dictionary<string, CleanupModelItem> _cleanupById = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cudaPackCancellation;

    [ObservableProperty]
    public partial IReadOnlyList<ProviderOption> ProviderOptions { get; private set; } = [];

    /// <summary>DirectML is deliberately not selectable; its status is reported in diagnostics.</summary>
    public string DirectMlStatusLine => ExecutionProviderService.DirectMlUnsupportedReason;

    private bool _providerInitialized;

    [ObservableProperty] public partial string SelectedProviderValue { get; set; } = "auto";
    [ObservableProperty] public partial bool IsProviderBusy { get; private set; }
    public bool CanChangeProvider => !IsProviderBusy;

    partial void OnIsProviderBusyChanged(bool value) => OnPropertyChanged(nameof(CanChangeProvider));
    [ObservableProperty] public partial bool IsRestartRequired { get; private set; }
    [ObservableProperty] public partial string RestartRequiredMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsCudaPackInstalled { get; private set; }
    [ObservableProperty] public partial string AccelerationStatusLine { get; private set; } = "";
    [ObservableProperty] public partial string AccelerationDetailText { get; private set; } = "";
    [ObservableProperty] public partial string CudaPackStatusLine { get; private set; } = "";
    [ObservableProperty] public partial bool IsAccelerationDetailsOpen { get; set; }
    [ObservableProperty] public partial IReadOnlyList<CleanupModelItem> CleanupItems { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<CleanupModelItem> LegacyCleanupItems { get; private set; } = [];
    [ObservableProperty] public partial bool IsLegacyCleanupOpen { get; set; }

    public bool CanInstallCudaPack => true;
    public bool CanDeleteCudaPack => IsCudaPackInstalled;
    public string InstallCudaPackLabel => IsCudaPackInstalled ? "Reinstall" : "Install";

    partial void OnSelectedProviderValueChanged(string value)
    {
        if (_disposed || !_providerInitialized) return;
        var preference = ExecutionProviderService.Parse(value);
        if (ExecutionProviderService.ToSettingValue(preference) ==
            ExecutionProviderService.ToSettingValue(ExecutionProviderService.Preference))
        {
            RefreshAcceleration();
            return;
        }

        _models.SetExecutionProvider(preference);
        RefreshAcceleration();
        ShowStatus(
            ExecutionProviderService.RestartRequired(preference)
                ? $"Execution provider set to {ExecutionProviderService.LabelFor(preference)}. Restart Muesli to apply it."
                : $"Execution provider set to {ExecutionProviderService.LabelFor(preference)}.");
    }

    [RelayCommand]
    private async Task InstallCudaPackAsync(CancellationToken cancellationToken)
    {
        if (IsProviderBusy) return;
        IsProviderBusy = true;
        _cudaPackCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var meter = new ModelTransferMeter();
            var progress = new Progress<ModelDownloadProgress>(value =>
            {
                ShowStatus(meter.Describe(value), ModelStatusTone.Informational);
                RefreshAcceleration();
            });
            var result = await _models.PrepareCudaPackAsync(progress, _cudaPackCancellation.Token);
            ShowStatus(result.Text);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("CUDA acceleration pack installation cancelled.", ModelStatusTone.Informational);
        }
        catch (Exception exception)
        {
            ShowStatus($"CUDA acceleration pack failed: {exception.Message}", ModelStatusTone.Error);
        }
        finally
        {
            _cudaPackCancellation?.Dispose();
            _cudaPackCancellation = null;
            IsProviderBusy = false;
            RefreshAcceleration();
        }
    }

    [RelayCommand]
    private void CancelCudaPack() => _cudaPackCancellation?.Cancel();

    [RelayCommand]
    private async Task VerifyCudaPackAsync()
    {
        try
        {
            var verification = await _models.VerifyCudaPackAsync(CancellationToken.None);
            ShowStatus(verification.Diagnostic,
                verification.IsValid ? ModelStatusTone.Success : ModelStatusTone.Error);
        }
        catch (Exception exception)
        {
            ShowStatus($"CUDA acceleration pack verification failed: {exception.Message}", ModelStatusTone.Error);
        }
        finally
        {
            RefreshAcceleration();
        }
    }

    [RelayCommand]
    private async Task DeleteCudaPackAsync()
    {
        if (!IsCudaPackInstalled) return;
        var choice = await _dialogs.ConfirmAsync(
            "Delete the downloaded CUDA acceleration pack? The packaged CPU runtime keeps working, and the pack can be installed again later.",
            "Delete CUDA acceleration pack",
            CancellationToken.None);
        if (choice != AppDialogChoice.Primary) return;
        try
        {
            await _models.DeleteCudaPackAsync(CancellationToken.None);
            ShowStatus("CUDA acceleration pack deleted.");
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not delete the CUDA acceleration pack: {exception.Message}", ModelStatusTone.Error);
        }
        finally
        {
            RefreshAcceleration();
        }
    }

    /// <summary>
    /// Discards the cached GPU verdict so the next transcription re-runs the real warm-up
    /// qualification. Used after a driver or GPU change.
    /// </summary>
    [RelayCommand]
    private void RequalifyGpu()
    {
        ExecutionProviderService.ResetQualification();
        ShowStatus("GPU qualification cleared. The next transcription re-runs a real warm-up inference on the GPU provider.");
        RefreshAcceleration();
    }

    [RelayCommand]
    private async Task RestartAsync()
    {
        try
        {
            var reason = await global::Windows.ApplicationModel.Core.CoreApplication.RequestRestartAsync("");
            if (reason == global::Windows.ApplicationModel.Core.AppRestartFailureReason.RestartPending)
            {
                ShowStatus("Restarting Muesli.");
            }
            else
            {
                ShowStatus($"Muesli could not restart automatically ({reason}). Quit Muesli from the tray and start it again.", ModelStatusTone.Error);
            }
        }
        catch (Exception exception)
        {
            ShowStatus($"Muesli could not restart automatically: {exception.Message}. Quit Muesli from the tray and start it again.", ModelStatusTone.Error);
        }
    }

    private void RefreshAcceleration()
    {
        if (_disposed) return;
        var status = _models.ProviderStatus();
        var telemetry = ExecutionProviderService.Snapshot();

        _providerInitialized = false;
        var options = new List<ProviderOption>
        {
            new("auto", "Automatic (recommended)",
                "Uses measured GPU acceleration where it is faster and falls back to CPU for the same model.",
                true),
            new("cpu", "CPU only",
                "Uses the packaged CPU runtime for every transcription path.",
                true)
        };
        var cudaAvailable = status.CudaPackVerified &&
                            status.NvidiaRuntimeComplete &&
                            status.NvidiaAdapterDetected &&
                            status.CudaDriverPresent;
        if (cudaAvailable || status.Requested == ExecutionProviderPreference.Cuda)
        {
            options.Add(new ProviderOption(
                "cuda",
                cudaAvailable ? "NVIDIA CUDA" : "NVIDIA CUDA (unavailable)",
                cudaAvailable
                    ? "Uses the verified CUDA acceleration pack and the installed CUDA 12 / cuDNN 9 runtime."
                    : "The saved CUDA preference is retained, but Muesli will use CPU until the runtime requirements are satisfied.",
                cudaAvailable));
        }

        ProviderOptions = options;
        SelectedProviderValue = ExecutionProviderService.ToSettingValue(status.Requested);
        _providerInitialized = true;
        IsCudaPackInstalled = status.CudaPackInstalled;
        IsRestartRequired = status.RestartRequired;
        RestartRequiredMessage = status.RestartRequired
            ? "The requested execution provider differs from the runtime already loaded in this process. Restart Muesli to switch."
            : "";

        var active = status.LoadedRuntime switch
        {
            "cuda" => "NVIDIA CUDA",
            "cpu" => "CPU",
            _ => "Unavailable"
        };
        // A CUDA-capable runtime may be loaded while Automatic still chooses CPU for the
        // selected model. Report runtime loading separately from measured inference.
        var offlineProvider = ExecutionProviderService.ActiveProvider(ExecutionProviderRole.OfflineTranscription) switch
        {
            "cuda" => "NVIDIA CUDA",
            "cpu" => "CPU",
            _ => "not measured"
        };
        AccelerationStatusLine = $"Requested: {status.RequestedLabel} · Runtime loaded: {active}";
        CudaPackStatusLine = status.CudaPackInstalled
            ? status.CudaPackVerified
                ? $"CUDA acceleration pack {CudaAccelerationPack.PackVersion} installed and SHA-256 verified."
                : "CUDA acceleration pack is installed but failed SHA-256 verification."
            : $"CUDA acceleration pack not installed ({CudaAccelerationPack.SizeLabel} download from the pinned sherpa-onnx 1.13.4 release archive).";

        AccelerationDetailText = string.Join(
            Environment.NewLine,
            $"Requested provider: {status.RequestedLabel}",
            $"Loaded runtime: {active}",
            $"Last offline inference provider: {offlineProvider}",
            $"Adapter: {status.AdaptersLabel}",
            $"Runtime: {status.LoadedRuntimeLabel} · sherpa-onnx {CudaAccelerationPack.SherpaRuntimeVersion} · ONNX Runtime {CudaAccelerationPack.OnnxRuntimeVersion}",
            status.NvidiaRuntimeComplete
                ? $"CUDA/cuDNN: CUDA {CudaAccelerationPack.CudaVersion} / cuDNN {CudaAccelerationPack.CudnnVersion} dependencies resolved"
                : $"CUDA/cuDNN: missing {string.Join(", ", status.MissingNvidiaFiles)}",
            $"Provider status: {status.Summary}",
            status.RestartRequired ? $"Restart required: {RestartRequiredMessage}" : "",
            $"DirectML: not available · {status.DirectMlReason}",
            $"Last model load: {(telemetry.LastModelLoadMs is long load ? $"{load} ms" : "not measured")}",
            telemetry.LastWarmInferenceMs is long warm && telemetry.LastWarmAudioMs is int audio and > 0
                ? $"Warm transcription: {warm} ms for {audio} ms audio · real-time factor {warm / (double)audio:0.000}"
                : "Warm transcription: not measured yet",
            telemetry.LastFallbackReason is { Length: > 0 } fallback ? $"Fallback: {fallback}" : "Fallback: none",
            telemetry.LastGpuEvidence is { Length: > 0 } evidence ? $"GPU evidence: {evidence}" : "GPU evidence: none",
            status.RuntimeDiagnostic);

        OnPropertyChanged(nameof(CanDeleteCudaPack));
        OnPropertyChanged(nameof(InstallCudaPackLabel));
    }

    [RelayCommand]
    private void SelectCleanupModel(CleanupModelItem? item)
    {
        if (item is null || !item.CanSelect) return;
        var saved = TrySave(() =>
        {
            var settings = _settings.Load();
            if (!CleansUpOnThisPc(settings)) _settings.Save(settings with { CleanupSource = SummaryProviderDisclosure.Local });
            _models.SetCleanupModel(item.Id);
        });
        if (!saved) return;
        ReloadCleanup();
        Announced?.Invoke($"{item.DisplayName} is now used for cleanup.");
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PrepareCleanupAsync(CleanupModelItem? item) => item is null
        ? Task.CompletedTask
        : CleanupModelOperations.Shared.RunAsync(
            item.Id,
            CleanupOperationKind.Download,
            (progress, token) => _models.PrepareCleanupAsync(item.Id, progress, token));

    [RelayCommand]
    private void PauseCleanup(CleanupModelItem? item)
    {
        if (item is not null) CleanupModelOperations.Shared.Pause(item.Id);
    }

    [RelayCommand]
    private async Task DeleteCleanupAsync(CleanupModelItem? item, CancellationToken cancellationToken)
    {
        if (item is null || !item.CanDelete) return;
        var choice = await _dialogs.ConfirmAsync(
            "The downloaded model files will be removed from this PC. You can download the model again later.",
            $"Delete \"{item.DisplayName}\"?",
            cancellationToken);
        if (choice != AppDialogChoice.Primary) return;
        var deleted = await CleanupModelOperations.Shared.RunAsync(
            item.Id,
            CleanupOperationKind.Delete,
            (_, token) => _models.DeleteCleanupAsync(item.Id, token));
        if (deleted) Announced?.Invoke($"{item.DisplayName} was deleted.");
    }

    private static bool CleansUpOnThisPc(MuesliSettings settings) => settings.CleanupSource == SummaryProviderDisclosure.Local;

    private void OnCleanupActivityChanged(object? sender, CleanupModelActivityChange change) =>
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            if (change.FilesChanged) ReloadCleanup();
            else if (_cleanupById.TryGetValue(change.ModelId, out var item)) item.ShowActivity(CleanupModelOperations.Shared.ActivityOf(change.ModelId));
        });

    private void ReloadCleanup()
    {
        if (_disposed) return;
        var cleansUpOnThisPc = CleansUpOnThisPc(_models.Settings);
        foreach (var files in _models.CleanupSnapshots())
        {
            if (!_cleanupById.TryGetValue(files.Model.Id, out var item)) _cleanupById[files.Model.Id] = item = new CleanupModelItem(files);
            item.ShowFiles(files, cleansUpOnThisPc);
        }

        if (CleanupItems.Count > 0) return;
        CleanupItems = InCatalogOrder(isLegacy: false);
        LegacyCleanupItems = InCatalogOrder(isLegacy: true);
        IsLegacyCleanupOpen = LegacyCleanupItems.Any(item => item.IsActive);
    }

    private IReadOnlyList<CleanupModelItem> InCatalogOrder(bool isLegacy) => CleanupModelCatalog.Models
        .Select(model => _cleanupById[model.Id])
        .Where(item => item.IsLegacy == isLegacy)
        .ToList();
}
