using System.Globalization;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace Muesli.Windows.Services;

public sealed partial class VoiceMemory
{
    private string AutoMarker => Path.Combine(_root, "automatic");
    public bool AutoEnabled => Enabled && File.Exists(AutoMarker);
    public void SetAutomatic(bool active)
    {
        lock (_gate)
        {
            if (active && Enabled) File.WriteAllText(AutoMarker, "1");
            else if (File.Exists(AutoMarker)) File.Delete(AutoMarker);
        }
    }

    internal static string? Choose(float[] sample, IEnumerable<(string Name, float[] Vector)> profiles,
        bool automatic = false, IReadOnlySet<string>? attendees = null)
    {
        if (Unit(sample) is not { } query) return null;
        var ranked = profiles.Where(p => p.Vector.Length == query.Length)
            .Select(p => (p.Name, Score: query.Zip(p.Vector, (a, b) => a * b).Sum()))
            .Where(p => float.IsFinite(p.Score)).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Score: g.Max(p => p.Score), Support: g.Count(p => p.Score >= .78f)))
            .OrderByDescending(p => p.Score).Take(2).ToArray();
        if (ranked.Length == 0) return null;
        var best = ranked[0];
        var lead = ranked.Length == 1 ? 2f : best.Score - ranked[1].Score;
        if (automatic)
            return best.Score >= .86f && best.Support >= 2 && lead >= .16f ? best.Name : null;
        // An attendee can support the acoustic winner, never displace it.
        var invited = attendees?.Contains(best.Name) == true;
        return best.Score >= (invited ? .66f : .70f) && lead >= .10f ? best.Name : null;
    }

    public Dictionary<string, string> Suggest(string id, string text, IReadOnlySet<string>? attendees = null)
        => Match(id, text, false, attendees);

    public Dictionary<string, string> Automatic(string id, string text)
        => Match(id, text, true, null);

    private Dictionary<string, string> Match(string id, string text, bool automatic, IReadOnlySet<string>? attendees)
    {
        lock (_gate)
        {
            if (!Enabled || (automatic && !AutoEnabled) ||
                !_recent.TryGetValue(Key(id, text), out var speakers)) return [];
            var known = Read().Where(p => p.Model == NativeDiarizationClient.EmbeddingModelSha256)
                .Select(p => (p.Name, p.Vector)).ToArray();
            return speakers.Select(s => (Label: s.Key, Name: Choose(s.Value, known, false, attendees)))
                .Where(s => s.Name != null).GroupBy(s => s.Name!)
                .Where(g => g.Count() == 1 && (!automatic || Choose(speakers[g.Single().Label], known, true) == g.Key))
                .ToDictionary(g => g.Single().Label, g => g.Key);
        }
    }

    // A single user-selected iCalendar invitation. Never follow links or retain the guest list.
    public static HashSet<string> Invitees(string invitation)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (invitation.Length > 1048576) return names;
        var lines = Regex.Replace(invitation, @"\r?\n[ \t]", "").Split('\n', StringSplitOptions.TrimEntries);
        var begin = Array.FindIndex(lines, l => l.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase));
        var end = Array.FindIndex(lines, l => l.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase));
        if (begin < 0 || end <= begin ||
            lines.Count(l => l.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase)) != 1 ||
            lines.Count(l => l.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase)) != 1) return names;
        for (var i = begin + 1; i < end; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("ATTENDEE;", StringComparison.OrdinalIgnoreCase)) continue;
            // Only parameters before the address can supply a common name. Quoted parameters
            // (including delegated attendee URIs) may themselves contain ':' or ';'.
            var quoted = false;
            var start = "ATTENDEE;".Length;
            string? name = null;
            for (var j = start; j < line.Length; j++)
            {
                if (line[j] == '"') quoted = !quoted;
                if (quoted || line[j] is not (';' or ':')) continue;
                var parameter = line.AsSpan(start, j - start);
                if (parameter.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                    name = parameter[3..].Trim('"').Trim().ToString();
                if (line[j] == ':')
                {
                    if (name is { Length: > 0 and <= 100 } && j + 1 < line.Length) names.Add(name);
                    break;
                }
                start = j + 1;
            }
        }
        return names;
    }

    // Historical speaker numbers may differ on a second diarization pass. Use the existing
    // transcript's clock and check for speech within that window. Never automatically rename.
    public async Task<int> ReviewRecordingAsync(string id, string transcript, string path,
        CancellationToken cancellationToken = default)
    {
        var generation = Generation;
        if (!Enabled || !NativeDiarizationClient.IsReady || !NativeDiarizationClient.IsRuntimeAvailable)
            throw new InvalidOperationException();
        var vectors = await Task.Run(async () =>
        {
            var result = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
            using var audio = MeetingRecordingPlaybackService.OpenWaveReader(path);
            if (audio.WaveFormat.SampleRate != 16000 || audio.WaveFormat.Channels != 1 ||
                audio.WaveFormat.Encoding != WaveFormatEncoding.Pcm || audio.WaveFormat.BitsPerSample != 16)
                return result;
            var turns = SavedTrackTimeline.VerifiedWindows(audio, transcript);
            if (turns.Count == 0) return result;
            var provider = audio.ToSampleProvider();
            using var diarizer = new NativeDiarizationClient { IsSingleTurnReview = true };
            using var extractor = CreateExtractor();
            foreach (var (label, offsetMs, durationMs) in turns.Take(32))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != Generation || !Enabled) break;
                audio.Position = offsetMs * audio.WaveFormat.AverageBytesPerSecond / 1000;
                var samples = new float[durationMs * 16];
                if (provider.Read(samples, 0, samples.Length) != samples.Length) continue;
                var speech = await diarizer.DiarizeSamplesAsync(samples, allowModelSetup: false).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (speech.Count != 1 || speech[0].End - speech[0].Start < 3) continue;
                var begin = Math.Clamp((int)(speech[0].Start * 16000), 0, samples.Length);
                var end = Math.Clamp((int)(speech[0].End * 16000), begin, samples.Length);
                if (end - begin < 48000) continue;
                result[label] = Embed(extractor, samples[begin..end]);
            }
            return result;
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Cache(id, transcript, vectors, generation) ? vectors.Count : 0;
    }

    private const string TurnPrefix = @"(?m)^\[(\d\d:\d\d:\d\d)\] (Speaker \d+|You|Others):";

    // Only the automatic cleanup pass may carry samples over to a revised transcript.
    // A manual edit, a changed turn or a newer scan must still invalidate the old match.
    public void RebindAfterCleanup(string id, string original, string cleaned)
    {
        if (original == cleaned) return;
        lock (_gate)
        {
            if (_recent.Count == 0 || !Enabled) return;
            var index = _recent.IndexOf(Key(id, original));
            if (index < 0) return;
            var before = Regex.Matches(original, TurnPrefix);
            var after = Regex.Matches(cleaned, TurnPrefix);
            if (before.Count == 0 || !before.Select(m => m.Value).SequenceEqual(after.Select(m => m.Value))) return;
            _recent.SetAt(index, Key(id, cleaned), _recent.GetAt(index).Value);
        }
    }

    internal static List<(string Label, long OffsetMs, int DurationMs)> TranscriptWindows(
        string text, int originMs, IReadOnlyList<MeetingTrackPart> timeline)
    {
        // A resumed meeting combines transcripts but can point to just the last system track.
        if (text.Contains(MeetingContinuation.ResumeSeparator, StringComparison.Ordinal)) return [];
        var rows = Regex.Matches(text, TurnPrefix);
        var turns = new List<(string Label, long OffsetMs, int DurationMs)>();
        var origin = originMs / 1000;
        int Offset(TimeOnly time) => ((int)time.ToTimeSpan().TotalSeconds - origin + 86400) % 86400;
        for (var i = 0; i + 1 < rows.Count; i++)
        {
            var label = rows[i].Groups[2].Value;
            if (!label.StartsWith("Speaker ", StringComparison.Ordinal) ||
                !TimeOnly.TryParseExact(rows[i].Groups[1].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var a) ||
                !TimeOnly.TryParseExact(rows[i + 1].Groups[1].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var b)) continue;
            var start = Offset(a) + 1;
            var duration = Math.Min(5, Offset(b) - start - 1);
            var startMs = start * 1000L - originMs % 1000;
            if (duration >= 3 && MeetingTranscriptTimeline.TrackWindow(startMs, duration * 1000, timeline)
                is { DurationMs: >= 3000 } window)
                turns.Add((label, window.OffsetMs, window.DurationMs));
        }
        // Equal-length candidates can differ in acoustic eligibility. Keep them
        // in transcript order until the original speaker turns have been checked.
        return turns.OrderByDescending(t => t.DurationMs).ToList();
    }
}
