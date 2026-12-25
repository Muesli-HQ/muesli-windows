using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using NAudio.Wave;

namespace Muesli.Windows.Services;

public sealed record FailedDictation(
    Guid Id,
    DateTimeOffset StartedAt,
    double DurationSeconds,
    string ModelName,
    string FailureMessage,
    string? PartialTranscript = null)
{
    public string HistoryId => $"dict_{StartedAt.ToUnixTimeMilliseconds()}_{Id.ToString("N")[..12]}";
}

public enum DictationRecoveryFailure
{
    NoCapturedAudio,
    InvalidRecording,
    EmptyTranscript
}

public sealed class DictationRecoveryException(DictationRecoveryFailure failure) : Exception(Describe(failure))
{
    public DictationRecoveryFailure Failure { get; } = failure;

    private static string Describe(DictationRecoveryFailure failure) => failure switch
    {
        DictationRecoveryFailure.NoCapturedAudio => "The microphone did not capture any audio to recover.",
        DictationRecoveryFailure.InvalidRecording => "The saved recording is unavailable.",
        _ => "No text was recognized. The recording is still available."
    };
}

public sealed class DictationRecoveryStore(string directory)
{
    public const string DirectoryName = "Dictation Recovery";
    private const int EmptyWavBytes = 44;
    private const string AudioFileName = "audio.wav";
    private const string DetailsFileName = "failure.json";
    private const string TranscriptFileName = "transcript.txt";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Directory { get; } = Path.GetFullPath(directory);

    public string AudioPath(Guid id) => Path.Combine(SessionPath(id), AudioFileName);

    public FailedDictation Save(
        string wavPath,
        DateTimeOffset startedAt,
        double durationSeconds,
        string modelName,
        string failureMessage,
        string? partialTranscript = null)
    {
        RequireCapturedAudio(wavPath);
        var record = new FailedDictation(Guid.NewGuid(), startedAt, durationSeconds, modelName, failureMessage, partialTranscript);
        var session = SessionPath(record.Id);
        System.IO.Directory.CreateDirectory(session);
        try
        {
            LinkOrCopy(wavPath, AudioPath(record.Id));
        }
        catch
        {
            TryDeleteSession(session);
            throw;
        }

        TryWrite(session, TranscriptFileName, partialTranscript);
        TryWrite(session, DetailsFileName, JsonSerializer.Serialize(record, Json));
        return record;
    }

    public IReadOnlyList<FailedDictation> Recordings()
    {
        if (!System.IO.Directory.Exists(Directory)) return [];
        return System.IO.Directory.EnumerateDirectories(Directory)
            .Select(ReadSession)
            .OfType<FailedDictation>()
            .OrderByDescending(record => record.StartedAt)
            .ToList();
    }

    public string RequireAudio(Guid id)
    {
        var path = AudioPath(id);
        try { RequireCapturedAudio(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DictationRecoveryException)
        {
            throw new DictationRecoveryException(DictationRecoveryFailure.InvalidRecording);
        }

        return path;
    }

    public void Discard(Guid id)
    {
        var session = SessionPath(id);
        if (!System.IO.Directory.Exists(session)) return;
        if (IsLink(session)) throw new DictationRecoveryException(DictationRecoveryFailure.InvalidRecording);
        System.IO.Directory.Delete(session, recursive: true);
    }

    public void DiscardAll()
    {
        if (!System.IO.Directory.Exists(Directory)) return;
        if (IsLink(Directory)) throw new DictationRecoveryException(DictationRecoveryFailure.InvalidRecording);
        System.IO.Directory.Delete(Directory, recursive: true);
    }

    public static void RequireCapturedAudio(string wavPath)
    {
        var file = new FileInfo(wavPath);
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new DictationRecoveryException(DictationRecoveryFailure.InvalidRecording);
        if (file.Length <= EmptyWavBytes) throw new DictationRecoveryException(DictationRecoveryFailure.NoCapturedAudio);
    }

    private string SessionPath(Guid id) => Path.Combine(Directory, id.ToString().ToUpperInvariant());

    private FailedDictation? ReadSession(string session)
    {
        if (!Guid.TryParse(Path.GetFileName(session), out var id) || IsLink(session)) return null;
        try { RequireCapturedAudio(AudioPath(id)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DictationRecoveryException) { return null; }
        return ReadDetails(session, id) ?? DescribeWithoutDetails(session, id);
    }

    private static FailedDictation? ReadDetails(string session, Guid id)
    {
        try
        {
            var record = JsonSerializer.Deserialize<FailedDictation>(File.ReadAllText(Path.Combine(session, DetailsFileName)), Json);
            return record?.Id == id ? record : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static FailedDictation DescribeWithoutDetails(string session, Guid id)
    {
        var audio = Path.Combine(session, AudioFileName);
        string? transcript = null;
        try { transcript = File.ReadAllText(Path.Combine(session, TranscriptFileName)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return new FailedDictation(
            id,
            new DateTimeOffset(File.GetLastWriteTime(audio)),
            DurationSeconds(audio),
            "",
            "This recording could not be transcribed.",
            string.IsNullOrWhiteSpace(transcript) ? null : transcript);
    }

    internal static double DurationSeconds(string wavPath)
    {
        try
        {
            using var reader = new WaveFileReader(wavPath);
            return reader.TotalTime.TotalSeconds;
        }
        catch (Exception exception) when (exception is IOException or FormatException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void TryWrite(string session, string name, string? text)
    {
        if (text is null) return;
        var path = Path.Combine(session, name);
        try
        {
            File.WriteAllText(path + ".tmp", text, new UTF8Encoding(false));
            File.Move(path + ".tmp", path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(path + ".tmp"); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TryDeleteSession(string session)
    {
        try { System.IO.Directory.Delete(session, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    internal static void LinkOrCopy(string source, string destination)
    {
        if (OperatingSystem.IsWindows() && CreateHardLink(destination, source, IntPtr.Zero)) return;
        File.Copy(source, destination);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [SupportedOSPlatform("windows")]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
