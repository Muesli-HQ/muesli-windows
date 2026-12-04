using System.Globalization;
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

    // How many candidates are fetched at a time while looking for a portion's usable records.
    private const int PageSize = 8;

    // How much text before the first matching word a passage keeps, so the match reads in context.
    private const int LeadCharacters = 200;

    private readonly MuesliPersistenceStore _store;

    public LibraryHistoryReader(MuesliPersistenceStore store) => _store = store;

    /// <summary>
    /// Samples the half-open interval [<paramref name="from"/>, <paramref name="until"/>): six
    /// equal portions, at most two records of each selected kind from each, newest first within a
    /// portion. A busy stretch therefore cannot hide a quiet one. Records with no text to return
    /// (a meeting still recording, an empty dictation) are passed over before the two are counted,
    /// so they cannot hide older records that have some.
    /// <para>
    /// <paramref name="query"/> narrows the records before they are sampled. A dictation qualifies
    /// exactly as it does on macOS: its text or title contains the whole query, ignoring case.
    /// macOS finds meetings through a retrieval index Windows does not have, so a meeting
    /// qualifies here when its notes and displayed transcript together contain every word of the
    /// query as a whole word, ignoring case and accents; the full-text index finds the candidates
    /// and those texts confirm each one, because the index also covers text no passage is cut
    /// from. A meeting's excerpt starts just before the first of the words.
    /// </para>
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

        var words = Words(query);
        var meetings = new List<MeetingPassage>();
        var history = new List<LibraryHistorySource>();
        var queried = !string.IsNullOrWhiteSpace(query);

        // The index is asked for the same words the meeting's texts are checked for, so the two
        // agree on what a multi-word query means: every word, in any order.
        var indexQuery = string.Join(' ', words);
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

            // A query with no letters or digits has no words for a meeting to contain.
            if (kinds.Contains(LibraryHistoryKind.Meetings) && (!queried || words.Length > 0))
            {
                meetings.AddRange(Ids(SearchRecordKinds.Meeting, start, last, indexQuery)
                    .Select(id => _store.Meetings.FindDetail(id))
                    .OfType<MeetingDetail>()
                    .Select(detail => Passage(detail, words))
                    .OfType<MeetingPassage>()
                    .Take(RecordsPerBucket));
            }

            if (kinds.Contains(LibraryHistoryKind.Dictations))
            {
                // The portion's dictations are read newest first and matched here, not through
                // the index: the index matches words, and the macOS rule is a substring.
                history.AddRange(Ids(SearchRecordKinds.Dictation, start, last, "")
                    .Select(id => _store.Dictations.Find(id))
                    .OfType<DictationRecord>()
                    .Where(dictation => !string.IsNullOrWhiteSpace(dictation.Text)
                        && (!queried
                            || $"{dictation.Text}\n{dictation.Title}".Contains(query, StringComparison.OrdinalIgnoreCase)))
                    .Select(dictation => Source(dictation, fullText: false))
                    .Take(RecordsPerBucket));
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

    /// <summary>
    /// Candidate ids for one portion, newest first, fetched a page at a time and only as far as
    /// the caller reads: it stops once it has its two usable records.
    /// </summary>
    private IEnumerable<string> Ids(SearchRecordKinds kind, DateTimeOffset since, DateTimeOffset until, string query)
    {
        for (var offset = 0; ; offset += PageSize)
        {
            var page = Page(kind, since, until, query, offset);
            foreach (var id in page)
            {
                yield return id;
            }

            if (page.Count < PageSize)
            {
                yield break;
            }
        }
    }

    private List<string> Page(SearchRecordKinds kind, DateTimeOffset since, DateTimeOffset until, string query, int offset)
    {
        if (!string.IsNullOrWhiteSpace(query))
        {
            return [.. _store.Search.Search(new SearchQuery
            {
                Text = query,
                Kinds = kind,

                // Only the columns a passage is cut from. A match on a title, a folder or a
                // speaker's name would bring back a meeting with nothing about the query in it.
                Fields = SearchFields.Transcript | SearchFields.Notes,

                // A script asked for this word, not for words that begin with it.
                PrefixMatchLastTerm = false,
                Since = since,
                Until = until,
                Sort = SearchSort.NewestFirst,
                Limit = PageSize,
                Offset = offset
            }).Select(hit => hit.RecordId)];
        }

        return kind == SearchRecordKinds.Meeting
            ? [.. _store.Meetings
                .List(new MeetingQuery { Since = since, Until = until, Limit = PageSize, Offset = offset })
                .Select(meeting => meeting.Id)]
            : [.. _store.Dictations
                .List(new DictationQuery { Since = since, Until = until, Limit = PageSize, Offset = offset })
                .Select(dictation => dictation.Id)];
    }

    /// <summary>
    /// The record with its text bounded to its beginning, as on macOS: a query that matched
    /// further in, or in the title, still returns the beginning, and <c>TextIsTruncated</c> says
    /// there is more.
    /// </summary>
    private static LibraryHistorySource Source(DictationRecord dictation, bool fullText)
    {
        var text = fullText ? dictation.Text : Utf8Prefix(dictation.Text, SourceTextLimitBytes);
        return new LibraryHistorySource
        {
            Kind = LibraryHistoryKind.Dictations,
            Id = dictation.Id,
            ParentId = dictation.Id,
            Date = dictation.CreatedAtUtc,
            Title = dictation.Title,
            Text = text,
            Revision = Digest(
                "dictations",
                dictation.Id,
                dictation.CreatedAtUtc.UtcTicks.ToString(),
                dictation.Title,
                dictation.Text),
            TextIsTruncated = text.Length < dictation.Text.Length
        };
    }

    /// <summary>
    /// The one passage a meeting contributes: from its generated notes, else the user's own notes,
    /// else the transcript the app displays. With a query, the first of those that contains one of
    /// its words is used instead and the passage starts just before that word; a meeting none of
    /// whose texts contains one contributes nothing.
    /// </summary>
    private static MeetingPassage? Passage(MeetingDetail detail, string[] words)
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

        if (!words.All(word => texts.Any(text => Match(text.Text, word) >= 0)))
        {
            return null;
        }

        var chosen = texts
            .Select(text => (text.Kind, text.Text, Match: FirstMatch(text.Text, words)))
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text.Text) && (words.Length == 0 || text.Match >= 0));
        if (chosen.Text is null)
        {
            return null;
        }

        var start = StartBefore(chosen.Text, chosen.Match);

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

    /// <summary>
    /// The query as the full-text index sees it: runs of letters and digits, everything else a
    /// separator.
    /// </summary>
    private static string[] Words(string query)
    {
        var words = new List<string>();
        var start = -1;
        for (var index = 0; index <= query.Length; index++)
        {
            var inWord = index < query.Length && char.IsLetterOrDigit(query[index]);
            if (inWord && start < 0)
            {
                start = index;
            }
            else if (!inWord && start >= 0)
            {
                words.Add(query[start..index]);
                start = -1;
            }
        }

        return [.. words];
    }

    /// <summary>
    /// Where the earliest of <paramref name="words"/> stands in <paramref name="text"/> as a whole
    /// word, or -1. Case and accents are ignored, as they are by the full-text index.
    /// </summary>
    private static int FirstMatch(string text, string[] words) =>
        words
            .Select(word => Match(text, word))
            .Where(index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();

    /// <summary>Where <paramref name="word"/> first stands in <paramref name="text"/> as a whole word, or -1.</summary>
    private static int Match(string text, string word)
    {
        var (folded, origins) = Fold(text);
        var (needle, _) = Fold(word);
        if (needle.Length == 0)
        {
            return -1;
        }

        for (var from = 0; from < folded.Length;)
        {
            var index = folded.IndexOf(needle, from, StringComparison.Ordinal);
            if (index < 0)
            {
                return -1;
            }

            var end = index + needle.Length;
            if ((index == 0 || !char.IsLetterOrDigit(folded[index - 1]))
                && (end == folded.Length || !char.IsLetterOrDigit(folded[end])))
            {
                return origins[index];
            }

            from = index + 1;
        }

        return -1;
    }

    /// <summary>
    /// The text with case and accents removed, and for each character of the result where it came
    /// from. Done by hand rather than with a culture-aware comparison, so the rule is the full-text
    /// index's (drop accents, ignore case) and not a culture's. It needs the system's Unicode
    /// data: a process built with invariant globalization would leave the accents in.
    /// </summary>
    private static (string Folded, int[] Origins) Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        var origins = new List<int>(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character < 0x80)
            {
                folded.Append(char.ToUpperInvariant(character));
                origins.Add(index);
                continue;
            }

            // A lone surrogate cannot be normalized; a pair carries no accent to remove.
            var parts = char.IsSurrogate(character)
                ? character.ToString()
                : character.ToString().Normalize(NormalizationForm.FormD);
            foreach (var part in parts)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(part) != UnicodeCategory.NonSpacingMark)
                {
                    folded.Append(char.ToUpperInvariant(part));
                    origins.Add(index);
                }
            }
        }

        return (folded.ToString(), [.. origins]);
    }

    /// <summary>
    /// Where to start quoting so that the word at <paramref name="match"/> reads in context,
    /// never in the middle of a character. The start of the text when there is no match.
    /// </summary>
    private static int StartBefore(string text, int match)
    {
        var start = Math.Max(0, match - LeadCharacters);
        return start > 0 && char.IsLowSurrogate(text[start]) ? start + 1 : start;
    }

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
