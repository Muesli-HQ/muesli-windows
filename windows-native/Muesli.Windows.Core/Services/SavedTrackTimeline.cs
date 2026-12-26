using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;

namespace Muesli.Windows.Services;

// The journal is deleted after finalization. Keep its system-track timing with the
// retained WAV so replacement, export and deletion cannot leave a stale side file.
internal static class SavedTrackTimeline
{
    private const string ChunkId = "muT1";
    private const int PartBytes = 2 * sizeof(long);
    private const int MaxParts = 16384;

    internal static void Append(Stream stream, IReadOnlyList<MeetingTrackPart> parts)
    {
        if (parts.Count is 0 or > MaxParts) return;
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        stream.Position = stream.Length;
        writer.Write(Encoding.ASCII.GetBytes(ChunkId));
        writer.Write(parts.Count * PartBytes);
        foreach (var part in parts)
        {
            writer.Write(part.StartOffsetMs);
            writer.Write(part.DurationMs);
        }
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

    internal static IReadOnlyList<MeetingTrackPart> Read(WaveFileReader audio)
    {
        var chunks = audio.ExtraChunks.Where(c => c.IdentifierAsString == ChunkId).ToArray();
        if (chunks.Length != 1 || chunks[0].Length is <= 0 or > MaxParts * PartBytes ||
            chunks[0].Length % PartBytes != 0) throw new InvalidDataException();

        var bytes = audio.GetChunkData(chunks[0]);
        var parts = new List<MeetingTrackPart>();
        long meetingEnd = 0, trackLength = 0;
        for (var i = 0; i < bytes.Length; i += PartBytes)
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
}
