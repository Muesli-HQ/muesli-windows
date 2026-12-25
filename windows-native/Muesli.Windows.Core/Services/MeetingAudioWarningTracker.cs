namespace Muesli.Windows.Services;

public enum MeetingAudioWarningSource
{
    Microphone,
    SystemAudio,
    LiveTranscript,
    Storage
}

public sealed record MeetingAudioWarning(string Id, MeetingAudioWarningSource Source, string Message, bool CanReconnect);

public sealed class MeetingAudioWarningTracker
{
    private static readonly MeetingAudioWarning SystemUnavailable = new("system-unavailable", MeetingAudioWarningSource.SystemAudio,
        "muesli can't hear this computer, so other people may be missing. Check your output device, then reconnect.", true);

    private static readonly MeetingAudioWarning MicrophoneUnavailable = new("microphone-unavailable", MeetingAudioWarningSource.Microphone,
        "muesli can't hear your microphone, so your side may be missing. Check that it is connected and allowed, then reconnect.", true);

    private static readonly MeetingAudioWarning SystemSilent = new("system-silent", MeetingAudioWarningSource.SystemAudio,
        "No other participants' audio detected yet. Check the output device your meeting uses.", true);

    private static readonly MeetingAudioWarning SystemMissing = new("system-missing", MeetingAudioWarningSource.SystemAudio,
        "This computer's sound stopped reaching Muesli. This meeting transcript may miss other people.", true);

    private static readonly MeetingAudioWarning MicrophoneMuted = new("microphone-muted", MeetingAudioWarningSource.Microphone,
        "Your microphone is muted in Windows, so your side isn't being recorded. Unmute it to be heard.", false);

    private static readonly MeetingAudioWarning MicrophoneMissing = new("microphone-missing", MeetingAudioWarningSource.Microphone,
        "Microphone audio is not reaching Muesli. This meeting transcript may miss your side.", true);

    private static readonly MeetingAudioWarning MicrophoneSilent = new("microphone-silent", MeetingAudioWarningSource.Microphone,
        "Microphone audio is silent. This meeting transcript may miss your side.", true);

    private static readonly MeetingAudioWarning MicrophoneClipping = new("microphone-clipping", MeetingAudioWarningSource.Microphone,
        "Your microphone is too loud and may sound distorted. Lower its input level or move it farther away.", false);

    private static readonly MeetingAudioWarning SystemClipping = new("system-clipping", MeetingAudioWarningSource.SystemAudio,
        "The meeting's sound is too loud and may be distorted. Lower the meeting app's volume.", false);

    private static readonly MeetingAudioWarning LiveTranscriptStopped = new("live-transcript-stopped", MeetingAudioWarningSource.LiveTranscript,
        "The live transcript isn't available. The recording continues and is transcribed when you stop.", false);

    public static IReadOnlyList<(string Prefix, MeetingAudioWarning Warning)> Known { get; } =
    [
        ("System audio stopped arriving", SystemMissing),
        ("System audio has been silent", SystemSilent),
        ("Microphone is muted in Windows", MicrophoneMuted),
        ("Microphone audio stopped arriving", MicrophoneMissing),
        ("Microphone audio stayed silent", MicrophoneSilent),
        ("Microphone audio is clipping", MicrophoneClipping),
        ("System audio is clipping", SystemClipping),
        ("Live transcription could not start", LiveTranscriptStopped),
        ("Live transcription stopped", LiveTranscriptStopped)
    ];

    private static readonly (string Id, string Phrase)[] StorageWarnings =
    [
        ("drive-full", "This drive is full"),
        ("drive-low", "is free on this drive")
    ];

    private readonly HashSet<string> _closed = [];
    private readonly Dictionary<string, int> _heardWhenRaised = [];
    private static readonly HashSet<string> ClosesWhenHeard =
        [SystemSilent.Id, SystemMissing.Id, MicrophoneSilent.Id, MicrophoneMissing.Id, MicrophoneMuted.Id];
    private string? _meetingId;

    public MeetingAudioWarning? Current { get; private set; }

    public MeetingAudioWarning? Observe(string? meetingId, MeetingCaptureSnapshot capture, LiveTranscriptSnapshot? live)
    {
        ArgumentNullException.ThrowIfNull(capture);
        if (meetingId is null) return Current = null;
        if (!string.Equals(_meetingId, meetingId, StringComparison.Ordinal))
        {
            _meetingId = meetingId;
            _closed.Clear();
            _heardWhenRaised.Clear();
        }
        return Current = Candidates(capture).FirstOrDefault(warning => IsOpen(warning, live));
    }

    public void Dismiss()
    {
        if (Current is not { } warning) return;
        _closed.Add(warning.Id);
        Current = null;
    }

    private static IEnumerable<MeetingAudioWarning> Candidates(MeetingCaptureSnapshot capture)
    {
        foreach (var (id, phrase) in StorageWarnings)
        {
            var message = capture.HealthWarnings.LastOrDefault(text => text.Contains(phrase, StringComparison.Ordinal));
            if (message is not null) yield return new MeetingAudioWarning(id, MeetingAudioWarningSource.Storage, message, false);
        }
        var capturing = capture.State is MeetingSessionState.Recording or MeetingSessionState.DegradedRecording;
        if (capturing && !capture.SystemAudioAvailable) yield return SystemUnavailable;
        if (capturing && !capture.MicrophoneAvailable) yield return MicrophoneUnavailable;
        foreach (var (prefix, warning) in Known)
        {
            if (capture.HealthWarnings.Any(text => text.StartsWith(prefix, StringComparison.Ordinal))) yield return warning;
        }
    }

    private bool IsOpen(MeetingAudioWarning warning, LiveTranscriptSnapshot? live)
    {
        if (_closed.Contains(warning.Id)) return false;
        if (!ClosesWhenHeard.Contains(warning.Id)) return true;
        var heard = Heard(warning.Source, live);
        if (!_heardWhenRaised.TryGetValue(warning.Id, out var before))
        {
            _heardWhenRaised[warning.Id] = heard;
            return true;
        }
        if (heard <= before) return true;
        _closed.Add(warning.Id);
        return false;
    }

    private static int Heard(MeetingAudioWarningSource source, LiveTranscriptSnapshot? live)
    {
        if (live is null) return 0;
        var channel = source == MeetingAudioWarningSource.Microphone ? LiveTranscriptChannel.Microphone : LiveTranscriptChannel.System;
        var partial = channel == LiveTranscriptChannel.Microphone ? live.PartialMicrophone : live.PartialSystem;
        return live.Committed.Count(segment => segment.Channel == channel) + (string.IsNullOrWhiteSpace(partial) ? 0 : 1);
    }
}
