using System.Buffers.Binary;
using System.IO;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services.Persistence;

/// <summary>
/// What is in a library folder, asked without following links out of it, and the exact names Muesli
/// gives the files it writes there. The names are what a deletion goes by, so they are matched whole: a
/// name that only resembles one of them belongs to someone else.
/// </summary>
public static class LibraryFiles
{
    public const string DataFolder = "data";
    public const string RetranscriptionFolder = "retranscription";
    public const string CapturesFolder = "captures";
    public const string RecordingsFolder = "recordings";
    public const string InProgressFolder = "in-progress";

    internal static readonly string[] DatabaseCompanionNames =
        [PersistencePaths.DatabaseFileName + "-wal", PersistencePaths.DatabaseFileName + "-shm", PersistencePaths.DatabaseFileName + "-journal"];

    /// <summary>The folders a library is made of, relative to its root.</summary>
    internal static readonly string[] KnownFolders =
    [
        DataFolder,
        Path.Combine(DataFolder, RetranscriptionFolder),
        CapturesFolder,
        Path.Combine(CapturesFolder, RecordingsFolder),
        Path.Combine(CapturesFolder, InProgressFolder)
    ];

    // ---- Generated names --------------------------------------------------------------------------

    private const string Unique = "[0-9a-f]{32}";
    private const string Milliseconds = "[0-9]{10,}";
    private const string Meeting = "meet_" + Milliseconds + "_[0-9a-f]{8}";

    /// <summary>A copy being written beside its final name.</summary>
    private const string BeingWritten = @"(?:\." + Unique + @"\.tmp)?";

    /// <summary>A WAV file a capture is written to while it records.</summary>
    private static readonly string LiveCapture =
        $"(?:(?:{Regex.Escape(MeetingSessionJournalStore.MicrophoneCapturePrefix)}|{Regex.Escape(MeetingSessionJournalStore.SystemCapturePrefix)}){Milliseconds}-" +
        $@"|meeting-mic-merged-|meeting-system-normalized-){Unique}\.wav";

    /// <summary>A clip that earlier builds cut beside a recording. They are now in <see cref="MeetingGapAudio"/>.</summary>
    private const string ClipBesideRecording = @"\.muesli-gap-" + Unique + @"\.wav";

    private static readonly Regex MeetingFolder = Whole(Meeting);

    private static readonly Regex RecordingFile = Whole(
        $@"(?:microphone|system)(?:-resume-{Meeting}(?:-combined)?)?\.wav{BeingWritten}|{ClipBesideRecording}");

    private static readonly Regex SessionFile = Whole(
        $@"{Json(@"session\.json")}|(?:microphone|system)-(?:part-[0-9]{{4,}}|final)\.wav{BeingWritten}|{LiveCapture}|{ClipBesideRecording}");

    /// <summary>A file of one dictation alone, unlike last-dictation.wav, which the next one replaces.</summary>
    private static readonly string SingleDictation =
        $@"last-dictation\.wav\.{Unique}\.tmp|{Regex.Escape(DictationTemporaryAudioPolicy.SegmentPrefix)}{Milliseconds}-{Unique}\.wav" +
        $@"|{Regex.Escape(DictationTemporaryAudioPolicy.MergedPrefix)}{Unique}\.wav";

    private static readonly Regex SingleDictationFile = Whole(SingleDictation);

    private static readonly Regex CaptureFile = Whole($@"last-dictation\.wav|{SingleDictation}|{LiveCapture}");

    private static readonly Regex RetranscriptionFile = Whole(Json($@"{Meeting}-(?:candidate|notes-stale)\.json"));

    private static readonly Regex WaveformFile = Whole($@"[0-9a-f]{{64}}\.json{BeingWritten}");

    private static readonly Regex GapClipFile = Whole($@"muesli-gap-{Unique}\.wav");

    private static readonly Regex SharePreviewFile = Whole($@"muesli-activity-preview-{Unique}\.png");

    /// <summary>A folder Muesli names after a meeting, for its recordings or its recovery files.</summary>
    internal static bool IsMeetingFolderName(string name) => MeetingFolder.IsMatch(name);

    internal static bool IsRecordingFileName(string name) => RecordingFile.IsMatch(name);

    internal static bool IsSessionFileName(string name) => SessionFile.IsMatch(name);

    internal static bool IsSingleDictationFileName(string name) => SingleDictationFile.IsMatch(name);

    internal static bool IsCaptureFileName(string name) => CaptureFile.IsMatch(name);

    internal static bool IsRetranscriptionFileName(string name) => RetranscriptionFile.IsMatch(name);

    internal static bool IsWaveformFileName(string name) => WaveformFile.IsMatch(name);

    internal static bool IsGapClipFileName(string name) => GapClipFile.IsMatch(name);

    internal static bool IsSharePreviewFileName(string name) => SharePreviewFile.IsMatch(name);

    private static Regex Whole(string pattern) => new($@"\A(?:{pattern})\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// A file kept by <see cref="AtomicJsonFile"/>, with the backup, temporary and quarantined names it uses.
    /// An unreadable backup is quarantined too, under its own name.
    /// </summary>
    private static string Json(string name) =>
        $@"(?:{name}(?:\.bak|\.{Unique}\.recovery\.tmp|(?:\.bak)?\.corrupt-[0-9]{{8}}-[0-9]{{9}}-{Unique}\.json)?|\.{name}\.{Unique}\.tmp)";

    // ---- Questions about files --------------------------------------------------------------------

    /// <summary>
    /// A path's attributes, or null when nothing is there. Unlike <see cref="File.Exists"/>, a path that
    /// is there but may not be looked at throws instead of looking absent.
    /// </summary>
    public static FileAttributes? AttributesOf(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public static bool IsLink(FileAttributes attributes) => attributes.HasFlag(FileAttributes.ReparsePoint);

    public static bool IsLinkedDirectory(string path) =>
        AttributesOf(path) is { } attributes && attributes.HasFlag(FileAttributes.Directory) && IsLink(attributes);

    /// <summary>
    /// The link on the way to a folder: the folder itself or any folder above it, up to the drive. Null
    /// when there is none. A path's own attributes say nothing about the folders above it, and through a
    /// link anywhere on the way the same path names files in someone else's folder.
    /// </summary>
    public static string? FindLink(string directory)
    {
        for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); current is not null; current = Path.GetDirectoryName(current))
        {
            if (AttributesOf(current) is { } attributes && IsLink(attributes)) return current;
        }

        return null;
    }

    /// <summary>
    /// For cleanup that picks files by pattern and can simply be left out: whether the folder is reached
    /// through a link, or that cannot be told.
    /// </summary>
    public static bool MayBeBehindLink(string directory)
    {
        try
        {
            return FindLink(directory) is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether a file is a Muesli database, read from its header. SQLite is not asked, because opening a
    /// database can create files beside it.
    /// </summary>
    internal static bool IsMuesliDatabase(string path)
    {
        const int applicationIdOffset = 68;
        var header = new byte[applicationIdOffset + sizeof(int)];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
               header.AsSpan().StartsWith("SQLite format 3\0"u8) &&
               BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(applicationIdOffset)) == PersistenceSchema.ApplicationId;
    }

    /// <summary>
    /// The size of everything stored in the library's own folders. Links are not followed, and a file
    /// that disappears or is refused while counting is left out: this is a display figure.
    /// </summary>
    public static long MeasureBytes(string libraryDirectory, CancellationToken cancellationToken = default)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        long total = 0;
        foreach (var folder in new[] { DataFolder, CapturesFolder })
        {
            var directory = new DirectoryInfo(Path.Combine(libraryDirectory, folder));
            if (!directory.Exists) continue;
            foreach (var file in directory.EnumerateFiles("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { total += file.Length; }
                catch (IOException) { }
            }
        }

        return total;
    }

    public static string FormatSize(long bytes) => TranscriptionModelLifecycleService.FormatBytes(bytes);
}
