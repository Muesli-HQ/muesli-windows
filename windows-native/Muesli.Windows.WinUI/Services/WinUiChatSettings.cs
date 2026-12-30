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
    public static ChatSettingsCatalog Create(
        WinUiSettingsContext settings,
        WinUiModelsContext models,
        WinUiDictationContext dictation,
        WinUiLibraryContext library,
        Func<bool> listenForMeetingShortcut,
        Func<bool> isMeetingShortcutListening,
        Func<IReadOnlyList<string>>? microphones = null,
        Func<string, bool>? isShortcutFree = null) =>
        new(settings.Load, settings.Save, new ChatSettingsHost
        {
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
