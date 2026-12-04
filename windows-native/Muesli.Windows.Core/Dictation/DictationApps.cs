using System.IO;

namespace Muesli.Windows.Services;

/// <summary>
/// The app a dictation was pasted into, as stored on the dictation (schema 2). The executable path
/// is carried only while the dictation is saved, so the app's icon can be kept; it is never stored.
/// </summary>
public sealed record DictationApp(string Id, string Name, string? ExecutablePath = null);

/// <summary>
/// How the receiving app is named. The id is the executable's file name, lower case and without
/// ".exe", because it is stable across versions and languages: filters and per-app formatting key on
/// it. The name is what the user sees, from the executable's version resource.
/// </summary>
public static class DictationApps
{
    public static string? NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = Path.GetFileName(id.Trim());
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^4];
        return trimmed.Length == 0 ? null : trimmed.ToLowerInvariant();
    }

    public static string? NormalizeName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    /// <summary>
    /// Names an executable. The file description is the app's own name for itself ("Slack",
    /// "Google Chrome"); the product name comes next; the bare file name is the last resort.
    /// </summary>
    public static DictationApp? FromExecutable(string? executablePath, string? fileDescription, string? productName)
    {
        if (NormalizeId(executablePath) is not { } id) return null;
        var name = NormalizeName(fileDescription) ?? NormalizeName(productName) ?? Path.GetFileNameWithoutExtension(executablePath!.Trim());
        return new DictationApp(id, name, executablePath!.Trim());
    }
}
