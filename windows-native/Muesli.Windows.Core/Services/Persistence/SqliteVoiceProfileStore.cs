using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services.Persistence;

// The library owns the connection. VoiceMemory serializes access and owns the short-lived
// matching cache. Names and samples are always protected before binding SQLite parameters.
internal sealed class SqliteVoiceProfileStore(MuesliDatabase database, string legacyFile)
{
    private const int SamplesPerProfile = 8;
    private bool _importChecked;

    internal static string SourceKey(string id, string label) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + "/" + label.Trim().ToUpperInvariant())));

    internal string[] Names()
    {
        ImportIfNeeded();
        return database.Read(c => NamesById(c).Values.Order().ToArray());
    }

    internal (string Name, float[] Vector)[] LoadModel(string model)
    {
        ImportIfNeeded();
        return database.Read(connection =>
        {
            using var query = Db.Command(connection, """
                SELECT p.id, p.encrypted_name, e.encrypted_vector FROM speaker_embeddings e
                JOIN speaker_profiles p ON p.id = e.profile_id
                WHERE e.model_hash = $model ORDER BY e.profile_id, e.id;
                """).Bind("$model", model);
            using var rows = query.ExecuteReader();
            var result = new List<(string, float[])>();
            long? previous = null;
            var name = "";
            while (rows.Read())
            {
                var id = rows.GetInt64(0);
                if (id != previous) name = ReadName(rows.GetFieldValue<byte[]>(1));
                previous = id;
                var bytes = Unprotect(rows.GetFieldValue<byte[]>(2));
                try
                {
                    if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0) throw new InvalidDataException();
                    result.Add((name, MemoryMarshal.Cast<byte, float>(bytes).ToArray()));
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            return result.ToArray();
        });
    }

    internal bool Remember(string meetingId, string label, string name, string model, float[] vector)
    {
        ImportIfNeeded();
        var source = SourceKey(meetingId, label);
        return database.Write(connection =>
        {
            var names = NamesById(connection);
            using var previous = Db.Command(connection, """
                SELECT profile_id FROM speaker_embeddings WHERE source_hash = $source AND model_hash = $model;
                """).Bind("$source", source).Bind("$model", model);
            if (previous.ExecuteScalar() is long id &&
                StringComparer.OrdinalIgnoreCase.Equals(names[id], name)) return false;

            // A correction replaces the old enrollment and its meeting link atomically.
            using var remove = Db.Command(connection, "DELETE FROM speaker_embeddings WHERE source_hash = $source;")
                .Bind("$source", source);
            remove.ExecuteNonQuery();
            var profile = GetOrCreate(connection, names, name);
            using var obsolete = Db.Command(connection, """
                DELETE FROM speaker_embeddings WHERE profile_id = $profile AND model_hash <> $model;
                """).Bind("$profile", profile).Bind("$model", model);
            obsolete.ExecuteNonQuery();
            Insert(connection, profile, model, vector, source, (meetingId, label.Trim()));
            PersistenceSchema.Execute(connection, """
                DELETE FROM speaker_profiles WHERE NOT EXISTS
                  (SELECT 1 FROM speaker_embeddings WHERE profile_id = speaker_profiles.id);
                """);
            return true;
        });
    }

    internal void Forget(string name)
    {
        ImportIfNeeded();
        database.Write(connection =>
        {
            foreach (var (id, stored) in NamesById(connection))
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(stored, name)) continue;
                using var delete = Db.Command(connection, "DELETE FROM speaker_profiles WHERE id = $id;").Bind("$id", id);
                delete.ExecuteNonQuery();
            }
        });
    }

    internal void Clear()
    {
        // Explicit deletion also works when a legacy file cannot be decrypted.
        if (File.Exists(legacyFile)) File.Delete(legacyFile);
        database.Write(c => PersistenceSchema.Execute(c, "DELETE FROM speaker_profiles;"));
        _importChecked = true;
    }

    private static Dictionary<long, string> NamesById(SqliteConnection connection)
    {
        using var query = Db.Command(connection, "SELECT id, encrypted_name FROM speaker_profiles;");
        using var rows = query.ExecuteReader();
        var names = new Dictionary<long, string>();
        while (rows.Read()) names.Add(rows.GetInt64(0), ReadName(rows.GetFieldValue<byte[]>(1)));
        return names;
    }

    private static long GetOrCreate(SqliteConnection connection, Dictionary<long, string> names, string name)
    {
        foreach (var pair in names)
            if (StringComparer.OrdinalIgnoreCase.Equals(pair.Value, name)) return pair.Key;
        using var insert = Db.Command(connection, """
            INSERT INTO speaker_profiles (encrypted_name) VALUES ($name) RETURNING id;
            """);
        insert.Parameters.AddWithValue("$name", Protect(Encoding.UTF8.GetBytes(name)));
        var id = (long)insert.ExecuteScalar()!;
        names.Add(id, name);
        return id;
    }

    private static void Insert(SqliteConnection connection, long profile, string model, float[] vector,
        string? source, (string Id, string Label)? meeting)
    {
        using var insert = Db.Command(connection, """
            INSERT INTO speaker_embeddings (profile_id, model_hash, encrypted_vector, source_hash)
            VALUES ($profile, $model, $vector, $source) RETURNING id;
            """).Bind("$profile", profile).Bind("$model", model).Bind("$source", source);
        insert.Parameters.AddWithValue("$vector", Protect(MemoryMarshal.AsBytes(vector.AsSpan()).ToArray()));
        var embedding = (long)insert.ExecuteScalar()!;
        if (meeting is { } link)
        {
            using var bind = Db.Command(connection, """
                INSERT INTO meeting_speakers (meeting_id, speaker_key, embedding_id)
                VALUES ($meeting, $label, $embedding);
                """).Bind("$meeting", link.Id).Bind("$label", link.Label).Bind("$embedding", embedding);
            bind.ExecuteNonQuery();
        }
        using var prune = Db.Command(connection, """
            DELETE FROM speaker_embeddings WHERE id IN (
                SELECT id FROM speaker_embeddings WHERE profile_id = $profile ORDER BY id DESC LIMIT -1 OFFSET $limit
            );
            """).Bind("$profile", profile).Bind("$limit", SamplesPerProfile);
        prune.ExecuteNonQuery();
    }

    private static byte[] Protect(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        try { return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Unprotect(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
    }

    private static string ReadName(byte[] cipher)
    {
        var bytes = Unprotect(cipher);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed record LegacySample(string Name, string Model, float[] Vector, string? Source = null);

    // Only the WinUI profile owner imports. The CLI and schema upgrader never open
    // user-protected files. A retry after a crash between commit and deletion is safe.
    internal void ImportIfNeeded()
    {
        if (_importChecked) return;
        if (File.Exists(legacyFile))
        {
            var cipher = File.ReadAllBytes(legacyFile);
            var fingerprint = Convert.ToHexString(SHA256.HashData(cipher));
            database.Write(connection =>
            {
                using var existing = Db.Command(connection, "SELECT file_hash FROM voice_profile_import WHERE id = 1;");
                if (existing.ExecuteScalar() is string committed)
                {
                    if (committed != fingerprint) throw new InvalidDataException("Unexpected legacy voice file.");
                    return;
                }

                var bytes = Unprotect(cipher);
                try
                {
                    var samples = JsonSerializer.Deserialize<List<LegacySample>>(bytes) ?? throw new InvalidDataException();
                    var names = NamesById(connection);
                    var links = LegacyLinks(connection, samples);
                    foreach (var sample in samples)
                    {
                        if (string.IsNullOrWhiteSpace(sample.Name) || string.IsNullOrWhiteSpace(sample.Model) ||
                            sample.Vector is not { Length: > 0 } || VoiceMemory.Unit(sample.Vector) is null)
                            throw new InvalidDataException("Invalid legacy voice sample.");
                        var profile = GetOrCreate(connection, names, sample.Name);
                        Insert(connection, profile, sample.Model, sample.Vector, sample.Source,
                            sample.Source != null && links.TryGetValue(sample.Source, out var link) ? link : null);
                    }
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }

                using var mark = Db.Command(connection, "INSERT INTO voice_profile_import VALUES (1, $hash);")
                    .Bind("$hash", fingerprint);
                mark.ExecuteNonQuery();
            });
            // Never remove a different file if the original has been replaced.
            if (File.Exists(legacyFile) && !cipher.AsSpan().SequenceEqual(File.ReadAllBytes(legacyFile)))
                throw new IOException("Legacy voice file changed during import.");
            File.Delete(legacyFile);
        }
        _importChecked = true;
    }

    private static Dictionary<string, (string Id, string Label)> LegacyLinks(
        SqliteConnection connection, List<LegacySample> samples)
    {
        var sources = samples.Select(s => s.Source).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var links = new Dictionary<string, (string, string)>();
        using var query = Db.Command(connection, "SELECT meeting_id, speaker_key FROM speaker_aliases;");
        using var rows = query.ExecuteReader();
        while (sources.Count > 0 && rows.Read())
        {
            var id = rows.GetString(0);
            var label = rows.GetString(1);
            var key = SourceKey(id, label);
            if (sources.Remove(key)) links.Add(key, (id, label));
        }
        return links;
    }
}
