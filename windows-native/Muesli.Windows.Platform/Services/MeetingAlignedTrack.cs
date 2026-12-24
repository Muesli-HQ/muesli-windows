using System.Diagnostics;
using System.IO;
using NAudio.Dsp;
using NAudio.Wave;

namespace Muesli.Windows.Services;

internal sealed record AlignedTrackOutput(
    Action<float[], long, bool> Delivered,
    Action<Exception> WriteFailed,
    Action WriteResumed,
    Func<bool> HasRoomToWrite);

internal sealed class MeetingAlignedTrack : IDisposable
{
    public const int SampleRate = 16000;
    private const int DeliverySamples = SampleRate / 10;
    private static readonly TimeSpan DeliveryGap = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan QuietAfter = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan QuietLag = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan WriteRetryInterval = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly Func<string> _newPath;
    private readonly Func<string, Stream> _openFile;
    private readonly AlignedTrackOutput _output;
    private readonly long _startedAt;
    private readonly double _samplesPerTick;
    private readonly List<string> _paths = [];
    private WdlResampler? _resampler;
    private WaveFormat? _resampledFormat;
    private WaveFileWriter? _writer;
    private long _lastArrival;
    private long _position;
    private long _writeFailedAt;
    private bool _writeFailed;
    private bool _finished;

    public MeetingAlignedTrack(
        Func<string> newPath,
        AlignedTrackOutput output,
        long startedAt,
        long? ticksPerSecond = null,
        Func<string, Stream>? openFile = null)
    {
        _newPath = newPath;
        _openFile = openFile ?? (path => File.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read));
        _output = output;
        _startedAt = startedAt;
        _lastArrival = startedAt;
        _samplesPerTick = SampleRate / (double)(ticksPerSecond ?? Stopwatch.Frequency);
        OpenWriter();
    }

    public IReadOnlyList<string> Paths
    {
        get { lock (_gate) return _paths.ToList(); }
    }

    public long PositionSamples
    {
        get { lock (_gate) return _position; }
    }

    public void Accept(byte[] buffer, int count, WaveFormat format, long arrivedAt)
    {
        lock (_gate)
        {
            if (_finished) return;
            var samples = Resample(PcmBufferReader.ReadMono(buffer, count, format), format);
            var durationSamples = count / Math.Max(1, format.BlockAlign) * (double)SampleRate / format.SampleRate;
            var silentFor = SamplesBetween(_lastArrival, arrivedAt) - durationSamples;
            _lastArrival = Math.Max(_lastArrival, arrivedAt);
            if (silentFor > SamplesIn(DeliveryGap))
            {
                AppendSilence((long)(SamplesBetween(_startedAt, arrivedAt) - durationSamples) - _position);
            }
            if (samples.Length > 0) Append(samples, silent: false);
        }
    }

    public void FillQuiet(long now, long lastCallbackAt)
    {
        lock (_gate)
        {
            if (_finished) return;
            RetryWriting(now);
            if (SamplesBetween(Math.Max(_lastArrival, lastCallbackAt), now) < SamplesIn(QuietAfter)) return;
            AppendSilence((long)(SamplesBetween(_startedAt, now) - SamplesIn(QuietLag)) - _position);
        }
    }

    public IReadOnlyList<string> Finish()
    {
        lock (_gate)
        {
            if (!_finished)
            {
                _finished = true;
                CloseWriter();
            }
            return _paths.ToList();
        }
    }

    public void Dispose() => Finish();

    private double SamplesBetween(long from, long to) => (to - from) * _samplesPerTick;

    private static double SamplesIn(TimeSpan duration) => duration.TotalSeconds * SampleRate;

    private void AppendSilence(long samples)
    {
        while (samples > 0)
        {
            var count = (int)Math.Min(samples, DeliverySamples);
            Append(new float[count], silent: true);
            samples -= count;
        }
    }

    private void Append(float[] samples, bool silent)
    {
        Write(samples);
        var start = _position;
        _position += samples.Length;
        _output.Delivered(samples, start, silent);
    }

    private void Write(float[] samples)
    {
        if (_writer is null) return;
        try
        {
            var bytes = new byte[samples.Length * sizeof(short)];
            for (var index = 0; index < samples.Length; index++)
            {
                var value = (short)Math.Clamp(Math.Round(samples[index] * short.MaxValue), short.MinValue, short.MaxValue);
                bytes[index * 2] = (byte)value;
                bytes[(index * 2) + 1] = (byte)(value >> 8);
            }
            _writer.Write(bytes, 0, bytes.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ReportWriteFailure(exception);
        }
    }

    private void RetryWriting(long now)
    {
        if (!_writeFailed) return;
        if (_writeFailedAt == 0) _writeFailedAt = now;
        if (SamplesBetween(_writeFailedAt, now) < SamplesIn(WriteRetryInterval)) return;
        _writeFailedAt = now;
        if (!_output.HasRoomToWrite()) return;
        try
        {
            OpenWriter();
            _writeFailed = false;
            _writeFailedAt = 0;
            _output.WriteResumed();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void OpenWriter()
    {
        var path = _newPath();
        _writer = new WaveFileWriter(_openFile(path), new WaveFormat(SampleRate, 16, 1));
        _paths.Add(path);
    }

    private void ReportWriteFailure(Exception exception)
    {
        _writeFailed = true;
        CloseWriter();
        _output.WriteFailed(exception);
    }

    private void CloseWriter()
    {
        var writer = _writer;
        _writer = null;
        try
        {
            writer?.Dispose();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private float[] Resample(float[] mono, WaveFormat format)
    {
        if (mono.Length == 0 || format.SampleRate == SampleRate) return mono;
        if (_resampler is null || _resampledFormat is null || _resampledFormat.SampleRate != format.SampleRate)
        {
            _resampler = new WdlResampler();
            _resampler.SetMode(true, 2, false);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(true);
            _resampler.SetRates(format.SampleRate, SampleRate);
            _resampledFormat = format;
        }
        _resampler.ResamplePrepare(mono.Length, 1, out var input, out var offset);
        Array.Copy(mono, 0, input, offset, mono.Length);
        var output = new float[(int)Math.Ceiling(mono.Length * (double)SampleRate / format.SampleRate) + 32];
        var produced = _resampler.ResampleOut(output, 0, mono.Length, output.Length, 1);
        return output[..produced];
    }
}

internal static class PcmBufferReader
{
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    public static float[] ReadMono(byte[] buffer, int count, WaveFormat format)
    {
        var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        var bytesPerFrame = bytesPerSample * Math.Max(1, format.Channels);
        var frames = Math.Max(0, count / bytesPerFrame);
        var isFloat = format.BitsPerSample == 32 && IsFloat(format);
        var mono = new float[frames];
        for (var frame = 0; frame < frames; frame++)
        {
            double total = 0;
            for (var channel = 0; channel < format.Channels; channel++)
            {
                var offset = (frame * bytesPerFrame) + (channel * bytesPerSample);
                total += isFloat ? BitConverter.ToSingle(buffer, offset) : format.BitsPerSample switch
                {
                    16 => BitConverter.ToInt16(buffer, offset) / 32768f,
                    24 => ((buffer[offset] << 8 | buffer[offset + 1] << 16 | buffer[offset + 2] << 24) >> 8) / 8388608f,
                    32 => BitConverter.ToInt32(buffer, offset) / 2147483648f,
                    _ => throw new NotSupportedException($"Meeting capture does not support {format.BitsPerSample}-bit {format.Encoding} audio.")
                };
            }
            var value = total / format.Channels;
            mono[frame] = double.IsFinite(value) ? (float)Math.Clamp(value, -1, 1) : 0;
        }
        return mono;
    }

    private static bool IsFloat(WaveFormat format) => format switch
    {
        { Encoding: WaveFormatEncoding.IeeeFloat } => true,
        WaveFormatExtensible extensible => extensible.SubFormat == FloatSubFormat,
        { Encoding: WaveFormatEncoding.Extensible } => true,
        _ => false
    };
}
