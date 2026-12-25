using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services.Persistence;

public enum LibrarySearchKind
{
    Dictation,
    Meeting,
    Command,
    AutoType,
    Chat
}

public enum LibrarySearchPeriod
{
    AnyTime,
    Today,
    PastWeek,
    PastMonth
}

public sealed record LibrarySearchRequest
{
    public string Text { get; init; } = "";
    public IReadOnlySet<LibrarySearchKind> Kinds { get; init; } = new HashSet<LibrarySearchKind>(Enum.GetValues<LibrarySearchKind>());
    public DateTimeOffset? Since { get; init; }
    public string? AppId { get; init; }
    public IReadOnlySet<string>? MeetingIds { get; init; }
    public int Limit { get; init; } = LibrarySearch.MaximumResults;

    public static DateTimeOffset? StartOf(LibrarySearchPeriod period, DateTimeOffset now) => period switch
    {
        LibrarySearchPeriod.Today => new DateTimeOffset(now.LocalDateTime.Date),
        LibrarySearchPeriod.PastWeek => now.AddDays(-7),
        LibrarySearchPeriod.PastMonth => now.AddDays(-30),
        _ => null
    };
}

public sealed record LibrarySearchHit
{
    public required LibrarySearchKind Kind { get; init; }
    public required string Id { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string Title { get; init; } = "";
    public string FullText { get; init; } = "";
    public IReadOnlyList<TextHighlight> TitleHighlights { get; init; } = [];
    public SearchExcerpt Excerpt { get; init; } = SearchExcerpt.Empty;
    public string MatchedIn { get; init; } = "";
    public int DurationMs { get; init; }
    public string ModelProfile { get; init; } = "";
    public DictationApp? App { get; init; }
    public string? MeetingId { get; init; }
}

public sealed record LibrarySearchResult(
    IReadOnlyList<LibrarySearchHit> Hits,
    IReadOnlyDictionary<LibrarySearchKind, int> Counts)
{
    public static LibrarySearchResult Empty { get; } = new([], new Dictionary<LibrarySearchKind, int>());

    public int Count(LibrarySearchKind kind) => Counts.GetValueOrDefault(kind);
}

public sealed partial class LibrarySearch(SqliteLibraryHistoryAdapter history)
{
    public const int MaximumResults = 100;
    private const int ExcerptLength = 220;

    public LibrarySearchResult Search(LibrarySearchRequest request, CancellationToken cancellationToken = default)
    {
        var text = LibrarySearchText.Parse(request.Text);
        if (text is null && (request.MeetingIds is null || !string.IsNullOrWhiteSpace(request.Text))) return LibrarySearchResult.Empty;

        var appId = DictationApps.NormalizeId(request.AppId);
        var candidates = Candidates(text, cancellationToken).Where(item => Accepts(request, appId, item)).ToList();
        if (candidates.Count == 0 && text is { IsAnywhere: false })
        {
            text = text.MatchingAnywhere();
            candidates = Scan(text, cancellationToken).Where(item => Accepts(request, appId, item)).ToList();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var counts = candidates.GroupBy(item => item.Kind).ToDictionary(group => group.Key, group => group.Count());
        var hits = new List<LibrarySearchHit>();
        foreach (var candidate in candidates
            .Where(item => request.Kinds.Contains(item.Kind))
            .OrderBy(item => item.Tier)
            .ThenByDescending(item => item.CreatedAt)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .Take(request.Limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((candidate.Document ?? Load(candidate)) is { } document) hits.Add(Hit(document, text));
        }

        return new LibrarySearchResult(hits, counts);
    }

    public IReadOnlyList<MeetingPerson> People(string profileRoot, string? text, int limit = MaximumResults) =>
        MeetingPeople.Read(profileRoot, MeetingIds()).People
            .Where(person => string.IsNullOrWhiteSpace(text) || person.Matches(text))
            .Take(limit)
            .ToList();

    private IReadOnlySet<string> MeetingIds() => history.Store.Database.Read(connection =>
    {
        using var command = Db.Command(connection, "SELECT id FROM meetings;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    });

    private static bool Accepts(LibrarySearchRequest request, string? appId, Candidate item) =>
        (request.Since is not { } since || item.CreatedAt >= since) &&
        (request.MeetingIds is not { } meetings || (item.Kind == LibrarySearchKind.Meeting && meetings.Contains(item.Id))) &&
        (appId is null || item.AppId == appId);

    private IEnumerable<Candidate> Candidates(LibrarySearchText? text, CancellationToken cancellationToken) =>
        text is null ? AllMeetings()
        : text.IsAnywhere ? Scan(text, cancellationToken)
        : Indexed(text).Concat(Matching(OtherDocuments(), text, cancellationToken));

    private IEnumerable<Candidate> Scan(LibrarySearchText text, CancellationToken cancellationToken) =>
        Matching(Documents(), text, cancellationToken);

    private static IEnumerable<Candidate> Matching(
        IEnumerable<Document> documents, LibrarySearchText text, CancellationToken cancellationToken)
    {
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = document.Fields.Select(field => field.Text).Append(document.Title).ToList();
            if (!text.Matches(fields)) continue;
            var tier = document.HasTitle && text.ContainsPhrase(document.Title) ? Tier.Title
                : fields.Any(text.ContainsPhrase) ? Tier.Phrase
                : Tier.Terms;
            yield return new Candidate(document.Kind, document.Id, document.CreatedAt, tier, document.App?.Id, document);
        }
    }

    private IReadOnlyList<Candidate> AllMeetings() =>
        history.Store.Database.Read(connection =>
        {
            using var command = Db.Command(connection, "SELECT id, created_at_utc FROM meetings;");
            using var reader = command.ExecuteReader();
            var found = new List<Candidate>();
            while (reader.Read()) found.Add(new Candidate(LibrarySearchKind.Meeting, reader.GetString(0), reader.Instant(1), Tier.Phrase, null, null));
            return found;
        });

    private IReadOnlyList<Candidate> Indexed(LibrarySearchText text)
    {
        var terms = SqliteSearchRepository.BuildMatch(new SearchQuery { Text = text.Text });
        var phrase = $"\"{text.Text.Replace("\"", "\"\"")}\"*";
        if (terms is null) return [];
        return history.Store.Database.Read(connection =>
        {
            var titles = Rows(connection, $"title : {phrase}");
            var phrases = Rows(connection, phrase);
            var checksModels = MatchesAModelName(connection, text);
            using var command = Db.Command(connection, $"""
                SELECT i.rowid, i.record_kind, i.record_id, i.created_at, COALESCE(d.model_profile, ''),
                       COALESCE({(checksModels ? "d.text" : "NULL")},
                                e.content || char(10) || i.title || char(10) || i.notes || char(10) || i.aliases || char(10) || i.folder),
                       d.app_id
                FROM search_index i
                LEFT JOIN dictations d ON i.record_kind = '{PersistenceSchema.DictationKind}' AND d.id = i.record_id
                LEFT JOIN meeting_transcripts e
                    ON i.record_kind = '{PersistenceSchema.MeetingKind}' AND e.meeting_id = i.record_id AND e.kind = 'edited'
                WHERE search_index MATCH $match AND i.record_kind <> '{PersistenceSchema.FolderKind}';
                """).Bind("$match", terms);
            using var reader = command.ExecuteReader();
            var found = new List<Candidate>();
            while (reader.Read())
            {
                if (reader.Text(5) is { } current && !text.Matches([current])) continue;
                var row = reader.GetInt64(0);
                found.Add(new Candidate(
                    KindOf(reader.GetString(1), reader.GetString(4)),
                    reader.GetString(2),
                    PersistenceTime.FromStorage(reader.Int64(3)),
                    titles.Contains(row) ? Tier.Title : phrases.Contains(row) ? Tier.Phrase : Tier.Terms,
                    DictationApps.NormalizeId(reader.Text(6)),
                    null));
            }

            return found;
        });
    }

    private static HashSet<long> Rows(SqliteConnection connection, string match)
    {
        using var command = Db.Command(connection, "SELECT rowid FROM search_index WHERE search_index MATCH $match;").Bind("$match", match);
        using var reader = command.ExecuteReader();
        var rows = new HashSet<long>();
        while (reader.Read()) rows.Add(reader.GetInt64(0));
        return rows;
    }

    private static bool MatchesAModelName(SqliteConnection connection, LibrarySearchText text)
    {
        using var command = Db.Command(connection, "SELECT DISTINCT model_profile FROM dictations;");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (text.BestField([reader.TextOrEmpty(0)]) >= 0) return true;
        }

        return false;
    }

    private IReadOnlyList<Document> Documents()
    {
        var folders = history.LoadMeetingFolders().ToDictionary(folder => folder.Id, folder => folder.Name, StringComparer.Ordinal);
        return history.LoadDictations().Select(ToDocument)
            .Concat(history.LoadMeetings().Select(meeting => ToDocument(meeting, folders.GetValueOrDefault(meeting.FolderId ?? "", ""), [])))
            .Concat(OtherDocuments())
            .ToList();
    }

    private Document? Load(Candidate candidate)
    {
        var store = history.Store;
        if (candidate.Kind != LibrarySearchKind.Meeting)
        {
            return store.Dictations.Find(candidate.Id) is { } dictation ? ToDocument(LibraryHistoryMapper.ToPersisted(dictation)) : null;
        }

        return store.Meetings.FindDetail(candidate.Id) is { } detail
            ? ToDocument(
                LibraryHistoryMapper.ToPersisted(detail),
                detail.Meeting.FolderId is { } folder ? store.Folders.Find(folder)?.Name ?? "" : "",
                detail.FollowUps.Select(item => $"{item.Text} {item.Owner}".Trim()))
            : null;
    }

    private static Document ToDocument(PersistedDictation dictation) => new(
        KindOf(PersistenceSchema.DictationKind, dictation.ModelProfile),
        dictation.Id,
        PersistenceTime.Normalize(dictation.Timestamp),
        SingleLine(dictation.Text),
        HasTitle: false,
        [new Field("", dictation.Text ?? "")],
        dictation.DurationMs,
        dictation.ModelProfile ?? "")
    {
        App = HistoryApps.Of(dictation.AppId, dictation.AppName)
    };

    private static Document ToDocument(PersistedMeeting meeting, string folder, IEnumerable<string> followUps) => new(
        LibrarySearchKind.Meeting,
        meeting.Id,
        PersistenceTime.Normalize(meeting.CreatedAt),
        meeting.Title ?? "",
        HasTitle: true,
        [
            new Field("Notes", meeting.Summary ?? "", FieldFormat.Markdown),
            new Field("Written notes", meeting.ManualNotes ?? ""),
            new Field("Transcript", meeting.Transcript ?? "", FieldFormat.Transcript),
            new Field("Speaker", string.Join(", ", meeting.SpeakerAliases.Values)),
            new Field("Follow-up", string.Join("\n", followUps)),
            new Field("Folder", folder)
        ],
        meeting.DurationMs,
        meeting.ModelProfile ?? "")
    {
        SpeakerNames = meeting.SpeakerAliases
    };

    private static LibrarySearchKind KindOf(string recordKind, string? modelProfile) =>
        recordKind == PersistenceSchema.MeetingKind ? LibrarySearchKind.Meeting
        : modelProfile == ComputerUseConfiguration.HistoryLabel ? LibrarySearchKind.Command
        : LibrarySearchKind.Dictation;

    private IReadOnlyList<Document> OtherDocuments() =>
        history.Store.Database.Read(connection =>
        {
            var documents = new List<Document>();
            using (var command = Db.Command(connection, """
                SELECT s.id, s.last_activity_at_utc, s.target_app_name, s.target_app_id,
                       group_concat(e.context_before || e.accepted_text, char(10) ORDER BY e.id)
                FROM cotypist_sessions s JOIN cotypist_suggestions e ON e.session_id = s.id AND e.accepted_text <> ''
                GROUP BY s.id;
                """))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var written = reader.TextOrEmpty(4);
                    documents.Add(new Document(
                        LibrarySearchKind.AutoType, reader.GetInt64(0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        reader.Instant(1), SingleLine(written), HasTitle: false, [new Field("", written)])
                    { App = HistoryApps.Of(reader.TextOrEmpty(3), reader.TextOrEmpty(2)) });
                }
            }

            using (var command = Db.Command(connection, """
                SELECT t.id, t.updated_at_utc, COALESCE(json_extract(t.body, '$.title'), ''),
                       (SELECT meeting_id FROM meeting_chat_thread_meetings WHERE session_id = t.id AND role = 'anchor'),
                       group_concat(json_extract(u.body, '$.question') ||
                           CASE WHEN u.state = 'completed' THEN char(10) || COALESCE(json_extract(u.body, '$.originalAnswer'), '') ELSE '' END,
                           char(10) ORDER BY u.ordinal)
                FROM meeting_chat_threads t JOIN meeting_chat_turns u ON u.session_id = t.id AND u.state <> 'sourceDeleted'
                GROUP BY t.id;
                """))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    documents.Add(new Document(
                        LibrarySearchKind.Chat, reader.GetString(0), reader.Instant(1), reader.TextOrEmpty(2),
                        HasTitle: true, [new Field("", reader.TextOrEmpty(4))])
                    { MeetingId = reader.Text(3) });
                }
            }

            return documents;
        });

    private static LibrarySearchHit Hit(Document document, LibrarySearchText? text)
    {
        var best = text?.BestField(document.Fields.Select(field => field.Text).ToList()) ?? -1;
        var field = best >= 0
            ? document.Fields[best]
            : document.Fields.FirstOrDefault(item => item.Text.Length > 0) ?? new Field("", "");
        var shown = Readable(document, field, best >= 0 ? text : null);
        return new LibrarySearchHit
        {
            Kind = document.Kind,
            Id = document.Id,
            CreatedAt = document.CreatedAt,
            Title = document.Title,
            TitleHighlights = document.HasTitle ? text?.Highlights(document.Title) ?? [] : [],
            FullText = document.Kind is LibrarySearchKind.Meeting ? "" : document.Fields[0].Text,
            Excerpt = text?.Excerpt(shown, ExcerptLength) ?? new SearchExcerpt(ShortText.Shorten(SingleLine(shown), ExcerptLength), []),
            MatchedIn = best >= 0 ? field.Label : "",
            DurationMs = document.DurationMs,
            ModelProfile = document.ModelProfile,
            App = document.App,
            MeetingId = document.Kind == LibrarySearchKind.Meeting ? document.Id : document.MeetingId
        };
    }

    private static string Readable(Document document, Field field, LibrarySearchText? text)
    {
        var clean = field.Format switch
        {
            FieldFormat.Markdown => MeetingPreviewText.PlainText(field.Text, includeHeadings: false),
            FieldFormat.Transcript => SpokenText(field.Text, document.SpeakerNames),
            _ => field.Text
        };
        if (clean.Length > 0 && (text is null || text.BestField([clean]) >= 0)) return clean;
        return field.Format == FieldFormat.Markdown ? MeetingPreviewText.PlainText(field.Text) : field.Text;
    }

    private static string SpokenText(string transcript, IReadOnlyDictionary<string, string> speakerNames) =>
        SpeakerAtLineStart().Replace(LineTime().Replace(transcript, ""), match =>
            speakerNames.TryGetValue(match.Groups["speaker"].Value, out var name) ? $"{name}:" : match.Value);

    [GeneratedRegex(@"^[ \t]*\[\d{1,2}(?::\d{2}){1,2}(?:\.\d+)?\][ \t]*", RegexOptions.Multiline)]
    private static partial Regex LineTime();

    [GeneratedRegex(@"^(?<speaker>[^:\r\n]{1,80}):", RegexOptions.Multiline)]
    private static partial Regex SpeakerAtLineStart();

    private static string SingleLine(string? value) =>
        string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private enum Tier
    {
        Title,
        Phrase,
        Terms
    }

    private sealed record Candidate(LibrarySearchKind Kind, string Id, DateTimeOffset CreatedAt, Tier Tier, string? AppId, Document? Document);

    private enum FieldFormat
    {
        Plain,
        Markdown,
        Transcript
    }

    private sealed record Field(string Label, string Text, FieldFormat Format = FieldFormat.Plain);

    private sealed record Document(
        LibrarySearchKind Kind,
        string Id,
        DateTimeOffset CreatedAt,
        string Title,
        bool HasTitle,
        IReadOnlyList<Field> Fields,
        int DurationMs = 0,
        string ModelProfile = "")
    {
        public DictationApp? App { get; init; }
        public string? MeetingId { get; init; }
        public IReadOnlyDictionary<string, string> SpeakerNames { get; init; } = new Dictionary<string, string>();
    }
}
