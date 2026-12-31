using Muesli.Windows.Core.Contracts;

namespace Muesli.Windows.Services;

/// <summary>
/// The choices made in setup, kept in step with settings changed elsewhere while its window is open.
/// </summary>
/// <param name="opened">The saved settings when setup opened.</param>
public sealed class OnboardingDraft(MuesliSettings opened)
{
    /// <summary>The settings setup last saw saved: only a choice that differs from them is an edit.</summary>
    private MuesliSettings _saved = opened;

    /// <summary>What setup shows: its own edits over the settings it last saw.</summary>
    public MuesliSettings Current { get; set; } = opened;

    /// <summary>The user set Launch at login in setup, rather than setup reading it from Windows.</summary>
    public bool StartAtLoginChosen { get; private set; }

    public void ChooseStartAtLogin(bool enabled)
    {
        StartAtLoginChosen = true;
        Current = Current with { StartAtLogin = enabled };
    }

    /// <summary>
    /// Saves what setup edited since the last save, then takes over whatever was changed elsewhere.
    /// Returns <paramref name="progress"/> without the checks that were passed with a microphone,
    /// model or shortcut that is no longer the selected one.
    /// </summary>
    /// <param name="update">The settings context's <c>Update</c>: applies a change to the latest settings.</param>
    /// <param name="changedElsewhere">Whether <see cref="Current"/> now has a choice setup does not show yet.</param>
    public OnboardingProgress Save(
        Func<Func<MuesliSettings, MuesliSettings>, MuesliSettings> update,
        OnboardingProgress progress,
        out bool changedElsewhere)
    {
        var edited = Current;
        var before = _saved;
        var effective = update(latest => latest with
        {
            UserName = Merge(settings => settings.UserName, latest),
            OnboardingUseCase = Merge(settings => settings.OnboardingUseCase, latest),
            MicrophoneName = Merge(settings => settings.MicrophoneName, latest),
            MeetingMicrophoneName = Merge(settings => settings.MeetingMicrophoneName, latest),
            DictationModelId = Merge(settings => settings.DictationModelId, latest),
            FinalMeetingModelId = Merge(settings => settings.FinalMeetingModelId, latest),
            LiveMeetingModelId = Merge(settings => settings.LiveMeetingModelId, latest),
            Hotkey = Merge(settings => settings.Hotkey, latest),
            DictationRecordingMode = Merge(settings => settings.DictationRecordingMode, latest),
            MeetingSummaryProvider = Merge(settings => settings.MeetingSummaryProvider, latest),
            StartAtLogin = Merge(settings => settings.StartAtLogin, latest),
            ShowFloatingIndicator = Merge(settings => settings.ShowFloatingIndicator, latest)
        });
        Current = _saved = effective;
        changedElsewhere = Choices(edited) != Choices(effective);
        return OnboardingProgressReconciler.InvalidateForSelectionChange(progress, SelectionOf(edited), SelectionOf(effective));

        T Merge<T>(Func<MuesliSettings, T> read, MuesliSettings latest) =>
            EqualityComparer<T>.Default.Equals(read(edited), read(before)) ? read(latest) : read(edited);
    }

    /// <summary>
    /// Tells Windows about Launch at login once setup finishes, but only when it was set in setup.
    /// Otherwise Windows already has the state the user gave it in Settings or in Windows itself.
    /// </summary>
    public Task ApplyStartAtLoginAsync(IStartupRegistrationService startup, MuesliSettings finished) =>
        StartAtLoginChosen ? startup.SetEnabledAsync(finished.StartAtLogin) : Task.CompletedTask;

    /// <summary>The choices that setup's checks were made with.</summary>
    public static OnboardingSelection SelectionOf(MuesliSettings settings) =>
        new(settings.MicrophoneName, settings.DictationModelId, settings.FinalMeetingModelId, settings.LiveMeetingModelId, settings.Hotkey, settings.OnboardingUseCase);

    private static (OnboardingSelection, string, string, string, string?, string, bool, bool) Choices(MuesliSettings settings) =>
        (SelectionOf(settings), settings.DictationRecordingMode, settings.UserName, settings.OnboardingUseCase, settings.MeetingMicrophoneName,
            settings.MeetingSummaryProvider, settings.StartAtLogin, settings.ShowFloatingIndicator);
}
