namespace Muesli.Windows.Services;

/// <summary>A meeting's recording references: source list, microphone and system-audio paths.</summary>
public sealed record MeetingRecordingPaths(string SourcePath, string? MicrophonePath, string? SystemPath)
{
    public static MeetingRecordingPaths None { get; } = new("", null, null);

    public static MeetingRecordingPaths Of(PersistedMeeting? meeting) => meeting is null
        ? None
        : new(meeting.SourcePath ?? "", meeting.MicrophoneAudioPath, meeting.SystemAudioPath);

    /// <summary>True while the meeting still plays the same microphone and system files.</summary>
    public bool SameFilesAs(PersistedMeeting meeting) =>
        string.Equals(MicrophonePath, meeting.MicrophoneAudioPath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SystemPath, meeting.SystemAudioPath, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Which audio files one capture added to a meeting, so "Don't Keep Audio" removes only those.
/// A fresh meeting's capture is all of its audio. A resumed meeting keeps its earlier files
/// untouched and adds <c>*-resume-&lt;session&gt;.wav</c> tracks plus <c>*-combined.wav</c> playback
/// tracks (earlier recording followed by the new one); those are the capture's files.
/// </summary>
public static class MeetingRecordingCapture
{
    private const string CombinedSuffix = "-combined";

    public static IReadOnlyList<string> CaptureFiles(PersistedMeeting saved, PersistedMeeting? prior)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var earlier = new HashSet<string>(
            new[] { prior?.MicrophoneAudioPath, prior?.SystemAudioPath }.OfType<string>(),
            StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        foreach (var path in new[] { saved.MicrophoneAudioPath, saved.SystemAudioPath })
        {
            if (string.IsNullOrWhiteSpace(path) || earlier.Contains(path)) continue;
            files.Add(path);
            if (Path.GetFileNameWithoutExtension(path).EndsWith(CombinedSuffix, StringComparison.OrdinalIgnoreCase))
                files.Add(UnjoinedPart(path));
        }
        return files;
    }

    public static IReadOnlyList<(string Joined, IReadOnlyList<string> Parts)> JoinedTracks(PersistedMeeting saved, PersistedMeeting? prior) =>
        new[] { (Joined: saved.MicrophoneAudioPath, Earlier: prior?.MicrophoneAudioPath), (Joined: saved.SystemAudioPath, Earlier: prior?.SystemAudioPath) }
            .Where(track => track is { Joined: { } joined, Earlier: { } earlier } &&
                !string.Equals(joined, earlier, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileNameWithoutExtension(joined).EndsWith(CombinedSuffix, StringComparison.OrdinalIgnoreCase))
            .Select(track => (track.Joined!, (IReadOnlyList<string>)[track.Earlier!, UnjoinedPart(track.Joined!)]))
            .ToList();

    public static string WithoutParts(string? sourcePath, IReadOnlyCollection<string> parts) => string.Join(
        "; ",
        (sourcePath ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(path => !parts.Contains(path, StringComparer.OrdinalIgnoreCase)));

    private static string UnjoinedPart(string joined) => Path.Combine(
        Path.GetDirectoryName(joined) ?? "",
        Path.GetFileNameWithoutExtension(joined)[..^CombinedSuffix.Length] + Path.GetExtension(joined));
}
