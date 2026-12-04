namespace Muesli.Windows.Services.Persistence;

public enum ChatTurnState
{
    /// <summary>The question is saved and an answer is being written, or the app closed before one arrived.</summary>
    Pending,
    Completed,
    Failed,
    Stopped,

    /// <summary>A meeting the answer was written from has been deleted; the answer went with it.</summary>
    SourceDeleted
}

/// <summary>A conversation. It is its own record because one meeting can have several chats.</summary>
public sealed record ChatSessionRecord
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";

    /// <summary>True once the user renames the chat, so no later automatic title replaces it.</summary>
    public bool TitleIsManual { get; init; }

    /// <summary>The meeting the chat was started from, if it still exists.</summary>
    public string? AnchorMeetingId { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }

    /// <summary>The meetings this chat may read.</summary>
    public IReadOnlyList<string> MeetingIds { get; init; } = [];
}

/// <summary>One question and its answer.</summary>
public sealed record ChatTurnRecord
{
    public string Id { get; init; } = "";
    public string SessionId { get; init; } = "";
    public int Ordinal { get; init; }
    public ChatTurnState State { get; init; } = ChatTurnState.Pending;
    public string Question { get; init; } = "";

    /// <summary>The answer as Markdown, with <c>[[S1]]</c>-style citation markers left in place.</summary>
    public string Answer { get; init; } = "";

    /// <summary>What kind of answer the model gave: answered, conversation or insufficient_evidence.</summary>
    public string AnswerStatus { get; init; } = "";

    /// <summary>The cited passages, serialized by the chat layer. Empty when there are none.</summary>
    public string CitationsJson { get; init; } = "";

    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";

    /// <summary>A short machine reason for a failed turn. Never provider output or user text.</summary>
    public string ErrorCode { get; init; } = "";

    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>A meeting whose text was shown to the model for a turn, and the revision that was shown.</summary>
public sealed record ChatTurnSource(string MeetingId, string Revision);

/// <summary>
/// Chat sessions and turns. Local only. Answers are derived from meetings, so the meeting
/// repository removes them in the same transaction that deletes a meeting.
/// </summary>
public interface IChatRepository
{
    ChatSessionRecord? FindSession(string id);

    /// <summary>Every chat, most recently used first.</summary>
    IReadOnlyList<ChatSessionRecord> ListSessions(int limit = 200);

    /// <summary>
    /// Replaces the meetings a chat may read. Returns false, and changes nothing, when the chat or
    /// any of the meetings does not exist. Saved turns and their sources are not touched.
    /// </summary>
    bool SetSessionMeetings(string sessionId, IReadOnlyList<string> meetingIds);

    /// <summary>Chats that may read this meeting, most recently used first.</summary>
    IReadOnlyList<ChatSessionRecord> ListSessionsForMeeting(string meetingId, int limit = 50);

    /// <summary>
    /// Creates a chat that may read the given meetings. Returns null, and writes nothing, when any
    /// of them no longer exists.
    /// </summary>
    ChatSessionRecord? CreateSession(string title, string? anchorMeetingId, IReadOnlyList<string> meetingIds);

    bool RenameSession(string id, string title);

    bool DeleteSession(string id);

    IReadOnlyList<ChatTurnRecord> ListTurns(string sessionId);

    /// <summary>
    /// Appends a pending turn holding the question. Returns null when the chat no longer exists,
    /// which is what happens when its meeting was deleted while the user was typing.
    /// </summary>
    ChatTurnRecord? BeginTurn(string sessionId, string question, string provider, string model);

    /// <summary>
    /// Puts an existing turn back to pending for a retry, clearing its previous answer or error.
    /// Returns null when the turn is gone or is the answer to a deleted source.
    /// </summary>
    ChatTurnRecord? RestartTurn(string turnId, string provider, string model);

    /// <summary>
    /// Stores the answer on a turn that is still pending. Returns false, and stores nothing, when
    /// the turn was stopped, removed, or one of its source meetings no longer exists. That check is
    /// what keeps a reply that arrives late from bringing deleted meeting text back.
    /// </summary>
    bool CompleteTurn(
        string turnId,
        string answer,
        string answerStatus,
        string citationsJson,
        IReadOnlyList<ChatTurnSource> sources);

    /// <summary>Ends a pending turn as failed or stopped. Returns false when it was no longer pending.</summary>
    bool EndTurn(string turnId, ChatTurnState state, string errorCode);

    /// <summary>
    /// Marks turns left pending by an earlier run of the app as stopped, so they offer Retry instead
    /// of looking as if an answer is still on its way.
    /// </summary>
    int StopAbandonedTurns(string sessionId, string? exceptTurnId = null);
}
