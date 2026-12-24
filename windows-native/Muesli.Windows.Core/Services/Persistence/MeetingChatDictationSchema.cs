namespace Muesli.Windows.Services.Persistence;

internal static class MeetingChatDictationSchema
{
    private const string Tables = """
        CREATE TABLE meeting_chat_dictation_dependencies (
            turn_id       TEXT NOT NULL REFERENCES meeting_chat_turns(id) ON DELETE CASCADE,
            dictation_id  TEXT NOT NULL REFERENCES dictations(id) ON DELETE CASCADE,
            revision      TEXT NOT NULL,
            PRIMARY KEY (turn_id, dictation_id)
        ) STRICT;

        CREATE INDEX ix_meeting_chat_dictation_dependencies_source ON meeting_chat_dictation_dependencies (dictation_id);

        """;

    private const string IsUsedInChat =
        "EXISTS (SELECT 1 FROM meeting_chat_dictation_dependencies WHERE dictation_id = OLD.id)";

    private const string InvalidateDerivedText = $"""
        UPDATE meeting_chat_threads SET body = json_set(json_remove(body, '$.generatedTitleTurnId'), '$.title', 'New chat')
                WHERE json_extract(body, '$.titleIsAutomatic') = 1 AND json_extract(body, '$.generatedTitleTurnId') IN
                  (SELECT turn_id FROM meeting_chat_dictation_dependencies WHERE dictation_id = OLD.id);
            UPDATE meeting_chat_threads SET body = json_remove(body, '$.rollingSummary') WHERE EXISTS
                  (SELECT 1 FROM json_each(body, '$.rollingSummary.dependencies')
                   WHERE json_extract(value, '$.isDictation') = 1 AND json_extract(value, '$.meetingId') = OLD.id);
            {MeetingChatSchema.BumpVersion}
        """;

    public const string Sql = $"""
        {Tables}
        CREATE TRIGGER meeting_chat_dictation_edited AFTER UPDATE OF title, text, created_at_utc ON dictations
        WHEN (OLD.title IS NOT NEW.title OR OLD.text IS NOT NEW.text OR OLD.created_at_utc IS NOT NEW.created_at_utc) AND {IsUsedInChat}
        BEGIN
            {InvalidateDerivedText}
        END;

        CREATE TRIGGER meeting_chat_dictation_deleted BEFORE DELETE ON dictations
        WHEN {IsUsedInChat}
        BEGIN
            UPDATE meeting_chat_turns SET state = 'sourceDeleted', body = json_set(body,
                '$.state', 'sourceDeleted', '$.originalAnswer', NULL, '$.editableDraft', NULL, '$.citations', json('[]'), '$.error', NULL)
            WHERE id IN (SELECT turn_id FROM meeting_chat_dictation_dependencies WHERE dictation_id = OLD.id);
            {InvalidateDerivedText}
        END;
        """;
}
