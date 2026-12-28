using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

public sealed class VoiceProfileMigrationTests
{
    private const string Label = "Speaker 1";
    private const string Name = "Private person";
    private static string Model => NativeDiarizationClient.EmbeddingModelSha256;

    [Fact]
    public void ImportsEnrolledSamplesOnceAndReconstructsOnlyVerifiableLinks()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TestDirectory();
        var path = dir.File("muesli.db");
        var file = dir.File("profiles.bin");
        var bytes = LegacyFile("one", "deleted");
        File.WriteAllBytes(file, bytes);
        File.WriteAllText(dir.File("enabled"), "1");
        File.WriteAllText(dir.File("automatic"), "1");
        using (var database = MuesliDatabase.Open(path))
        {
            AddMeetings(database, "one");
            database.Write(c => PersistenceSchema.Execute(c, """
                INSERT INTO speaker_aliases (meeting_id, speaker_key, alias) VALUES ('one', 'Speaker 1', 'Local alias');
                """));
            var memory = new VoiceMemory(dir.Path, database);
            Assert.Equal([Name], memory.Names());
            Assert.False(File.Exists(file));
            Assert.True(memory.AutoEnabled);
            Assert.Equal(2, Count(database, "speaker_embeddings"));
            Assert.Equal(1, Count(database, "meeting_speakers"));
            Assert.Equal(1, Count(database, "voice_profile_import"));
            Assert.Equal("one", Scalar(database, "SELECT meeting_id FROM meeting_speakers"));
            Assert.Equal("blob", Scalar(database, "SELECT typeof(encrypted_name) FROM speaker_profiles"));
            var encryptedName = (byte[])Scalar(database, "SELECT encrypted_name FROM speaker_profiles");
            Assert.DoesNotContain(Name, Encoding.UTF8.GetString(encryptedName));
            var encrypted = (byte[])Scalar(database, "SELECT encrypted_vector FROM speaker_embeddings LIMIT 1");
            Assert.True(encrypted.Length > 2 * sizeof(float));
        }

        // Simulate a crash after commit and before the original file was retired.
        File.WriteAllBytes(file, bytes);
        using var reopened = MuesliDatabase.OpenExisting(path);
        var restored = new VoiceMemory(dir.Path, reopened);
        Cache(restored, "other");
        Assert.Equal(Name, restored.Automatic("other", "text")[Label]);
        Assert.False(File.Exists(file));
        Assert.Equal(2, Count(reopened, "speaker_embeddings"));
        Cache(restored, "one");
        Assert.False(restored.Remember("one", "text", Label, Name));
        Assert.True(restored.Remember("one", "text", Label, "Correction"));
        Assert.Empty(restored.Automatic("other", "text"));
        Assert.Equal(2, Count(reopened, "speaker_embeddings"));
        Assert.Equal(1, Count(reopened, "meeting_speakers"));
        restored.Forget("Correction");
        Assert.Equal(0, Count(reopened, "meeting_speakers"));
        Assert.Equal(1, Count(reopened, "speaker_aliases"));
        restored.Clear();
        File.WriteAllBytes(file, bytes);
        Assert.Empty(new VoiceMemory(dir.Path, reopened).Names());
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void FailedImportRollsBackAndKeepsTheOriginalFileForRetry()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TestDirectory();
        using var database = MuesliDatabase.OpenInMemory();
        var file = dir.File("profiles.bin");
        var bytes = LegacyFile("one", "two");
        File.WriteAllBytes(file, bytes);
        database.Write(c => PersistenceSchema.Execute(c, """
            CREATE TRIGGER simulate_failure BEFORE INSERT ON speaker_embeddings
            WHEN (SELECT COUNT(*) FROM speaker_embeddings) = 1 BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """));
        var memory = new VoiceMemory(dir.Path, database);
        Assert.Throws<SqliteException>(() => memory.Names());
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(0, Count(database, "voice_profile_import"));
        Assert.Equal(0, Count(database, "speaker_profiles"));
        Assert.Equal(0, Count(database, "speaker_embeddings"));
        database.Write(c => PersistenceSchema.Execute(c, "DROP TRIGGER simulate_failure;"));
        Assert.Equal([Name], memory.Names());
        Assert.Equal(2, Count(database, "speaker_embeddings"));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void UnreadableLegacyFileDoesNotPreventLibraryUseOrGetOverwritten()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TestDirectory();
        using var database = MuesliDatabase.OpenInMemory();
        var memory = new VoiceMemory(dir.Path, database);
        var file = dir.File("profiles.bin");
        var bad = "not a DPAPI file"u8.ToArray();
        File.WriteAllBytes(file, bad);
        Assert.ThrowsAny<CryptographicException>(() => memory.Names());
        AddMeetings(database, "one");
        Assert.Equal(1, Count(database, "meetings"));
        Assert.Equal(bad, File.ReadAllBytes(file));
        memory.Clear();
        Assert.False(File.Exists(file));
        Assert.Empty(memory.Names());
    }

    [Fact]
    public void EnrollmentsAreTraceableAndTheCacheReflectsCorrectionsAndDeletion()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TestDirectory();
        using var db = MuesliDatabase.OpenInMemory();
        var memory = new VoiceMemory(dir.Path, db);
        memory.Enable(true);
        AddMeetings(db, "one", "two");
        Cache(memory, "one");
        Assert.Empty(memory.Suggest("one", "text"));
        Assert.True(memory.Remember("one", "text", Label, Name));
        Assert.Equal(Name, memory.Suggest("one", "text")[Label]);
        Assert.True(memory.Remember("one", "text", Label, "Corrected"));
        Assert.Equal("Corrected", memory.Suggest("one", "text")[Label]);
        Assert.Equal(1, Count(db, "speaker_profiles"));
        Cache(memory, "two");
        Assert.True(memory.Remember("two", "text", Label, "corrected"));
        Assert.Equal(1, Count(db, "speaker_profiles"));
        Assert.Equal(2, Count(db, "meeting_speakers"));
        db.Write(c => PersistenceSchema.Execute(c, "DELETE FROM meetings WHERE id = 'one';"));
        memory.Drop("one");
        Assert.Equal("two", Scalar(db, "SELECT meeting_id FROM meeting_speakers"));
        Assert.Equal(2, Count(db, "speaker_embeddings"));
        memory.Forget("Corrected");
        Assert.Empty(memory.Suggest("two", "text"));
        Assert.Equal(0, Count(db, "speaker_embeddings"));
        Assert.Equal(0, Count(db, "meeting_speakers"));
        Assert.Equal(1, Count(db, "meetings"));
    }

    [Fact]
    public void OldestEnrollmentAndLinkAreEvictedTogetherAndFailedWritesLeaveNoOrphans()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TestDirectory();
        using var db = MuesliDatabase.OpenInMemory();
        var memory = new VoiceMemory(dir.Path, db);
        memory.Enable(true);
        for (var i = 0; i < 9; i++)
        {
            var id = $"m{i}";
            AddMeetings(db, id);
            Cache(memory, id);
            Assert.True(memory.Remember(id, "text", Label, Name));
        }
        Assert.Equal(8, Count(db, "speaker_embeddings"));
        Assert.Equal(8, Count(db, "meeting_speakers"));
        Assert.Equal("m1", Scalar(db, "SELECT min(meeting_id) FROM meeting_speakers"));
        Cache(memory, "missing");
        Assert.Throws<SqliteException>(() => memory.Remember("missing", "text", Label, "Other"));
        Assert.Equal([Name], memory.Names());
        Assert.Equal(8, Count(db, "speaker_embeddings"));
        Assert.Equal(0L, Scalar(db, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
    }

    private static void Cache(VoiceMemory memory, string id) =>
        Assert.True(memory.Cache(id, "text", new() { [Label] = [1f, 0f] }));

    private static void AddMeetings(MuesliDatabase database, params string[] ids) => database.Write(connection =>
    {
        foreach (var id in ids)
        {
            using var insert = Db.Command(connection, """
                INSERT INTO meetings (id, title, created_at_utc, updated_at_utc) VALUES ($id, 'Test', 1, 1);
                """).Bind("$id", id);
            insert.ExecuteNonQuery();
        }
    });

    private static long Count(MuesliDatabase database, string table) =>
        (long)Scalar(database, $"SELECT COUNT(*) FROM {table}");

    private static object Scalar(MuesliDatabase database, string sql) => database.Read(connection =>
    {
        using var command = Db.Command(connection, sql);
        return command.ExecuteScalar()!;
    });

    private static byte[] LegacyFile(params string[] ids)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(ids.Select(id => new
        {
            Name,
            Model,
            Vector = new float[] { 1, 0 },
            Source = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + "/SPEAKER 1")))
        }));
        return ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser);
    }
}
