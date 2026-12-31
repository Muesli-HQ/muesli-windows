namespace Muesli.Windows.Services;

/// <summary>
/// macOS "Privacy mode" (<c>ContentPrivacy</c>) for dictation: a private dictation is pasted as
/// usual but is not saved to history, keeps no audio and feeds no dictionary suggestions. A dictation
/// is private if the mode was on at any moment from its start until it is saved, which
/// <c>WinUiSettingsContext.WasPrivateSince</c> answers.
/// </summary>
public static class DictationPrivacy
{
    /// <summary>
    /// Status after a private dictation was pasted. It carries none of the pill's success or error
    /// words, so the pill returns to idle as it does after any inserted dictation.
    /// </summary>
    public const string InsertedStatus = "Dictation inserted (privacy mode)";

    /// <summary>Status when a private dictation had no app to paste into and went to the clipboard.</summary>
    public const string CopiedStatus = "Dictation copied (privacy mode, not saved)";
}
