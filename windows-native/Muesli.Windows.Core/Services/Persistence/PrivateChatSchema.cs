using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services.Persistence;

internal static class PrivateChatSchema
{
    private const string MeetingReference = " REFERENCES meetings(id) ON DELETE CASCADE";

    private const string SavedChatObjects = """
        SELECT type, sql FROM main.sqlite_master
        WHERE tbl_name GLOB 'meeting_chat_*' AND name NOT GLOB 'meeting_chat_fts_*' AND sql IS NOT NULL
          AND sql NOT LIKE '%meeting_chat_source_version%'
        ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, rowid
        """;

    public static void Create(SqliteConnection connection)
    {
        Execute(connection, "PRAGMA temp_store=MEMORY; PRAGMA foreign_keys=ON;");
        foreach (var statement in TemporaryStatements(connection)) Execute(connection, statement);
        Execute(connection, """
            CREATE TEMP TABLE private_chat_library (followed INTEGER NOT NULL, indexed INTEGER NOT NULL);
            INSERT INTO private_chat_library VALUES (-1, -1);
            """);
    }

    private static List<string> TemporaryStatements(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = SavedChatObjects;
        using var reader = command.ExecuteReader();
        var statements = new List<string>();
        while (reader.Read()) statements.Add(Temporary(reader.GetString(0), reader.GetString(1)));
        return statements;
    }

    private static string Temporary(string type, string sql) => type switch
    {
        "index" => ReplaceFirst(sql, "INDEX ", "INDEX temp."),
        "trigger" => ReplaceFirst(sql, "CREATE TRIGGER ", "CREATE TEMP TRIGGER "),
        _ when sql.StartsWith("CREATE VIRTUAL TABLE ", StringComparison.Ordinal) => ReplaceFirst(sql, "TABLE ", "TABLE temp."),
        _ => ReplaceFirst(sql, "CREATE TABLE ", "CREATE TEMP TABLE ").Replace(MeetingReference, "")
    };

    private static string ReplaceFirst(string text, string old, string replacement)
    {
        var at = text.IndexOf(old, StringComparison.Ordinal);
        return at < 0 ? text : string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + old.Length));
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
