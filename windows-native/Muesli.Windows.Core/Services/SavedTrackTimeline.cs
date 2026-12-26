using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;

namespace Muesli.Windows.Services;

// The journal is deleted after finalization. Keep its system-track timing with the
// retained WAV so replacement, export and deletion cannot leave a stale side file.
internal static class SavedTrackTimeline
{
    private const string ChunkId = "muT3";
    private const int PartBytes = 2 * sizeof(long);
    private const int MaxParts = 16384;
    private const int MaxSpeakers = 32;
    private const int BoundBytes = 2 * sizeof(int);
    private const int TableBytes = sizeof(int) + MaxSpeakers * BoundBytes;

    internal static void Append(Stream stream, IReadOnlyList<MeetingTrackPart> parts)
    {
        if (parts.Count is 0 or > MaxParts) return;
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        stream.Position = stream.Length;
        writer.Write(Encoding.ASCII.GetBytes(ChunkId));
        writer.Write(parts.Count * PartBytes + TableBytes);
        foreach (var part in parts)
        {
            writer.Write(part.StartOffsetMs);
            writer.Write(part.DurationMs);
        }
        // Diarization completes later. Reserve space now so recording a turn never
        // changes the length or rewrites a header on the finished recording.
        writer.Write(new byte[TableBytes]);
        // Only the RIFF container grows. The PCM data chunk keeps its original size.
        stream.Position = 4;
        writer.Write(checked((uint)(stream.Length - 8)));
    }

    internal static bool IsTimelineTrailer(Stream stream, long offset)
    {
        if (offset + 8 > stream.Length) return false;
        stream.Position = offset;
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        return Encoding.ASCII.GetString(header[..4]) == ChunkId &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == stream.Length - offset - 8;
    }

    private static RiffChunk TimingChunk(WaveFileReader audio)
    {
        var chunks = audio.ExtraChunks.Where(c => c.IdentifierAsString == ChunkId).ToArray();
        if (chunks.Length != 1 || chunks[0].Length is <= TableBytes or > MaxParts * PartBytes + TableBytes ||
            (chunks[0].Length - TableBytes) % PartBytes != 0) throw new InvalidDataException();
        return chunks[0];
    }

    internal static IReadOnlyList<MeetingTrackPart> Read(WaveFileReader audio)
    {
        var bytes = audio.GetChunkData(TimingChunk(audio));
        var parts = new List<MeetingTrackPart>();
        long meetingEnd = 0, trackLength = 0;
        for (var i = 0; i < bytes.Length - TableBytes; i += PartBytes)
        {
            var start = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(i));
            var duration = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(i + sizeof(long)));
            // Transcript clock labels repeat after midnight and carry no date.
            if (start < meetingEnd || duration <= 0 || start >= 86400000 || duration >= 86400000 - start)
                throw new InvalidDataException();
            parts.Add(new(start, duration));
            meetingEnd = start + duration;
            trackLength += duration;
        }
        // Journal durations truncate each part to whole milliseconds.
        if (Math.Abs(audio.TotalTime.TotalMilliseconds - trackLength) > parts.Count)
            throw new InvalidDataException();
        return parts;
    }

    // A missing transcript row can make a short utterance look arbitrarily long.
    // Authorize a window only if the original diarization assigned the entire clip
    // to its numbered speaker. Zero slots are never valid. No names or vectors.
    internal static void RecordBounds(string path, string transcript, DateTime started,
        IReadOnlyList<DiarizedSegment> raw, IReadOnlyList<DiarizedSegment> normalized)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var audio = new WaveFileReader(stream);
        var chunk = TimingChunk(audio);
        if (chunk.StreamPosition + chunk.Length != stream.Length) throw new InvalidDataException();
        // The library converts CreatedAt to the current time zone on every load.
        // Preserve the exact clock used to render the original transcript instead.
        var originMs = (int)started.TimeOfDay.TotalMilliseconds;
        var windows = VoiceMemory.TranscriptWindows(transcript, originMs, Read(audio)).ToLookup(w => w.Label);
        var bounds = new byte[TableBytes];
        BinaryPrimitives.WriteInt32LittleEndian(bounds, originMs);
        var labels = TranscriptFormatter.Labels(normalized);
        foreach (var (speaker, label) in labels.Take(MaxSpeakers))
        {
            var bestDuration = 0;
            foreach (var window in windows[label])
            {
                if (window.DurationMs <= bestDuration) break;
                var start = checked((int)window.OffsetMs);
                // A pause before the next transcript row is not part of this voice.
                // Keep the clean prefix, stopping at the first competing speaker.
                var turnEnd = start;
                var limit = start + window.DurationMs;
                foreach (var turn in raw)
                {
                    if (turn.EndMs <= start || turn.StartMs >= limit) continue;
                    if (turn.SpeakerId != speaker) limit = Math.Min(limit, turn.StartMs);
                    else if (turn.StartMs <= start) turnEnd = Math.Max(turnEnd, turn.EndMs);
                }
                var end = Math.Min(limit, turnEnd);
                if (end - start < 3000 || end - start <= bestDuration) continue;
                var slot = int.Parse(label.AsSpan("Speaker ".Length)) - 1;
                var entry = bounds.AsSpan(sizeof(int) + slot * BoundBytes, BoundBytes);
                BinaryPrimitives.WriteInt32LittleEndian(entry, start);
                BinaryPrimitives.WriteInt32LittleEndian(entry[4..], end);
                bestDuration = end - start;
            }
        }
        stream.Position = stream.Length - TableBytes;
        stream.Write(bounds);
        stream.Flush(flushToDisk: true);
    }

    internal static List<(string Label, long OffsetMs, int DurationMs)> VerifiedWindows(
        WaveFileReader audio, string transcript)
    {
        var data = audio.GetChunkData(TimingChunk(audio));
        var table = data.AsSpan(data.Length - TableBytes);
        var originMs = BinaryPrimitives.ReadInt32LittleEndian(table);
        if (originMs is < 0 or >= 86400000) throw new InvalidDataException();
        var windows = VoiceMemory.TranscriptWindows(transcript, originMs, Read(audio)).ToLookup(w => w.Label);
        var verified = new List<(string Label, long OffsetMs, int DurationMs)>();
        for (var i = 0; i < MaxSpeakers; i++)
        {
            var entry = table.Slice(sizeof(int) + i * BoundBytes, BoundBytes);
            var start = BinaryPrimitives.ReadInt32LittleEndian(entry);
            var end = BinaryPrimitives.ReadInt32LittleEndian(entry[4..]);
            if (start < 0 || end < start || end - start is < 3000 or > 5000) continue;
            var label = $"Speaker {i + 1}";
            if (windows[label].Any(w => w.OffsetMs == start && end - start <= w.DurationMs))
                verified.Add((label, start, end - start));
        }
        return verified;
    }
}
