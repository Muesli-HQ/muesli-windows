using System.Diagnostics;

namespace Muesli.Windows.Services;

/// <summary>
/// Latest microphone and system-audio level of a recording meeting, for the waveform. Written from
/// the capture threads on every audio buffer and read by the UI animation; nothing is marshalled.
/// It does not depend on live transcription, so the waveform follows the audio whether or not
/// captions are running.
///
/// A channel that stops delivering buffers reads as silent after <see cref="StaleAfter"/>:
/// Windows loopback delivers nothing while no sound is playing, so the last level must not linger.
///
/// Levels are averaged over <see cref="AverageOver"/>. Windows delivers short buffers, and showing
/// each one on its own made the bars shake with every syllable; macOS measures about 256 ms at once.
/// </summary>
public sealed class MeetingLevelMeter
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMilliseconds(250);

    /// <summary>Long enough to steady the bars on speech, short enough that they still follow it.</summary>
    public static readonly TimeSpan AverageOver = TimeSpan.FromMilliseconds(300);

    private readonly Func<long> _timestamp;
    private readonly long _averageTicks;
    private readonly Queue<(long At, double Power)> _microphoneWindow = new();
    private readonly Queue<(long At, double Power)> _systemWindow = new();
    private readonly long _staleTicks;
    private float _microphone;
    private float _system;
    private long _microphoneAt;
    private long _systemAt;

    public MeetingLevelMeter() : this(Stopwatch.GetTimestamp, Stopwatch.Frequency)
    {
    }

    /// <summary>Test seam: a caller-supplied clock and its ticks per second.</summary>
    public MeetingLevelMeter(Func<long> timestamp, long ticksPerSecond)
    {
        _timestamp = timestamp;
        _staleTicks = (long)(StaleAfter.TotalSeconds * ticksPerSecond);
        _averageTicks = (long)(AverageOver.TotalSeconds * ticksPerSecond);
        Reset();
    }

    /// <summary>Records the linear RMS level (0–1) of one captured buffer.</summary>
    public void Note(MeetingAudioChannel channel, double rms)
    {
        var level = double.IsFinite(rms) ? (float)Math.Clamp(rms, 0, 1) : 0f;
        var now = _timestamp();
        if (channel == MeetingAudioChannel.Microphone)
        {
            Volatile.Write(ref _microphone, Average(_microphoneWindow, level, now, Microphone > 0));
            Volatile.Write(ref _microphoneAt, now);
        }
        else
        {
            Volatile.Write(ref _system, Average(_systemWindow, level, now, SystemAudio > 0));
            Volatile.Write(ref _systemAt, now);
        }
    }

    public float Microphone => Fresh(Volatile.Read(ref _microphoneAt)) ? Volatile.Read(ref _microphone) : 0f;

    public float SystemAudio => Fresh(Volatile.Read(ref _systemAt)) ? Volatile.Read(ref _system) : 0f;

    /// <summary>The louder of the two channels: the waveform moves for you and for the other side.</summary>
    public float Current => Math.Max(Microphone, SystemAudio);

    public void Reset()
    {
        Volatile.Write(ref _microphone, 0f);
        Volatile.Write(ref _system, 0f);
        Volatile.Write(ref _microphoneAt, long.MinValue / 2);
        Volatile.Write(ref _systemAt, long.MinValue / 2);
    }

    /// <summary>Averages power, not amplitude. A channel that was silent or stopped starts from its new level.</summary>
    private float Average(Queue<(long At, double Power)> window, float level, long now, bool sounding)
    {
        // Normally one capture thread per channel; a repaired device can hand over to another.
        lock (window)
        {
            if (!sounding) window.Clear();
            while (window.TryPeek(out var oldest) && now - oldest.At >= _averageTicks) window.Dequeue();
            window.Enqueue((now, level * level));
            return (float)Math.Sqrt(window.Average(buffer => buffer.Power));
        }
    }

    private bool Fresh(long at) => _timestamp() - at <= _staleTicks;
}
