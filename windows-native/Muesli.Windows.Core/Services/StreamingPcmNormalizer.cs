using System.Buffers.Binary;
using NAudio.Wave;

namespace Muesli.Windows.Services;

public sealed class StreamingPcmNormalizer
{
    private readonly object _gate = new();
    private WaveFormat? _format;
    private bool _float32;
    private float[] _interleaved = [];
    private SpeechAudio.ArrayMixer? _mixer;
    private long _inputFrames;
    private long _outputSamples;
    private double _nextSourceFrame;
    private float _previous;
    private bool _hasPrevious;

    public (float[] Samples, long StartSample) Convert(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        lock (_gate)
        {
            if (_format is null || !SameFormat(_format, format)) Reset(format);
            var mono = DecodeMono(buffer, bytesRecorded, format);
            if (mono.Length == 0) return ([], _outputSamples);

            var output = new List<float>((int)Math.Ceiling(mono.Length * 16000.0 / format.SampleRate) + 2);
            var bufferStart = _inputFrames;
            var bufferEnd = bufferStart + mono.Length;
            var step = format.SampleRate / 16000.0;
            while (_nextSourceFrame < bufferEnd)
            {
                var floor = (long)Math.Floor(_nextSourceFrame);
                var fraction = (float)(_nextSourceFrame - floor);
                var left = SampleAt(floor, bufferStart, mono);
                var right = SampleAt(floor + 1, bufferStart, mono);
                output.Add(Math.Clamp(left + ((right - left) * fraction), -1f, 1f));
                _nextSourceFrame += step;
            }

            _inputFrames = bufferEnd;
            _previous = mono[^1];
            _hasPrevious = true;
            var start = _outputSamples;
            _outputSamples += output.Count;
            return (output.ToArray(), start);
        }
    }

    private float SampleAt(long absolute, long bufferStart, float[] mono)
    {
        var index = absolute - bufferStart;
        if (index < 0) return _hasPrevious ? _previous : mono[0];
        if (index >= mono.Length) return mono[^1];
        return mono[index];
    }

    private void Reset(WaveFormat format)
    {
        var preserveOutputOffset = _format is not null;
        _float32 = SpeechAudio.StandardFormat(format).Encoding == WaveFormatEncoding.IeeeFloat;
        _format = format;
        _mixer = format.Channels > 2 ? new SpeechAudio.ArrayMixer(format.Channels, format.SampleRate) : null;
        _inputFrames = 0;
        if (!preserveOutputOffset) _outputSamples = 0;
        _nextSourceFrame = 0;
        _previous = 0;
        _hasPrevious = false;
    }

    private static bool SameFormat(WaveFormat first, WaveFormat second) =>
        first.SampleRate == second.SampleRate && first.Channels == second.Channels &&
        first.BitsPerSample == second.BitsPerSample && first.BlockAlign == second.BlockAlign && first.Encoding == second.Encoding &&
        (first as WaveFormatExtensible)?.SubFormat == (second as WaveFormatExtensible)?.SubFormat;

    private float[] DecodeMono(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        if ((uint)bytesRecorded > buffer.Length || bytesRecorded % format.BlockAlign != 0)
            throw new InvalidDataException($"Incomplete live audio packet ({SpeechAudio.Describe(format)}, {bytesRecorded} bytes).");

        var bytesPerSample = format.BitsPerSample / 8;
        var channels = format.Channels;
        var frames = bytesRecorded / format.BlockAlign;
        var mono = new float[frames];
        var window = Math.Max(1, format.SampleRate / 100);
        if (channels > 2 && _interleaved.Length < window * channels)
            _interleaved = new float[window * channels];

        var offset = 0;
        for (var start = 0; start < frames; start += window)
        {
            var count = Math.Min(window, frames - start);
            for (var frame = 0; frame < count; frame++)
            {
                double total = 0;
                for (var ch = 0; ch < channels; ch++, offset += bytesPerSample)
                {
                    var sample = _float32 ? BitConverter.ToSingle(buffer, offset) : format.BitsPerSample switch
                    {
                        8 => (buffer[offset] - 128) / 128f,
                        16 => BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(offset, 2)) / 32768f,
                        24 => SpeechAudio.ReadInt24(buffer, offset) / 8388608f,
                        32 => BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset, 4)) / 2147483648f,
                        _ => throw new InvalidDataException(SpeechAudio.Describe(format))
                    };
                    if (channels > 2) _interleaved[frame * channels + ch] = sample;
                    else if (float.IsFinite(sample)) total += sample;
                }
                if (channels <= 2) mono[start + frame] = (float)Math.Clamp(total / channels, -1, 1);
            }
            _mixer?.Mix(_interleaved.AsSpan(0, count * channels), mono.AsSpan(start, count));
        }
        return mono;
    }
}
