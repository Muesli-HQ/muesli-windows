namespace Muesli.Windows.Services;

/// <summary>
/// What the dictation shortcut produces. macOS ties this to the "voice notes" use case: the
/// shortcut records and saves to Dictations without pasting anywhere.
/// </summary>
public static class DictationOutputModes
{
    public const string Paste = "paste";
    public const string VoiceNote = "voice_note";

    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), VoiceNote, StringComparison.OrdinalIgnoreCase) ? VoiceNote : Paste;

    public static bool IsVoiceNote(MuesliSettings settings) => Normalize(settings.DictationOutputMode) == VoiceNote;
}

/// <summary>The saved microphone choice. Blank and the "System default microphone" row both mean Automatic.</summary>
public static class MicrophoneChoices
{
    /// <summary>The capture service's name for the current Windows default input.</summary>
    public const string SystemDefault = "System default microphone";

    /// <summary>The picker row for the Windows default input.</summary>
    public const string Automatic = "Automatic";

    /// <summary>A device name, or null for Automatic.</summary>
    public static string? Normalize(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ||
               trimmed.Equals(SystemDefault, StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals(Automatic, StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    /// <summary>
    /// The picker rows: Automatic, then each device. The capture service lists the Windows default
    /// as its own row, which is what Automatic already means, so it is not listed twice.
    /// </summary>
    public static IReadOnlyList<string> PickerRows(IEnumerable<string> devices) =>
        new[] { Automatic }
            .Concat(devices.Where(device => Normalize(device) is not null))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The picker row for a saved choice.</summary>
    public static string PickerRow(string? saved) => Normalize(saved) ?? Automatic;
}
