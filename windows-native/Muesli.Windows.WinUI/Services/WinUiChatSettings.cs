using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// Connects the chat settings tool to this app: its microphones, templates and model services, and the live
/// keyboard shortcuts. The rules and the list of allowed settings are in Core.
/// </summary>
public static class WinUiChatSettings
{
    /// <param name="listenForMeetingShortcut">Installs or removes the meeting shortcut from the saved settings. False when Windows refused it.</param>
    /// <param name="microphones">Test seam for the connected microphones, duplicates included.</param>
    /// <param name="isShortcutFree">Test seam for the conflict check, which briefly registers the real key.</param>
    /// <param name="dialogs">Asks the user to approve a protected change. Without it none can be made.</param>
    /// <param name="open">Shows a control that only the user operates.</param>
    /// <param name="inspectModel">Test seam for asking a model server on this PC what it has.</param>
    public static ChatSettingsCatalog Create(
        WinUiSettingsContext settings,
        WinUiModelsContext models,
        WinUiDictationContext dictation,
        WinUiLibraryContext library,
        Func<bool> listenForMeetingShortcut,
        Func<bool> isMeetingShortcutListening,
        Func<IReadOnlyList<string>>? microphones = null,
        Func<string, bool>? isShortcutFree = null,
        Func<IAppDialogService?>? dialogs = null,
        IStartupRegistrationService? startup = null,
        Func<ChatSettingRoute, CancellationToken, Task<bool>>? open = null,
        Func<MuesliSettings, string, CancellationToken, Task<ChatModelCheck>>? inspectModel = null) =>
        new(settings.Load, settings.Save, new ChatSettingsHost
        {
            // The same dialog as everywhere in the app: closing it, Escape and Enter all mean no.
            Confirm = dialogs is null ? null : async (review, cancellationToken) =>
                await (dialogs() ?? throw new InvalidOperationException("There is no window to ask in yet."))
                    .ConfirmAsync(review.Message, review.Title, review.Approve, "Don't change", cancellationToken) == AppDialogChoice.Primary,
            Startup = startup,
            Open = open,
            InspectModel = inspectModel ?? ChatModelDiscovery.InspectAsync,
            Microphones = microphones ?? AudioCaptureService.ActiveMicrophoneNames,
            Templates = library.LoadMeetingTemplates,
            ModelStatus = model => models.TrySnapshot(model.Id)?.Status ?? TranscriptionModelStatus.Missing,
            IsShortcutFree = isShortcutFree ?? HotkeyConflictProbe.IsAdvisoryRegistrationAvailable,
            // Escape can cancel a held shortcut before anything records. Replacing the keyboard hook then would
            // lose the release, and the activation delay would start a recording nobody is holding.
            // IsTranscribing adds the time until the text is pasted.
            IsDictating = () => dictation.CanCancelWithEscape || dictation.IsTranscribing,
            ApplyDictationShortcut = () =>
            {
                dictation.RegisterHotkey();
                return dictation.IsHotkeyRegistered;
            },
            IsDictationShortcutListening = () => dictation.IsHotkeyRegistered,
            ApplyMeetingShortcut = listenForMeetingShortcut,
            IsMeetingShortcutListening = isMeetingShortcutListening,
            // The same calls as the Models page, so it and the engines hear about the change.
            SelectTranscriptionModel = models.SetActive,
            SelectCleanupModel = models.SetCleanupModel,
            SelectAcceleration = value => models.SetExecutionProvider(ExecutionProviderService.Parse(value))
        });
}
