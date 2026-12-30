namespace Muesli.Windows.Services.Chat;

/// <summary>What the GPU setting can offer on this PC, without paths or driver diagnostics.</summary>
/// <param name="Requested">The preference this process started with.</param>
/// <param name="Loaded">The runtime that is really loaded.</param>
/// <param name="CudaProblem">Why NVIDIA CUDA cannot be chosen, or null when it can.</param>
/// <param name="NeedsRestart">Whether a saved preference only applies after Muesli restarts.</param>
public sealed record ChatAcceleration(string Requested, string Loaded, string? CudaProblem, Func<string, bool> NeedsRestart)
{
    public static ChatAcceleration Inspect()
    {
        var status = ExecutionProviderService.Inspect();
        var problem = !status.NvidiaAdapterDetected || !status.CudaDriverPresent ? "No NVIDIA GPU with a CUDA driver was found on this PC."
            : !status.CudaPackInstalled ? "The NVIDIA acceleration pack is not installed. The user can install it in Models."
            : !status.CudaPackVerified ? "The NVIDIA acceleration pack did not pass verification. The user can reinstall it in Models."
            : !status.NvidiaRuntimeComplete ? "Required NVIDIA CUDA 12 or cuDNN 9 files are missing."
            : null;
        return new ChatAcceleration(ExecutionProviderService.ToSettingValue(status.Requested), status.LoadedRuntimeLabel, problem, saved =>
        {
            var choice = ExecutionProviderService.Parse(saved);
            // Without a GPU runtime every choice runs on the same CPU build, as the Models page says.
            return choice != status.Requested && (status.LoadedRuntime == "cuda" || ExecutionProviderService.RestartRequired(choice));
        });
    }
}

/// <summary>
/// The live parts of the app that chat settings depend on. Everything is asked again for each request, so a
/// device that was unplugged or a model that was deleted is never offered from an earlier answer. The defaults
/// read this PC and change nothing outside the settings file.
/// </summary>
public sealed record ChatSettingsHost
{
    /// <summary>Connected microphones by name, with duplicates kept: Muesli saves the name, so two alike cannot be told apart.</summary>
    public Func<IReadOnlyList<string>> Microphones { get; init; } = () => [];
    /// <summary>Read live status for verified files, which can still be busy or lack a runtime.</summary>
    public Func<TranscriptionModelDefinition, TranscriptionModelStatus>? ModelStatus { get; init; }
    public Func<TranscriptionModelDefinition, bool> IsModelReady { get; init; } = TranscriptionModelReadiness.IsVerified;
    public Func<StreamingModelDefinition, bool> IsLiveModelReady { get; init; } = StreamingModelInstaller.HasValidVerificationStamp;
    public Func<CleanupModelDefinition, bool> IsCleanupModelReady { get; init; } = model => new CleanupModelInstaller(model).IsVerified;
    public Func<bool> IsCleanupEngineAvailable { get; init; } = () => NativeTextCleanupService.IsRuntimeAvailable;
    public Func<string, bool> IsCleanupModelInstalled { get; init; } = id => CleanupModelCatalog.ResolveInstalledModelPath(id) is not null;

    /// <summary>The user's own templates. Only names and ids are ever returned, never the instructions.</summary>
    public Func<IReadOnlyList<PersistedMeetingTemplate>> Templates { get; init; } = () => [];
    public Func<ChatAcceleration> Acceleration { get; init; } = ChatAcceleration.Inspect;

    /// <summary>False when another app already owns this shortcut.</summary>
    public Func<string, bool> IsShortcutFree { get; init; } = _ => true;

    /// <summary>The dictation shortcut is held, or something it or a voice command started has not finished.</summary>
    public Func<bool> IsDictating { get; init; } = () => false;

    /// <summary>Listens for the saved shortcut again. False when Windows refused it.</summary>
    public Func<bool> ApplyDictationShortcut { get; init; } = () => true;
    public Func<bool> ApplyMeetingShortcut { get; init; } = () => true;
    public Func<bool> IsDictationShortcutListening { get; init; } = () => true;
    public Func<bool> IsMeetingShortcutListening { get; init; } = () => true;

    // The app's own way to save these also tells the Models page and the engines. Null saves the settings only.
    public Action<string, bool>? SelectTranscriptionModel { get; init; }
    public Action<string>? SelectCleanupModel { get; init; }
    public Action<string>? SelectAcceleration { get; init; }
}
