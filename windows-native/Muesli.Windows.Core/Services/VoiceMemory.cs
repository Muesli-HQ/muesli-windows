using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using SherpaOnnx;

namespace Muesli.Windows.Services;

// No profile data on meeting records. Only explicitly enrolled speakers reach disk.
public sealed partial class VoiceMemory
{
    public static VoiceMemory Local { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Muesli", "VoiceMemory", ProfileKey()));

    private static string ProfileKey()
    {
        var path = Muesli.Windows.Core.Profiles.MuesliProfilePaths.Current().RootDirectory;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    }
    private readonly string _root;
    private readonly object _gate = new();
    private const int RecentMeetingLimit = 8;
    private const int SamplesPerProfile = 8;
    private readonly OrderedDictionary<string, Dictionary<string, float[]>> _recent = new();
    // A scan may still be in native code when the user clears samples or turns recognition off.
    private long _generation;
    internal long Generation => Volatile.Read(ref _generation);
    private string Marker => Path.Combine(_root, "enabled");
    private string Store => Path.Combine(_root, "profiles.bin");
    internal VoiceMemory(string root) => _root = root;
    private sealed record Profile(string Name, string Model, float[] Vector, string? Source = null);
    public bool Enabled => OperatingSystem.IsWindows() && File.Exists(Marker);

    public void Enable(bool enabled)
    {
        lock (_gate)
        {
            if (enabled)
            {
                Directory.CreateDirectory(_root);
                File.WriteAllText(Marker, "1");
            }
            else
            {
                SetAutomatic(false);
                ClearRecent();
                if (File.Exists(Marker)) File.Delete(Marker);
            }
        }
    }

    private List<Profile> Read()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!File.Exists(Store)) return [];
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Store), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<List<Profile>>(bytes) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Write(List<Profile> profiles)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (profiles.Count == 0) { File.Delete(Store); return; }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profiles);
        var temp = Store + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, Store, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }

    public string[] Names()
    {
        lock (_gate) return Read().Select(p => p.Name).Distinct().Order().ToArray();
    }

    public void Forget(string name)
    {
        lock (_gate)
        {
            var profiles = Read();
            if (profiles.RemoveAll(p => p.Name == name) > 0) Write(profiles);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            ClearRecent();
            if (Directory.Exists(_root)) File.Delete(Store);
        }
    }

    public void ClearRecent()
    {
        lock (_gate)
        {
            _generation++;
            _recent.Clear();
        }
    }

    private static string Key(string id, string text) =>
        id + "/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim())));

    internal bool Cache(string id, string text, Dictionary<string, float[]> speakers, long? generation = null)
    {
        lock (_gate)
        {
            if (!Enabled || speakers.Count == 0 || (generation.HasValue && generation != _generation)) return false;
            RemoveCachedMeeting(id);
            if (_recent.Count >= RecentMeetingLimit) _recent.RemoveAt(0);
            _recent.Add(Key(id, text), speakers);
            return true;
        }
    }

    public void Drop(string id)
    {
        lock (_gate)
        {
            _generation++;
            RemoveCachedMeeting(id);
        }
    }

    private void RemoveCachedMeeting(string id)
    {
        var key = _recent.Keys.FirstOrDefault(k => k.StartsWith(id + "/", StringComparison.Ordinal));
        if (key != null) _recent.Remove(key);
    }

    public bool Remember(string id, string text, string label, string name)
    {
        lock (_gate)
        {
            name = name.Trim();
            if (!Enabled || name.Length is 0 or > 100 || name.Any(char.IsControl) || name.Contains('$') ||
                !_recent.TryGetValue(Key(id, text), out var speakers) ||
                !speakers.TryGetValue(label.Trim(), out var vector) || Unit(vector) is not { } normalized)
                return false;
            var profiles = Read();
            var source = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + "/" + label.Trim().ToUpperInvariant())));
            var model = NativeDiarizationClient.EmbeddingModelSha256;
            var canonical = profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Name ?? name;
            var previous = profiles.FirstOrDefault(p => p.Source == source);
            if (previous?.Name == canonical && previous.Model == model) return false;
            // A correction moves this explicit sample instead of teaching two people the same voice.
            profiles.RemoveAll(p => p.Source == source || (p.Name == canonical && p.Model != model));
            while (profiles.Count(p => p.Name == canonical) >= SamplesPerProfile)
                profiles.RemoveAt(profiles.FindIndex(p => p.Name == canonical));
            profiles.Add(new(canonical, model, normalized, source));
            Write(profiles);
            return true;
        }
    }

    internal static float[]? Unit(float[] v)
    {
        var length = MathF.Sqrt(v.Sum(x => x * x));
        return float.IsFinite(length) && length > 0 ? v.Select(x => x / length).ToArray() : null;
    }

    internal void Capture(MeetingSessionJournal journal, string text, string path, List<DiarizedSegment> raw,
        List<DiarizedSegment> timeline, LiveMeetingDiarizationSession? live)
    {
        // A continuation is persisted and deleted under the prior meeting ID.
        // Its new session's speaker numbers have no standalone meeting to own them.
        if (journal.ResumedMeeting is not null) return;
        var generation = Generation;
        if (!Enabled || raw.Count == 0 || string.IsNullOrWhiteSpace(text)) return;
        if (live is null && (!NativeDiarizationClient.IsReady || !NativeDiarizationClient.IsRuntimeAvailable)) return;
        var vectors = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        using var reader = live is null ? new AudioFileReader(path) : null;
        if (reader != null && (reader.WaveFormat.Channels != 1 || reader.WaveFormat.SampleRate != 16000)) return;
        using var extractor = reader is null ? null : CreateExtractor();
        foreach (var (speaker, label) in TranscriptFormatter.Labels(timeline).Take(32))
        {
            if (generation != Generation) return;
            if (!text.Contains("] " + label + ":", StringComparison.Ordinal)) continue;
            var turns = raw.Where(s => s.SpeakerId == speaker).OrderByDescending(s => s.EndMs - s.StartMs).ToArray();
            if (turns.Sum(s => (long)s.EndMs - s.StartMs) < 3000) continue;
            if (live != null)
            {
                if (live.Voice(speaker) is { } v) vectors[label] = v;
                continue;
            }
            // Whole-file fallback: take only a clean, bounded turn from the original system track.
            var turn = turns.FirstOrDefault(s => s.EndMs - s.StartMs >= 3000 &&
                !raw.Any(other => other.SpeakerId != speaker && other.StartMs < s.EndMs && other.EndMs > s.StartMs));
            if (turn is null) continue;
            reader!.Position = (long)turn.StartMs * 16 * reader.WaveFormat.BlockAlign;
            var audio = new float[Math.Min(5000, turn.EndMs - turn.StartMs) * 16];
            if (reader.Read(audio, 0, audio.Length) != audio.Length) continue;
            vectors[label] = Embed(extractor!, audio);
        }
        Cache(journal.SessionId, text, vectors, generation);
    }

    private static SpeakerEmbeddingExtractor CreateExtractor() => new(new SpeakerEmbeddingExtractorConfig
    {
        Model = NativeDiarizationClient.EmbeddingModelPath,
        Provider = "cpu",
        NumThreads = NativeDiarizationClient.CpuThreadCount
    });

    private static float[] Embed(SpeakerEmbeddingExtractor extractor, float[] samples)
    {
        using var stream = extractor.CreateStream();
        stream.AcceptWaveform(LiveMeetingDiarizationSession.SampleRate, samples);
        stream.InputFinished();
        return extractor.Compute(stream);
    }
}
