using System.Text.Json.Serialization;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Cli;

// The field names are the macOS muesli-cli's. A field Windows has no data for is either left out
// (where macOS leaves it out when empty) or an empty string (where macOS always writes one).

public sealed record SpecCommandPayload(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("usage")] string Usage,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("examples")] IReadOnlyList<string> Examples);

public sealed record SpecOptionPayload(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("usage")] string Usage,
    [property: JsonPropertyName("summary")] string Summary);

public sealed record SpecPayload(
    [property: JsonPropertyName("commands")] IReadOnlyList<SpecCommandPayload> Commands,
    [property: JsonPropertyName("globalOptions")] IReadOnlyList<SpecOptionPayload> GlobalOptions)
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => CliOutput.ContractVersion;
}

public sealed record InfoPayload
{
    [JsonPropertyName("supportDirectory")] public required string SupportDirectory { get; init; }
    [JsonPropertyName("databasePath")] public required string DatabasePath { get; init; }
    [JsonPropertyName("databaseExists")] public required bool DatabaseExists { get; init; }
    [JsonPropertyName("executablePath")] public required string ExecutablePath { get; init; }
    [JsonPropertyName("schemaVersion")] public int SchemaVersion => CliOutput.ContractVersion;

    /// <summary>Windows only: lets one agent skill tell the two platforms apart.</summary>
    [JsonPropertyName("platform")] public string Platform => "windows";

    [JsonPropertyName("appVersion")] public required string AppVersion { get; init; }
}

public record DictationListRow
{
    public DictationListRow(DictationRecord record)
    {
        Id = record.Id;
        Timestamp = CliOutput.Timestamp(record.CreatedAtUtc);
        DurationSeconds = record.DurationMs / 1000.0;
        WordCount = record.WordCount;
        AppContext = record.AppId ?? "";
    }

    [JsonPropertyName("id")] public string Id { get; }
    [JsonPropertyName("timestamp")] public string Timestamp { get; }
    [JsonPropertyName("durationSeconds")] public double DurationSeconds { get; }
    [JsonPropertyName("wordCount")] public int WordCount { get; }

    /// <summary>
    /// The app the dictation was pasted into, by its stable id ("slack"), the Windows counterpart of
    /// the bundle identifier macOS puts here (SharedDictationStore keeps the display name apart, as
    /// TargetAppName). Empty when none was recorded: dictations from before schema 2, voice notes,
    /// a paste that failed.
    /// </summary>
    [JsonPropertyName("appContext")] public string AppContext { get; }
}

public sealed record DictationDetailPayload : DictationListRow
{
    public DictationDetailPayload(DictationRecord record)
        : base(record)
    {
        RawText = record.Text;
    }

    [JsonPropertyName("rawText")] public string RawText { get; }
}

public record MeetingListRow
{
    public MeetingListRow(MeetingRecord meeting, string? generatedNotes, bool hasTranscript, TemplateRecord? template)
    {
        Id = meeting.Id;
        Title = meeting.Title;
        StartTime = CliOutput.Timestamp(meeting.CreatedAtUtc);
        DurationSeconds = meeting.DurationMs / 1000.0;
        WordCount = meeting.WordCount;
        FolderId = meeting.FolderId;
        Status = MeetingPayloadMapping.Status(meeting.SessionState);
        SessionState = meeting.SessionState.ToString();
        NotesState = MeetingPayloadMapping.NotesState(generatedNotes, hasTranscript);
        SelectedTemplateName = meeting.TemplateName;
        SelectedTemplateId = template?.Id ?? "";
        SelectedTemplateKind = MeetingPayloadMapping.TemplateKind(meeting.TemplateName, template);
    }

    [JsonPropertyName("id")] public string Id { get; }
    [JsonPropertyName("title")] public string Title { get; }
    [JsonPropertyName("startTime")] public string StartTime { get; }
    [JsonPropertyName("durationSeconds")] public double DurationSeconds { get; }
    [JsonPropertyName("wordCount")] public int WordCount { get; }
    [JsonPropertyName("folderID")] public string? FolderId { get; }
    [JsonPropertyName("status")] public string Status { get; }

    /// <summary>Windows only: the app's own, finer-grained session state behind <see cref="Status"/>.</summary>
    [JsonPropertyName("sessionState")] public string SessionState { get; }

    [JsonPropertyName("notesState")] public string NotesState { get; }
    [JsonPropertyName("selectedTemplateID")] public string SelectedTemplateId { get; }
    [JsonPropertyName("selectedTemplateName")] public string SelectedTemplateName { get; }
    [JsonPropertyName("selectedTemplateKind")] public string SelectedTemplateKind { get; }
}

public sealed record MeetingDetailPayload : MeetingListRow
{
    public MeetingDetailPayload(MeetingDetail detail, TemplateRecord? template)
        : base(
            detail.Meeting,
            detail.Note(MeetingNoteKind.Generated),
            !string.IsNullOrWhiteSpace(MeetingPayloadMapping.CurrentTranscript(detail)),
            template)
    {
        RawTranscript = MeetingPayloadMapping.CurrentTranscript(detail);
        FormattedNotes = detail.Note(MeetingNoteKind.Generated) ?? "";
        ManualNotes = detail.Note(MeetingNoteKind.Manual) ?? "";
        MicAudioPath = NullIfEmpty(detail.Meeting.Audio.MicrophoneAudioPath);
        SystemAudioPath = NullIfEmpty(detail.Meeting.Audio.SystemAudioPath);
        SavedRecordingPath = MeetingPayloadMapping.SingleRecordingPath(detail.Meeting.Audio.SourcePath);
        SelectedTemplatePrompt = NullIfEmpty(template?.Prompt);
        SpeakerAliases = detail.SpeakerAliases.ToDictionary(alias => alias.SpeakerKey, alias => alias.Alias);
    }

    /// <summary>The transcript the app shows: the user's edited one if there is one, else the model's.</summary>
    [JsonPropertyName("rawTranscript")] public string RawTranscript { get; }

    [JsonPropertyName("formattedNotes")] public string FormattedNotes { get; }
    [JsonPropertyName("manualNotes")] public string ManualNotes { get; }
    [JsonPropertyName("micAudioPath")] public string? MicAudioPath { get; }
    [JsonPropertyName("systemAudioPath")] public string? SystemAudioPath { get; }
    [JsonPropertyName("savedRecordingPath")] public string? SavedRecordingPath { get; }
    [JsonPropertyName("selectedTemplatePrompt")] public string? SelectedTemplatePrompt { get; }

    /// <summary>Windows only: the names the user gave the transcript's speaker labels.</summary>
    [JsonPropertyName("speakerAliases")] public IReadOnlyDictionary<string, string> SpeakerAliases { get; }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public static class MeetingPayloadMapping
{
    /// <summary>
    /// The app's own rule (LibraryHistoryMapper.DisplayedTranscript): an edited transcript wins
    /// whenever one is stored, even a blank one, so this never shows text the app does not.
    /// </summary>
    public static string CurrentTranscript(MeetingDetail detail) =>
        detail.Transcript(MeetingTranscriptKind.Edited)
        ?? detail.Transcript(MeetingTranscriptKind.Raw)
        ?? "";

    /// <summary>
    /// The app stores a meeting's source as every file it was made from, joined with "; " when
    /// there are several (a microphone and a system track, or a resumed meeting). Only a single
    /// file is a path a caller can open; the tracks have their own fields.
    /// </summary>
    public static string? SingleRecordingPath(string? sourcePath) =>
        (sourcePath ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            is [var only] ? only : null;

    /// <summary>macOS's three values, derived here because Windows stores the notes themselves.</summary>
    public static string NotesState(string? generatedNotes, bool hasTranscript) =>
        !string.IsNullOrWhiteSpace(generatedNotes) ? "structured_notes"
        : hasTranscript ? "raw_transcript_fallback"
        : "missing";

    /// <summary>The app's session states folded onto macOS's five meeting statuses.</summary>
    public static string Status(MeetingSessionState state) => state switch
    {
        MeetingSessionState.Completed => "completed",
        MeetingSessionState.NoteOnly => "note_only",
        MeetingSessionState.Failed or MeetingSessionState.Cancelled => "failed",
        MeetingSessionState.Stopping or MeetingSessionState.Finalizing or MeetingSessionState.RecoverableInterruption => "processing",
        _ => "recording"
    };

    public static string HistoryKindName(LibraryHistoryKind kind) =>
        kind == LibraryHistoryKind.Meetings ? "meetings" : "dictations";

    /// <summary>
    /// A meeting keeps its template's name after the template is renamed or deleted, so a name
    /// with no template behind it is still a custom one unless it is one of the built-ins.
    /// </summary>
    public static string TemplateKind(string templateName, TemplateRecord? template) =>
        string.IsNullOrWhiteSpace(templateName) ? "auto"
        : template is null && MeetingSummaryService.IsBuiltInTemplate(templateName) ? "builtin"
        : "custom";
}

/// <summary>macOS's history record. <c>parentID</c> is the record's own id for a dictation.</summary>
public sealed record HistorySourcePayload
{
    public HistorySourcePayload(LibraryHistorySource source)
    {
        Kind = MeetingPayloadMapping.HistoryKindName(source.Kind);
        Id = source.Id;
        ParentId = source.ParentId;
        Date = CliOutput.PreciseTimestamp(source.Date);
        Title = source.Title;
        Text = source.Text;
        Revision = source.Revision;
        TextIsTruncated = source.TextIsTruncated;
    }

    [JsonPropertyName("kind")] public string Kind { get; }
    [JsonPropertyName("id")] public string Id { get; }
    [JsonPropertyName("parentID")] public string ParentId { get; }
    [JsonPropertyName("date")] public string Date { get; }

    /// <summary>On macOS the app dictated into, which Windows does not record.</summary>
    [JsonPropertyName("title")] public string Title { get; }

    [JsonPropertyName("text")] public string Text { get; }
    [JsonPropertyName("revision")] public string Revision { get; }
    [JsonPropertyName("textIsTruncated")] public bool TextIsTruncated { get; }
}

public sealed record TextRangePayload(
    [property: JsonPropertyName("location")] int Location,
    [property: JsonPropertyName("length")] int Length);

/// <summary>macOS's meeting passage: a bounded quote, with where it sits in the text it came from.</summary>
public sealed record MeetingPassagePayload
{
    public MeetingPassagePayload(MeetingPassage passage, int ordinal)
    {
        SourceKey = $"S{ordinal}";
        MeetingId = passage.MeetingId;
        Kind = passage.Kind switch
        {
            MeetingPassageKind.GeneratedNotes => "generatedNotes",
            MeetingPassageKind.ManualNotes => "manualNotes",
            _ => "transcript"
        };
        Id = $"{passage.MeetingId}:{Kind}:{passage.Location}";
        Title = passage.Title;
        StartDate = CliOutput.PreciseTimestamp(passage.StartDate);
        Excerpt = passage.Excerpt;
        Range = new TextRangePayload(passage.Location, passage.Length);
        Revision = passage.Revision;
    }

    [JsonPropertyName("id")] public string Id { get; }
    [JsonPropertyName("sourceKey")] public string SourceKey { get; }
    [JsonPropertyName("meetingID")] public string MeetingId { get; }
    [JsonPropertyName("title")] public string Title { get; }
    [JsonPropertyName("startDate")] public string StartDate { get; }
    [JsonPropertyName("kind")] public string Kind { get; }
    [JsonPropertyName("excerpt")] public string Excerpt { get; }
    [JsonPropertyName("range")] public TextRangePayload Range { get; }
    [JsonPropertyName("revision")] public string Revision { get; }
}

public sealed record HistoryPacketPayload
{
    public const string CoverageText =
        "Partial samples, not exhaustive history. Each meeting is one bounded excerpt; read it in full with " +
        "`muesli-cli meetings get <meetingID>`. Windows records no screen history, so captures is always empty.";

    public HistoryPacketPayload(LibraryHistoryPacket packet)
    {
        From = CliOutput.PreciseTimestamp(packet.From);
        Until = CliOutput.PreciseTimestamp(packet.Until);
        Meetings = [.. packet.Meetings.Select((passage, index) => new MeetingPassagePayload(passage, index + 1))];
        History = [.. packet.History.Select(source => new HistorySourcePayload(source))];
    }

    [JsonPropertyName("from")] public string From { get; }
    [JsonPropertyName("until")] public string Until { get; }

    /// <summary>Screen captures on macOS. Kept so one reader handles both platforms.</summary>
    [JsonPropertyName("captures")] public IReadOnlyList<object> Captures => [];

    [JsonPropertyName("meetings")] public IReadOnlyList<MeetingPassagePayload> Meetings { get; }
    [JsonPropertyName("history")] public IReadOnlyList<HistorySourcePayload> History { get; }
    [JsonPropertyName("coverage")] public string Coverage => CoverageText;
}
