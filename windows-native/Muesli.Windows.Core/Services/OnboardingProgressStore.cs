using System.IO;

namespace Muesli.Windows.Services;

/// <summary>Durable, non-secret resume metadata for the setup window.</summary>
public sealed class OnboardingProgressStore
{
    // 2: steps follow the macOS order; see OnboardingSteps.FromSchema1.
    public const int CurrentSchemaVersion = 2;
    private readonly AtomicJsonFile _json;
    private readonly string _path;
    private bool _writeSuppressed;

    public OnboardingProgressStore(string? path = null, Action<string>? report = null)
    {
        _path = Path.GetFullPath(path ??
            Muesli.Windows.Core.Profiles.MuesliProfilePaths.Current().OnboardingProgressPath);
        _json = new AtomicJsonFile(report);
    }

    public OnboardingProgress Load()
    {
        _writeSuppressed = false;
        var loaded = _json.Load(_path, new OnboardingProgress());
        if (loaded.Value.SchemaVersion > CurrentSchemaVersion)
        {
            _writeSuppressed = true;
            return new OnboardingProgress();
        }
        return loaded.Value with
        {
            SchemaVersion = CurrentSchemaVersion,
            Step = OnboardingSteps.Clamp(
                loaded.Value.SchemaVersion < 2 ? OnboardingSteps.FromSchema1(loaded.Value.Step) : loaded.Value.Step),
            LastStatus = (loaded.Value.LastStatus ?? "").Trim()[..Math.Min((loaded.Value.LastStatus ?? "").Trim().Length, 300)]
        };
    }

    public void Save(OnboardingProgress progress)
    {
        if (!_writeSuppressed)
            _json.Save(_path, progress with { SchemaVersion = CurrentSchemaVersion, Step = OnboardingSteps.Clamp(progress.Step) });
    }

    public void Clear()
    {
        // An empty durable record avoids a destructive delete while still clearing the resume gate.
        Save(new OnboardingProgress { Completed = true });
    }
}

public sealed record OnboardingProgress
{
    public const int LastStep = OnboardingSteps.Ready;
    public int SchemaVersion { get; init; } = OnboardingProgressStore.CurrentSchemaVersion;
    public int Step { get; init; }
    public bool Deferred { get; init; }
    public bool Completed { get; init; }
    public bool MicrophoneVerified { get; init; }
    public bool ModelsVerified { get; init; }
    public bool HotkeyVerified { get; init; }
    public bool PipelineVerified { get; init; }
    public string VerifiedMicrophone { get; init; } = "";
    public string VerifiedDictationModelId { get; init; } = "";
    public string VerifiedFinalModelId { get; init; } = "";
    public string? VerifiedLiveModelId { get; init; }
    public string VerifiedHotkey { get; init; } = "";
    public string LastStatus { get; init; } = "";
}

public sealed record OnboardingSelection(string? Microphone, string DictationModelId, string FinalModelId, string? LiveModelId, string Hotkey,
    string? UseCase = OnboardingUseCases.Everything);

public static class OnboardingProgressReconciler
{
    /// <summary>
    /// Clears only the verification evidence invalidated by a user selection change.
    /// A successful pipeline test is evidence for both the microphone and selected model
    /// roles, so either change invalidates it as well.
    /// </summary>
    public static OnboardingProgress InvalidateForSelectionChange(OnboardingProgress progress, OnboardingSelection before, OnboardingSelection after)
    {
        var microphoneChanged = !Same(before.Microphone, after.Microphone);
        var modelsChanged = !Same(before.DictationModelId, after.DictationModelId) ||
                            (OnboardingUseCases.IncludesMeetings(after.UseCase) &&
                             (!Same(before.FinalModelId, after.FinalModelId) || !Same(before.LiveModelId, after.LiveModelId)));
        var hotkeyChanged = !Same(before.Hotkey, after.Hotkey);
        if (!microphoneChanged && !modelsChanged && !hotkeyChanged)
            return progress;

        var status = microphoneChanged || modelsChanged
            ? "A microphone or model role changed; repeat the affected verification and local dictation test."
            : "Shortcut changed; check the current shortcut again.";
        return progress with
        {
            MicrophoneVerified = microphoneChanged ? false : progress.MicrophoneVerified,
            VerifiedMicrophone = microphoneChanged ? "" : progress.VerifiedMicrophone,
            ModelsVerified = modelsChanged ? false : progress.ModelsVerified,
            VerifiedDictationModelId = modelsChanged ? "" : progress.VerifiedDictationModelId,
            VerifiedFinalModelId = modelsChanged ? "" : progress.VerifiedFinalModelId,
            VerifiedLiveModelId = modelsChanged ? null : progress.VerifiedLiveModelId,
            HotkeyVerified = hotkeyChanged ? false : progress.HotkeyVerified,
            VerifiedHotkey = hotkeyChanged ? "" : progress.VerifiedHotkey,
            PipelineVerified = microphoneChanged || modelsChanged ? false : progress.PipelineVerified,
            LastStatus = status
        };
    }

    public static OnboardingProgress Reconcile(OnboardingProgress progress, OnboardingSelection selection, Func<string, bool> offlineReady, Func<string, bool> liveReady)
    {
        var microphone = Same(progress.VerifiedMicrophone, selection.Microphone);
        var hotkey = Same(progress.VerifiedHotkey, selection.Hotkey);
        // Match the setup checklist. A role outside this workflow may never have been downloaded.
        var dictation = !OnboardingUseCases.IncludesDictation(selection.UseCase) ||
                        (Same(progress.VerifiedDictationModelId, selection.DictationModelId) &&
                         offlineReady(selection.DictationModelId));
        var meetings = !OnboardingUseCases.IncludesMeetings(selection.UseCase) ||
                       (Same(progress.VerifiedFinalModelId, selection.FinalModelId) &&
                        Same(progress.VerifiedLiveModelId, selection.LiveModelId) &&
                        offlineReady(selection.FinalModelId) &&
                        (string.IsNullOrWhiteSpace(selection.LiveModelId) || liveReady(selection.LiveModelId)));
        var models = dictation && meetings;
        return progress with { MicrophoneVerified = progress.MicrophoneVerified && microphone, HotkeyVerified = progress.HotkeyVerified && hotkey, ModelsVerified = progress.ModelsVerified && models, PipelineVerified = progress.PipelineVerified && microphone && models };
    }
    // The system default microphone is saved as null and verified as "": both mean "no explicit device".
    private static bool Same(string? left, string? right) => string.Equals(left?.Trim() ?? "", right?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
}
