using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NAudio.Wave;

namespace Muesli.Windows.Services;

/// <summary>
/// Gives a held dictation the transcript of the ordinary decode after release, sooner. Cohere
/// Transcribe 2 decodes a recording longer than 25 s in pieces. Where a piece ends depends only on
/// its own first 25 s, so it can be decoded as soon as those have been spoken. The audio is cut and
/// converted exactly as the finished file will be, and a piece is used only if the file then holds
/// the same samples in the same place. Up to 25 s nothing is decoded early.
/// </summary>
internal sealed class HeldDictationTranscriber
{
    private const int MaxPieceSamples = NativeOfflineAsrClient.MaxChunkSamples;
    // If recognition falls further behind than this, the rest is left for after the release.
    private const int MaxWaitingPieces = 2;

    private sealed record Piece(int Length, byte[] Hash, Task<TranscriptionResult> Result)
    {
        public bool Holds(ReadOnlySpan<float> audio) =>
            Result.IsCompletedSuccessfully && audio.Length == Length && SHA256.HashData(MemoryMarshal.AsBytes(audio)).AsSpan().SequenceEqual(Hash);
    }

    private readonly Func<byte[], Task<TranscriptionResult>> _decode;
    private readonly Func<string, Task<TranscriptionResult>> _decodeFile;
    private readonly object _gate = new();
    // Added to by the reading task only, and read once that has ended.
    private readonly List<Piece> _pieces = [];
    private Packets? _packets;
    private Task _reading = Task.CompletedTask;
    private volatile bool _released;
    private volatile bool _discarded;

    public HeldDictationTranscriber(NativeTranscriptionClient client)
        : this(
            audio => client.TranscribeAsync(audio, timeWords: false),
            path => client.TranscribeFileAsync("Dictation", path, timeWords: false)) { }

    internal HeldDictationTranscriber(
        Func<byte[], Task<TranscriptionResult>> decode,
        Func<string, Task<TranscriptionResult>> decodeFile)
    {
        _decode = decode;
        _decodeFile = decodeFile;
    }

    /// <summary>Takes a packet as it was written to the recording. Called on the capture thread; never blocks.</summary>
    public void Feed(byte[] buffer, int count, WaveFormat format)
    {
        lock (_gate)
        {
            if (_released) return;
            if (_packets is null)
            {
                var packets = _packets = new Packets(format);
                _reading = Task.Factory.StartNew(
                    () => Read(packets), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            _packets.Add(buffer, count, format);
        }
    }

    private void Read(Packets packets)
    {
        try
        {
            var pending = new List<float>();
            SpeechAudio.ReadLive(packets, samples =>
            {
                pending.AddRange(samples);
                while (!_released && pending.Count > MaxPieceSamples)
                {
                    if (_pieces.Count(piece => !piece.Result.IsCompleted) >= MaxWaitingPieces) return false;
                    var length = NativeOfflineAsrClient.QuietChunkLength(CollectionsMarshal.AsSpan(pending), MaxPieceSamples);
                    var audio = pending.GetRange(0, length).ToArray();
                    pending.RemoveRange(0, length);
                    var previous = _pieces.Count > 0 ? _pieces[^1].Result : Task.CompletedTask;
                    _pieces.Add(new Piece(
                        length,
                        SHA256.HashData(MemoryMarshal.AsBytes(audio.AsSpan())),
                        Task.Run(() => DecodeAfterAsync(previous, audio))));
                }
                return !_released;
            });
        }
        catch (Exception)
        {
            // Audio that cannot be converted early is decoded from the recording.
        }
        finally
        {
            packets.Stop();
        }
    }

    private async Task<TranscriptionResult> DecodeAfterAsync(Task previous, float[] audio)
    {
        await previous.ConfigureAwait(false);
        return await DecodeAsync(audio).ConfigureAwait(false);
    }

    private Task<TranscriptionResult> DecodeAsync(float[] audio)
    {
        ThrowIfDiscarded();
        return _decode(ToWav(audio));
    }

    public async Task<TranscriptionResult> FinishAsync(string recordingPath)
    {
        await StopReading().ConfigureAwait(false);
        ThrowIfDiscarded();
        if (_pieces.Count == 0) return await _decodeFile(recordingPath).ConfigureAwait(false);

        try
        {
            var durationMs = 0;
            var samples = await Task.Run(() => SpeechAudio.ReadFile(recordingPath, out durationMs, out _)).ConfigureAwait(false);
            var wait = Stopwatch.StartNew();
            await SettleAsync().ConfigureAwait(false);
            wait.Stop();

            // The same loop as NativeOfflineAsrClient runs over the file, with finished pieces taken as they are.
            var texts = new List<string>();
            var segments = new List<TranscriptSegment>();
            var reused = 0;
            var rest = Stopwatch.StartNew();
            int length;
            for (int offset = 0, index = 0; offset < samples.Length; offset += length, index++)
            {
                length = NativeOfflineAsrClient.QuietChunkLength(samples.AsSpan(offset), MaxPieceSamples);
                TranscriptionResult result;
                if (index < _pieces.Count && _pieces[index].Holds(samples.AsSpan(offset, length)))
                {
                    result = await _pieces[index].Result.ConfigureAwait(false);
                    reused++;
                }
                else if (index == 0) break; // Nothing was gained; leave all of it to the ordinary decode.
                else result = await DecodeAsync(samples.AsSpan(offset, length).ToArray()).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(result.Text)) texts.Add(result.Text.Trim());
                var startMs = (int)Math.Round(offset * 1000.0 / SpeechAudio.Rate);
                segments.AddRange((result.Segments ?? []).Select(segment => segment with
                {
                    Id = $"dictation_{index}_{segment.Id}",
                    StartMs = segment.StartMs + startMs,
                    EndMs = segment.EndMs + startMs
                }));
            }
            if (reused > 0)
            {
                return new TranscriptionResult(
                    string.Join(" ", texts),
                    $"ASR during capture: {reused} of {_pieces.Count} early pieces used; waitMs={wait.ElapsedMilliseconds}; restMs={rest.ElapsedMilliseconds}",
                    durationMs,
                    segments);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The recording is still complete.
        }

        ThrowIfDiscarded();
        var whole = await _decodeFile(recordingPath).ConfigureAwait(false);
        return whole with { Diagnostic = $"Rolling fallback: early-pieces-unused{Environment.NewLine}{whole.Diagnostic}" };
    }

    /// <summary>
    /// The transcript is no longer wanted. Starts nothing more, including for a
    /// <see cref="FinishAsync"/> under way; completes when a decode that was running has ended.
    /// </summary>
    public async Task DiscardAsync()
    {
        _discarded = true;
        await StopReading().ConfigureAwait(false);
        await SettleAsync().ConfigureAwait(false);
    }

    private Task StopReading()
    {
        lock (_gate)
        {
            _released = true;
            _packets?.Stop();
            return _reading;
        }
    }

    private async Task SettleAsync()
    {
        try { await Task.WhenAll(_pieces.Select(piece => piece.Result)).ConfigureAwait(false); }
        catch (Exception) { /* A piece that failed is decoded again from the recording. */ }
    }

    private void ThrowIfDiscarded()
    {
        if (_discarded) throw new OperationCanceledException("The dictation was discarded.");
    }

    // 32-bit float, so the recognizer reads back exactly these samples.
    private static byte[] ToWav(float[] samples)
    {
        using var stream = new MemoryStream();
        using (var writer = new WaveFileWriter(stream, WaveFormat.CreateIeeeFloatWaveFormat(SpeechAudio.Rate, 1)))
            writer.WriteSamples(samples, 0, samples.Length);
        return stream.ToArray();
    }

    /// <summary>The recording so far, read like the file it is being written to.</summary>
    private sealed class Packets(WaveFormat format) : IWaveProvider
    {
        private const int MaxQueuedSeconds = 30;
        private readonly BlockingCollection<byte[]> _queue = [];
        private byte[] _current = [];
        private int _position;
        private long _queuedBytes;

        public WaveFormat WaveFormat => format;

        public void Add(byte[] buffer, int count, WaveFormat packetFormat)
        {
            if (_queue.IsAddingCompleted) return;
            // Another microphone took over, or reading has stalled. What follows waits for the release.
            if (!packetFormat.Equals(format) ||
                Interlocked.Add(ref _queuedBytes, count) > (long)MaxQueuedSeconds * format.AverageBytesPerSecond)
            {
                Stop();
                return;
            }
            try { _queue.Add(buffer.AsSpan(0, count).ToArray()); }
            catch (InvalidOperationException) { /* The reader stopped meanwhile. */ }
        }

        public void Stop() => _queue.CompleteAdding();

        public int Read(byte[] buffer, int offset, int count)
        {
            var read = 0;
            while (read < count)
            {
                if (_position == _current.Length)
                {
                    if (!_queue.TryTake(out var next, Timeout.Infinite)) break;
                    Interlocked.Add(ref _queuedBytes, -next.Length);
                    (_current, _position) = (next, 0);
                    continue;
                }
                var part = Math.Min(count - read, _current.Length - _position);
                Buffer.BlockCopy(_current, _position, buffer, offset + read, part);
                _position += part;
                read += part;
            }
            return read;
        }
    }
}
