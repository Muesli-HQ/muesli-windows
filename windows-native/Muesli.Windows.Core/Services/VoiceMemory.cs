using System.Security.Cryptography;
using System.Text;
using Muesli.Windows.Services.Persistence;
using NAudio.Wave;
using SherpaOnnx;

namespace Muesli.Windows.Services;

// No profile data on meeting records. Only explicitly enrolled speakers reach disk.
public sealed partial class VoiceMemory
{
    public static VoiceMemory Local { get; } = new();
    private string _root = "";
    private SqliteVoiceProfileStore? _profiles;
    private (string Name, float[] Vector)[]? _known;
    private SqliteVoiceProfileStore Profiles => _profiles ?? throw new InvalidOperationException("No voice library is open.");

    private VoiceMemory() { }

    internal VoiceMemory(string root, MuesliDatabase database)
    {
        _root = root;
        _profiles = new(database, Path.Combine(root, "profiles.bin"));
    }

    // WinUI owns the profile lease and the connection. Opening a library from a
    // command-line reader never imports profiles or changes device opt-ins.
    public void AttachLibrary(string profileRoot, MuesliDatabase database)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileRoot.ToUpperInvariant())));
        lock (_gate)
        {
            ClearRecent();
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Muesli", "VoiceMemory", key);
            var profiles = new SqliteVoiceProfileStore(database, Path.Combine(_root, "profiles.bin"));
            _profiles = profiles;
            _ = Task.Run(() =>
            {
                lock (_gate)
                {
                    if (_profiles != profiles) return;
                    try
                    {
                        profiles.ImportIfNeeded();
                        if (Enabled) _known ??= profiles.LoadModel(NativeDiarizationClient.EmbeddingModelSha256);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // A locked or unreadable legacy file must not prevent startup.
                        // Explicit profile operations retry and surface the failure.
                    }
                }
            });
        }
    }

    public void DetachLibrary()
    {
        lock (_gate)
        {
            ClearRecent();
            _profiles = null;
        }
    }

    private readonly object _gate = new();
    private const int RecentMeetingLimit = 8;
    private readonly OrderedDictionary<string, Dictionary<string, float[]>> _recent = new();
    // A scan may still be in native code when the user clears samples or turns recognition off.
    private long _generation;
    internal long Generation => Volatile.Read(ref _generation);
    private string Marker => Path.Combine(_root, "enabled");
    public bool Enabled => _profiles != null && OperatingSystem.IsWindows() && File.Exists(Marker);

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

    public string[] Names()
    {
        lock (_gate) return Profiles.Names();
    }

    public void Forget(string name)
    {
        lock (_gate)
        {
            Profiles.Forget(name);
            _known = null;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            ClearRecent();
            Profiles.Clear();
        }
    }

    public void ClearRecent()
    {
        lock (_gate)
        {
            _generation++;
            _recent.Clear();
            _known = null;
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
            if (!Profiles.Remember(id, label, name, NativeDiarizationClient.EmbeddingModelSha256, normalized))
                return false;
            _known = null;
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
