using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services.Persistence;

public sealed class SqliteChatRepository : IChatRepository
{
    private const string SessionColumns = "id, title, title_is_manual, anchor_meeting_id, created_at_utc, updated_at_utc";

    private const string TurnColumns =
        "id, session_id, ordinal, state, question, answer, answer_status, citations_json, provider, model, " +
        "error_code, created_at_utc, updated_at_utc";

    private readonly MuesliDatabase _database;

    public SqliteChatRepository(MuesliDatabase database) => _database = database;

    public ChatSessionRecord? FindSession(string id) =>
        _database.Read(connection => ReadSession(connection, id));

    public IReadOnlyList<ChatSessionRecord> ListSessionsForMeeting(string meetingId, int limit = 50) =>
        _database.Read(connection =>
        {
            var ids = new List<string>();
            using (var command = Db.Command(
                       connection,
                       """
                       SELECT s.id FROM chat_sessions s
                       JOIN chat_session_meetings m ON m.session_id = s.id
                       WHERE m.meeting_id = $meetingId
                       ORDER BY s.updated_at_utc DESC, s.id
                       LIMIT $limit;
                       """)
                       .Bind("$meetingId", meetingId)
                       .Bind("$limit", Math.Clamp(limit, 1, 500)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    ids.Add(reader.GetString(0));
                }
            }

            return (IReadOnlyList<ChatSessionRecord>)ids
                .Select(id => ReadSession(connection, id))
                .OfType<ChatSessionRecord>()
                .ToList();
        });

    public IReadOnlyList<ChatSessionRecord> ListSessions(int limit = 200) =>
        _database.Read(connection =>
        {
            var ids = new List<string>();
            using (var command = Db.Command(
                       connection,
                       "SELECT id FROM chat_sessions ORDER BY updated_at_utc DESC, id LIMIT $limit;")
                       .Bind("$limit", Math.Clamp(limit, 1, 1000)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    ids.Add(reader.GetString(0));
                }
            }

            return (IReadOnlyList<ChatSessionRecord>)ids
                .Select(id => ReadSession(connection, id))
                .OfType<ChatSessionRecord>()
                .ToList();
        });

    public bool SetSessionMeetings(string sessionId, IReadOnlyList<string> meetingIds) =>
        _database.Write(connection =>
        {
            var meetings = meetingIds.Distinct(StringComparer.Ordinal).ToList();
            var session = ReadSession(connection, sessionId);
            if (session is null || meetings.Any(meetingId => !MeetingExists(connection, meetingId)))
            {
                return false;
            }

            if (session.MeetingIds.SequenceEqual(meetings, StringComparer.Ordinal))
            {
                return true;
            }

            Db.Command(connection, "DELETE FROM chat_session_meetings WHERE session_id = $sessionId;")
                .Bind("$sessionId", sessionId)
                .Execute();
            foreach (var meetingId in meetings)
            {
                Db.Command(
                        connection,
                        "INSERT INTO chat_session_meetings (session_id, meeting_id) VALUES ($sessionId, $meetingId);")
                    .Bind("$sessionId", sessionId)
                    .Bind("$meetingId", meetingId)
                    .Execute();
            }

            return true;
        });

    public ChatSessionRecord? CreateSession(string title, string? anchorMeetingId, IReadOnlyList<string> meetingIds) =>
        _database.Write(connection =>
        {
            var meetings = meetingIds.Distinct(StringComparer.Ordinal).ToList();
            if (meetings.Any(meetingId => !MeetingExists(connection, meetingId)) ||
                (anchorMeetingId is not null && !MeetingExists(connection, anchorMeetingId)))
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid().ToString("N");
            Db.Command(
                    connection,
                    """
                    INSERT INTO chat_sessions (id, title, title_is_manual, anchor_meeting_id, created_at_utc, updated_at_utc)
                    VALUES ($id, $title, 0, $anchor, $now, $now);
                    """)
                .Bind("$id", id)
                .Bind("$title", title ?? "")
                .Bind("$anchor", anchorMeetingId)
                .Bind("$now", now)
                .Execute();
            foreach (var meetingId in meetings)
            {
                Db.Command(
                        connection,
                        "INSERT INTO chat_session_meetings (session_id, meeting_id) VALUES ($sessionId, $meetingId);")
                    .Bind("$sessionId", id)
                    .Bind("$meetingId", meetingId)
                    .Execute();
            }

            return ReadSession(connection, id);
        });

    public bool RenameSession(string id, string title) =>
        _database.Write(connection =>
            Db.Command(
                    connection,
                    "UPDATE chat_sessions SET title = $title, title_is_manual = 1, updated_at_utc = $now WHERE id = $id;")
                .Bind("$title", title ?? "")
                .Bind("$now", DateTimeOffset.UtcNow)
                .Bind("$id", id)
                .Execute() > 0);

    public bool DeleteSession(string id) =>
        _database.Write(connection =>
            Db.Command(connection, "DELETE FROM chat_sessions WHERE id = $id;").Bind("$id", id).Execute() > 0);

    public IReadOnlyList<ChatTurnRecord> ListTurns(string sessionId) =>
        _database.Read(connection =>
        {
            using var command = Db.Command(
                    connection,
                    $"SELECT {TurnColumns} FROM chat_turns WHERE session_id = $sessionId ORDER BY ordinal;")
                .Bind("$sessionId", sessionId);
            using var reader = command.ExecuteReader();
            var turns = new List<ChatTurnRecord>();
            while (reader.Read())
            {
                turns.Add(MapTurn(reader));
            }

            return (IReadOnlyList<ChatTurnRecord>)turns;
        });

    public ChatTurnRecord? BeginTurn(string sessionId, string question, string provider, string model) =>
        _database.Write(connection =>
        {
            if (ReadSession(connection, sessionId) is null)
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid().ToString("N");
            var ordinal = Db.Command(
                    connection,
                    "SELECT coalesce(max(ordinal), 0) + 1 FROM chat_turns WHERE session_id = $sessionId;")
                .Bind("$sessionId", sessionId)
                .ScalarInt32();
            Db.Command(
                    connection,
                    """
                    INSERT INTO chat_turns (id, session_id, ordinal, state, question, provider, model, created_at_utc, updated_at_utc)
                    VALUES ($id, $sessionId, $ordinal, 'pending', $question, $provider, $model, $now, $now);
                    """)
                .Bind("$id", id)
                .Bind("$sessionId", sessionId)
                .Bind("$ordinal", ordinal)
                .Bind("$question", question ?? "")
                .Bind("$provider", provider ?? "")
                .Bind("$model", model ?? "")
                .Bind("$now", now)
                .Execute();
            Touch(connection, sessionId, now);
            return ReadTurn(connection, id);
        });

    public ChatTurnRecord? RestartTurn(string turnId, string provider, string model) =>
        _database.Write(connection =>
        {
            var now = DateTimeOffset.UtcNow;
            var updated = Db.Command(
                    connection,
                    """
                    UPDATE chat_turns
                    SET state = 'pending', answer = '', answer_status = '', citations_json = '', error_code = '',
                        provider = $provider, model = $model, updated_at_utc = $now
                    WHERE id = $id AND state IN ('failed', 'stopped', 'pending');
                    """)
                .Bind("$provider", provider ?? "")
                .Bind("$model", model ?? "")
                .Bind("$now", now)
                .Bind("$id", turnId)
                .Execute();
            if (updated == 0)
            {
                return null;
            }

            Db.Command(connection, "DELETE FROM chat_turn_sources WHERE turn_id = $id;").Bind("$id", turnId).Execute();
            return ReadTurn(connection, turnId);
        });

    public bool CompleteTurn(
        string turnId,
        string answer,
        string answerStatus,
        string citationsJson,
        IReadOnlyList<ChatTurnSource> sources) =>
        _database.Write(connection =>
        {
            var turn = ReadTurn(connection, turnId);
            if (turn is null || turn.State != ChatTurnState.Pending ||
                sources.Any(source => !MeetingExists(connection, source.MeetingId)))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            Db.Command(
                    connection,
                    """
                    UPDATE chat_turns
                    SET state = 'completed', answer = $answer, answer_status = $status,
                        citations_json = $citations, error_code = '', updated_at_utc = $now
                    WHERE id = $id;
                    """)
                .Bind("$answer", answer ?? "")
                .Bind("$status", answerStatus ?? "")
                .Bind("$citations", citationsJson ?? "")
                .Bind("$now", now)
                .Bind("$id", turnId)
                .Execute();
            Db.Command(connection, "DELETE FROM chat_turn_sources WHERE turn_id = $id;").Bind("$id", turnId).Execute();
            foreach (var source in sources.DistinctBy(source => source.MeetingId, StringComparer.Ordinal))
            {
                Db.Command(
                        connection,
                        "INSERT INTO chat_turn_sources (turn_id, meeting_id, revision) VALUES ($turnId, $meetingId, $revision);")
                    .Bind("$turnId", turnId)
                    .Bind("$meetingId", source.MeetingId)
                    .Bind("$revision", source.Revision)
                    .Execute();
            }

            Touch(connection, turn.SessionId, now);
            return true;
        });

    public bool EndTurn(string turnId, ChatTurnState state, string errorCode)
    {
        if (state is not (ChatTurnState.Failed or ChatTurnState.Stopped))
        {
            throw new ArgumentOutOfRangeException(nameof(state), "A pending turn ends as failed or stopped.");
        }

        return _database.Write(connection =>
            Db.Command(
                    connection,
                    """
                    UPDATE chat_turns SET state = $state, error_code = $error, updated_at_utc = $now
                    WHERE id = $id AND state = 'pending';
                    """)
                .Bind("$state", ToStorage(state))
                .Bind("$error", errorCode ?? "")
                .Bind("$now", DateTimeOffset.UtcNow)
                .Bind("$id", turnId)
                .Execute() > 0);
    }

    public int StopAbandonedTurns(string sessionId, string? exceptTurnId = null) =>
        _database.Write(connection =>
            Db.Command(
                    connection,
                    """
                    UPDATE chat_turns SET state = 'stopped', error_code = 'interrupted', updated_at_utc = $now
                    WHERE session_id = $sessionId AND state = 'pending' AND id <> $except;
                    """)
                .Bind("$now", DateTimeOffset.UtcNow)
                .Bind("$sessionId", sessionId)
                .Bind("$except", exceptTurnId ?? "")
                .Execute());

    /// <summary>
    /// Removes what chat derived from a meeting that is about to be deleted. Called by the meeting
    /// repository inside the deleting transaction, before the row goes, so that no committed state
    /// has the meeting gone and an answer quoting it still present.
    /// <para>
    /// A chat that could read only this meeting is deleted. In a chat that can also read others,
    /// every answer written from this meeting loses its text and citations, and so does every later
    /// answer in that chat, because each was written with the earlier ones as context. The questions
    /// stay.
    /// </para>
    /// </summary>
    internal static void RemoveDerivedFromMeeting(SqliteConnection connection, string meetingId)
    {
        Db.Command(
                connection,
                """
                DELETE FROM chat_sessions
                WHERE id IN (SELECT session_id FROM chat_session_meetings WHERE meeting_id = $meetingId)
                  AND NOT EXISTS (
                      SELECT 1 FROM chat_session_meetings other
                      WHERE other.session_id = chat_sessions.id AND other.meeting_id <> $meetingId);
                """)
            .Bind("$meetingId", meetingId)
            .Execute();

        Db.Command(
                connection,
                """
                UPDATE chat_turns
                SET state = 'source_deleted', answer = '', answer_status = '', citations_json = '',
                    error_code = '', updated_at_utc = $now
                WHERE state IN ('completed', 'pending')
                  AND EXISTS (
                      SELECT 1 FROM chat_turns first
                      JOIN chat_turn_sources source ON source.turn_id = first.id
                      WHERE source.meeting_id = $meetingId
                        AND first.session_id = chat_turns.session_id
                        AND first.ordinal <= chat_turns.ordinal);
                """)
            .Bind("$now", DateTimeOffset.UtcNow)
            .Bind("$meetingId", meetingId)
            .Execute();
    }

    /// <summary>Every chat is about meetings, so clearing the meetings clears the chats.</summary>
    internal static void RemoveAll(SqliteConnection connection) =>
        Db.Command(connection, "DELETE FROM chat_sessions;").Execute();

    private static bool MeetingExists(SqliteConnection connection, string meetingId) =>
        Db.Command(connection, "SELECT count(*) FROM meetings WHERE id = $id;").Bind("$id", meetingId).ScalarInt32() > 0;

    private static void Touch(SqliteConnection connection, string sessionId, DateTimeOffset now) =>
        Db.Command(connection, "UPDATE chat_sessions SET updated_at_utc = $now WHERE id = $id;")
            .Bind("$now", now)
            .Bind("$id", sessionId)
            .Execute();

    private static ChatSessionRecord? ReadSession(SqliteConnection connection, string id)
    {
        ChatSessionRecord? session;
        using (var command = Db.Command(connection, $"SELECT {SessionColumns} FROM chat_sessions WHERE id = $id;")
                   .Bind("$id", id))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
            {
                return null;
            }

            session = new ChatSessionRecord
            {
                Id = reader.GetString(0),
                Title = reader.TextOrEmpty(1),
                TitleIsManual = reader.Flag(2),
                AnchorMeetingId = reader.Text(3),
                CreatedAtUtc = reader.Instant(4),
                UpdatedAtUtc = reader.Instant(5)
            };
        }

        var meetings = new List<string>();
        using (var command = Db.Command(
                       connection,
                       "SELECT meeting_id FROM chat_session_meetings WHERE session_id = $id ORDER BY meeting_id;")
                   .Bind("$id", id))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                meetings.Add(reader.GetString(0));
            }
        }

        return session with { MeetingIds = meetings };
    }

    private static ChatTurnRecord? ReadTurn(SqliteConnection connection, string id)
    {
        using var command = Db.Command(connection, $"SELECT {TurnColumns} FROM chat_turns WHERE id = $id;")
            .Bind("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? MapTurn(reader) : null;
    }

    private static ChatTurnRecord MapTurn(SqliteDataReader reader) =>
        new()
        {
            Id = reader.GetString(0),
            SessionId = reader.GetString(1),
            Ordinal = reader.Int32(2),
            State = FromStorage(reader.GetString(3)),
            Question = reader.TextOrEmpty(4),
            Answer = reader.TextOrEmpty(5),
            AnswerStatus = reader.TextOrEmpty(6),
            CitationsJson = reader.TextOrEmpty(7),
            Provider = reader.TextOrEmpty(8),
            Model = reader.TextOrEmpty(9),
            ErrorCode = reader.TextOrEmpty(10),
            CreatedAtUtc = reader.Instant(11),
            UpdatedAtUtc = reader.Instant(12)
        };

    private static string ToStorage(ChatTurnState state) => state switch
    {
        ChatTurnState.Pending => "pending",
        ChatTurnState.Completed => "completed",
        ChatTurnState.Failed => "failed",
        ChatTurnState.Stopped => "stopped",
        ChatTurnState.SourceDeleted => "source_deleted",
        _ => throw new PersistenceException($"Unknown chat turn state '{state}'.")
    };

    private static ChatTurnState FromStorage(string value) => value switch
    {
        "pending" => ChatTurnState.Pending,
        "completed" => ChatTurnState.Completed,
        "failed" => ChatTurnState.Failed,
        "stopped" => ChatTurnState.Stopped,
        "source_deleted" => ChatTurnState.SourceDeleted,
        _ => throw new PersistenceException($"Unknown chat turn state '{value}'.")
    };
}
