using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Muesli.Windows.Services.Persistence;

/// <summary>The kinds of history a reader can be asked for. Windows records these two.</summary>
public enum LibraryHistoryKind
{
    Meetings,
    Dictations
}

/// <summary>Which of a meeting's texts a passage was cut from.</summary>
public enum MeetingPassageKind
{
    GeneratedNotes,
    ManualNotes,
    Transcript
}

/// <summary>
/// One text record as it stood when it was read. <see cref="Revision"/> is a digest of the whole
/// record, so a caller that kept a quote can tell whether the record has changed since.
/// </summary>
public sealed record LibraryHistorySource
{
    public LibraryHistoryKind Kind { get; init; }
    public string Id { get; init; } = "";
    public string ParentId { get; init; } = "";
    public DateTimeOffset Date { get; init; }
    public string Title { get; init; } = "";
    public string Text { get; init; } = "";
    public string Revision { get; init; } = "";
    public bool TextIsTruncated { get; init; }
}

/// <summary>
/// A bounded quote from one meeting. <see cref="Location"/> and <see cref="Length"/> place the
/// excerpt in the text it came from, in UTF-16 units; the whole text is the meeting record's.
/// </summary>
public sealed record MeetingPassage
{
    public string MeetingId { get; init; } = "";
    public string Title { get; init; } = "";
    public DateTimeOffset StartDate { get; init; }
    public MeetingPassageKind Kind { get; init; }
    public string Excerpt { get; init; } = "";
    public int Location { get; init; }
    public int Length { get; init; }
    public string Revision { get; init; } = "";
}

/// <summary>What <see cref="LibraryHistoryReader.Sample"/> found. Always a sample, never everything.</summary>
public sealed record LibraryHistoryPacket
{
    public DateTimeOffset From { get; init; }
    public DateTimeOffset Until { get; init; }
    public IReadOnlyList<MeetingPassage> Meetings { get; init; } = [];
    public IReadOnlyList<LibraryHistorySource> History { get; init; } = [];
}

/// <summary>
/// Bounded, read-only retrieval over the library for anything that hands history to a model or a
/// script: the command line tool today, and chat inside the app. It only reads through the
/// repositories, so it works over a read-only store as well as the app's own. Wrap a call in
/// <see cref="MuesliPersistenceStore.ReadSnapshot{T}"/> when another process may be writing.
/// </summary>
public sealed class LibraryHistoryReader
{
    /// <summary>The longest interval one sample may cover.</summary>
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromDays(31);

    /// <summary>The longest topic a sample may be narrowed by, in UTF-8 bytes.</summary>
    public const int MaximumQueryBytes = 300;

    /// <summary>The most text <see cref="Read"/> returns unless asked for all of it, in UTF-8 bytes.</summary>
    public const int SourceTextLimitBytes = 16_000;

    /// <summary>
    /// The most text one meeting contributes to a sample, in UTF-8 bytes. Twelve meetings at this
    /// size stay under ten thousand bytes, so meetings cannot crowd everything else out of a prompt.
    /// </summary>
    public const int PassageLimitBytes = 800;

    private const int Buckets = 6;
    private const int RecordsPerBucket = 2;

    // How much text before the first matching word a passage keeps, so the match reads in context.
    private const int LeadCharacters = 200;

    private readonly MuesliPersistenceStore _store;

    public LibraryHistoryReader(MuesliPersistenceStore store) => _store = store;

    /// <summary>
    /// Samples the half-open interval [<paramref name="from"/>, <paramref name="until"/>): six
    /// equal portions, at most two records of each selected kind from each, newest first within a
    /// portion. A busy stretch therefore cannot hide a quiet one. <paramref name="query"/> narrows
    /// the records before they are sampled, using the library's full-text index.
    /// </summary>
    /// <exception cref="ArgumentException">The interval or the query is outside the limits.</exception>
    public LibraryHistoryPacket Sample(
        DateTimeOffset from,
        DateTimeOffset until,
        IReadOnlySet<LibraryHistoryKind> kinds,
        string query = "")
    {
        if (from >= until || until - from > MaximumInterval || Encoding.UTF8.GetByteCount(query) > MaximumQueryBytes)
        {
            throw new ArgumentException(
                "Choose an interval of at most 31 days and a query of at most 300 bytes.");
        }

        var meetings = new List<MeetingPassage>();
        var history = new List<LibraryHistorySource>();
        var span = until - from;
        for (var bucket = 0; bucket < Buckets; bucket++)
        {
            var start = from + (span * bucket / Buckets);

            // The repositories' upper bound is inclusive and instants are whole ticks, so one tick
            // short of the next portion's start is exactly "before it".
            var last = (bucket == Buckets - 1 ? until : from + (span * (bucket + 1) / Buckets)).AddTicks(-1);
            if (last < start)
            {
                continue;
            }

            if (kinds.Contains(LibraryHistoryKind.Meetings))
            {
                meetings.AddRange(Ids(SearchRecordKinds.Meeting, start, last, query)
                    .Select(id => _store.Meetings.FindDetail(id))
                    .OfType<MeetingDetail>()
                    .Select(detail => Passage(detail, query))
                    .OfType<MeetingPassage>());
            }

            if (kinds.Contains(LibraryHistoryKind.Dictations))
            {
                history.AddRange(Ids(SearchRecordKinds.Dictation, start, last, query)
                    .Select(id => _store.Dictations.Find(id))
                    .OfType<DictationRecord>()
                    .Where(dictation => !string.IsNullOrWhiteSpace(dictation.Text))
                    .Select(dictation => Source(dictation, fullText: false)));
            }
        }

        return new LibraryHistoryPacket
        {
            From = from,
            Until = until,
            Meetings = [.. meetings.OrderBy(passage => passage.StartDate).ThenBy(passage => passage.MeetingId, StringComparer.Ordinal)],
            History = [.. history.OrderBy(source => source.Date).ThenBy(source => source.Id, StringComparer.Ordinal)]
        };
    }

    /// <summary>
    /// Reads one record by id, or null when it does not exist. Meetings are not read here: a
    /// meeting has several texts, and the meeting record is how to get them.
    /// </summary>
    public LibraryHistorySource? Read(LibraryHistoryKind kind, string id, bool fullText = false) =>
        kind == LibraryHistoryKind.Dictations && _store.Dictations.Find(id) is { } dictation
            ? Source(dictation, fullText)
            : null;

    private IEnumerable<string> Ids(SearchRecordKinds kind, DateTimeOffset since, DateTimeOffset until, string query)
    {
        if (!string.IsNullOrWhiteSpace(query))
        {
            return _store.Search.Search(new SearchQuery
            {
                Text = query,
                Kinds = kind,
                Since = since,
                Until = until,
                Sort = SearchSort.NewestFirst,
                Limit = RecordsPerBucket
            }).Select(hit => hit.RecordId);
        }

        return kind == SearchRecordKinds.Meeting
            ? _store.Meetings
                .List(new MeetingQuery { Since = since, Until = until, Limit = RecordsPerBucket })
                .Select(meeting => meeting.Id)
            : _store.Dictations
                .List(new DictationQuery { Since = since, Until = until, Limit = RecordsPerBucket })
                .Select(dictation => dictation.Id);
    }

    private static LibraryHistorySource Source(DictationRecord dictation, bool fullText)
    {
        var text = fullText ? dictation.Text : Utf8Prefix(dictation.Text, SourceTextLimitBytes);
        return new LibraryHistorySource
        {
            Kind = LibraryHistoryKind.Dictations,
            Id = dictation.Id,
            ParentId = dictation.Id,
            Date = dictation.CreatedAtUtc,
            Text = text,
            Revision = Digest("dictations", dictation.Id, dictation.CreatedAtUtc.UtcTicks.ToString(), dictation.Text),
            TextIsTruncated = text.Length < dictation.Text.Length
        };
    }

    /// <summary>
    /// The one passage a meeting contributes: from its generated notes, else the user's own notes,
    /// else the transcript the app displays. With a query, the first of those that contains one of
    /// its words is used instead and the passage starts just before that word.
    /// </summary>
    private static MeetingPassage? Passage(MeetingDetail detail, string query)
    {
        var generated = detail.Note(MeetingNoteKind.Generated) ?? "";
        var manual = detail.Note(MeetingNoteKind.Manual) ?? "";
        var transcript = detail.Transcript(MeetingTranscriptKind.Edited)
            ?? detail.Transcript(MeetingTranscriptKind.Raw)
            ?? "";
        (MeetingPassageKind Kind, string Text)[] texts =
        [
            (MeetingPassageKind.GeneratedNotes, generated),
            (MeetingPassageKind.ManualNotes, manual),
            (MeetingPassageKind.Transcript, transcript)
        ];

        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var chosen = texts
            .Select(text => (text.Kind, text.Text, Match: FirstMatch(text.Text, words)))
            .Where(text => !string.IsNullOrWhiteSpace(text.Text))
            .OrderBy(text => text.Match < 0)
            .FirstOrDefault();
        if (chosen.Text is null)
        {
            return null;
        }

        var start = Math.Max(0, chosen.Match - LeadCharacters);
        if (start > 0 && char.IsLowSurrogate(chosen.Text[start]))
        {
            start++;
        }

        var excerpt = Utf8Prefix(chosen.Text[start..], PassageLimitBytes);
        return new MeetingPassage
        {
            MeetingId = detail.Meeting.Id,
            Title = detail.Meeting.Title,
            StartDate = detail.Meeting.CreatedAtUtc,
            Kind = chosen.Kind,
            Excerpt = excerpt,
            Location = start,
            Length = excerpt.Length,
            Revision = Digest(
                "meetings",
                detail.Meeting.Id,
                detail.Meeting.CreatedAtUtc.UtcTicks.ToString(),
                detail.Meeting.Title,
                transcript,
                generated,
                manual)
        };
    }

    private static int FirstMatch(string text, string[] words) =>
        words
            .Select(word => text.IndexOf(word, StringComparison.OrdinalIgnoreCase))
            .Where(index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();

    /// <summary>The longest prefix that fits in <paramref name="limit"/> UTF-8 bytes without splitting a character.</summary>
    private static string Utf8Prefix(string text, int limit)
    {
        if (Encoding.UTF8.GetByteCount(text) <= limit)
        {
            return text;
        }

        var bytes = 0;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > limit)
            {
                break;
            }

            bytes += rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }

        return text[..length];
    }

    // A JSON array keeps the field boundaries, so two different records cannot hash the same text.
    private static string Digest(params string[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));
}
