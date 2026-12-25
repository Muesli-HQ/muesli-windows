using Microsoft.Data.Sqlite;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Services.Chat;

public sealed partial class MeetingChatStore : IDisposable
{
    private const string MeetingIsGone = "meeting_id NOT IN (SELECT id FROM meetings)";

    private static readonly string[] TablesNamingMeetings =
    [
        "meeting_chat_dependencies", "meeting_chat_thread_meetings", "meeting_chat_passages", "meeting_chat_index_state", "meeting_chat_dirty_sources"
    ];

    public static MeetingChatStore OpenPrivate(MuesliDatabase library) => new(MuesliDatabase.OpenPrivateChat(library.DatabasePath));

    public bool IsPrivate => database.IsPrivateChat;

    public void Dispose()
    {
        if (IsPrivate) database.Dispose();
    }

    private T Read<T>(Func<SqliteConnection, T> work) => IsPrivate ? Write(work) : database.Read(work);

    private T Write<T>(Func<SqliteConnection, T> work) => database.Write(connection =>
    {
        if (IsPrivate) FollowLibrary(connection);
        return work(connection);
    });

    private void Write(Action<SqliteConnection> work) => Write<object?>(connection =>
    {
        work(connection);
        return null;
    });

    private static void FollowLibrary(SqliteConnection connection)
    {
        if (!TakeLibraryVersion(connection, "followed")) return;
        var answered = Sql.Rows(connection, "SELECT DISTINCT meeting_id, revision FROM meeting_chat_dependencies",
            reader => new MeetingChatDependency(reader.GetString(0), reader.GetString(1)));
        foreach (var meeting in answered.Where(source => !SourcesMatch(connection, [source])).Select(source => source.MeetingId).Distinct())
        {
            Sql.Execute(connection, MeetingChatSchema.InvalidateGeneratedTitles("$p0"), meeting);
            Sql.Execute(connection, MeetingChatSchema.InvalidateRollingSummaries("$p0"), meeting);
        }
        Sql.Execute(connection, "UPDATE meeting_chat_turns SET state = 'sourceDeleted', body = json_set(body, '$.state', 'sourceDeleted', " +
            "'$.originalAnswer', NULL, '$.editableDraft', NULL, '$.citations', json('[]'), '$.error', NULL) " +
            $"WHERE id IN (SELECT turn_id FROM meeting_chat_dependencies WHERE {MeetingIsGone})");
        foreach (var table in TablesNamingMeetings) Sql.Execute(connection, $"DELETE FROM {table} WHERE {MeetingIsGone}");
    }

    private static void MarkChangedMeetingsForIndexing(SqliteConnection connection)
    {
        if (!TakeLibraryVersion(connection, "indexed")) return;
        var indexed = Sql.Rows(connection, "SELECT meeting_id, revision, folder_id FROM meeting_chat_index_state",
            reader => (Id: reader.GetString(0), State: (reader.GetString(1), reader.Text(2)))).ToDictionary(row => row.Id, row => row.State);
        var after = "";
        while (Snapshots(connection, MeetingChatSelection.All, after) is { Count: > 0 } page)
        {
            after = page[^1].MeetingId;
            foreach (var source in page.Where(source => !indexed.TryGetValue(source.MeetingId, out var state) || state != (source.Revision, source.FolderId)))
                Sql.Execute(connection, "INSERT OR IGNORE INTO meeting_chat_dirty_sources VALUES ($p0)", source.MeetingId);
        }
    }

    private static bool TakeLibraryVersion(SqliteConnection connection, string use)
    {
        var version = SourceVersion(connection);
        if (Sql.Rows(connection, $"SELECT {use} FROM private_chat_library", reader => reader.GetInt64(0))[0] == version) return false;
        Sql.Execute(connection, $"UPDATE private_chat_library SET {use} = $p0", version);
        return true;
    }
}
