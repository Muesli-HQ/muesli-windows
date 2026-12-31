using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

/// <summary>
/// What someone who downloads Muesli gets: a new library, or one written by an earlier release. Chat must
/// start on both without an error, and a schema version that has shipped must never change.
/// </summary>
public sealed class ReleasedLibraryTests
{
    private sealed class Replies(string reply) : IMeetingTextGenerator
    {
        public string Provider => "openai";
        public string Model => "test-model";
        public Task<string?> GenerateTitleAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) => Task.FromResult<string?>("Launch");
        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) => Task.FromResult(reply);
    }

    [Fact]
    public async Task ChatStartsOnANewLibraryAndAgainAfterARestart()
    {
        using var directory = new TestDirectory();
        var startup = LibraryDatabaseStartup.Prepare(directory.Path);
        Assert.True(startup.IsReady, startup.Message);
        Assert.True(startup.CreatedDatabase);

        for (var launch = 1; launch <= 2; launch++)
        {
            Assert.True(LibraryDatabaseStartup.Prepare(directory.Path).IsReady);
            using var store = MuesliPersistenceStore.Open(startup.DatabasePath);
            var coordinator = Coordinator(store, """{"status":"insufficient_evidence","markdown":"Not found."}""");
            await coordinator.WaitForIdleAsync();
            Assert.Null(coordinator.ErrorMessage);
            Assert.Equal(launch - 1, coordinator.Sessions.Count);

            if (launch > 1) continue;
            await coordinator.SendAsync("When is launch?");
            await coordinator.WaitForIdleAsync();
            Assert.Null(coordinator.ErrorMessage);
            Assert.Equal(MeetingChatTurnState.Completed, Assert.Single(coordinator.Turns).State);
        }
    }

    // 1 is what v0.1.0 and v0.1.1 wrote, 3 is v0.2.0. 2 never shipped on its own, but is a step every upgrade passes through.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AnUpgradedLibraryKeepsItsHistoryAndChatCanUseIt(int releasedVersion)
    {
        using var directory = new TestDirectory();
        var path = PersistencePaths.DatabasePathFor(directory.Path);
        using (var connection = OpenAt(path, releasedVersion))
        {
            PersistenceSchema.Execute(connection, """
                INSERT INTO dictations (id, created_at_utc, updated_at_utc, text) VALUES ('d1', 1, 1, 'Written before the upgrade');
                INSERT INTO meetings (id, title, created_at_utc, updated_at_utc) VALUES ('6f1c1d1e-0000-4000-8000-000000000001', 'Launch', 1, 1);
                INSERT INTO meeting_transcripts (meeting_id, kind, content, created_at_utc, updated_at_utc)
                VALUES ('6f1c1d1e-0000-4000-8000-000000000001', 'raw', 'Launch Friday', 1, 1);
                """);
        }

        var startup = LibraryDatabaseStartup.Prepare(directory.Path);
        Assert.True(startup.IsReady, startup.Message);
        Assert.False(startup.CreatedDatabase);

        using var store = MuesliPersistenceStore.Open(path);
        Assert.Equal(PersistenceSchema.CurrentVersion, store.SchemaVersion);
        Assert.Equal("Written before the upgrade", store.Dictations.Find("d1")!.Text);

        var coordinator = Coordinator(store, """{"status":"answered","markdown":"Friday [[S1]]"}""");
        await coordinator.WaitForIdleAsync();
        Assert.Null(coordinator.ErrorMessage);
        coordinator.PrepareContextualDraft(new MeetingChatScope(MeetingChatSelection.Meetings(["6f1c1d1e-0000-4000-8000-000000000001"])));
        await coordinator.SendAsync("When is launch?");
        await coordinator.WaitForIdleAsync();
        Assert.Null(coordinator.ErrorMessage);
        Assert.Equal(MeetingChatTurnState.Completed, Assert.Single(coordinator.Turns).State);
    }

    /// <summary>
    /// A library records only the number of the last step it ran, so a changed step never reaches a library
    /// that already ran the old one: its tables stay missing and Chat fails on every launch. If this fails,
    /// undo the change and append a new migration. Add a line when a release ships a new version.
    /// </summary>
    [Theory]
    [InlineData(1, "C4FC77741FCC54F6")] // v0.1.0
    [InlineData(2, "42D318A0BDD096B8")] // v0.2.0, as a step
    [InlineData(3, "9506778B282FF9E6")] // v0.2.0
    public void AReleasedSchemaVersionNeverChanges(int version, string fingerprint)
    {
        using var directory = new TestDirectory();
        using var connection = OpenAt(directory.File("muesli.db"), version);
        using var command = connection.CreateCommand();
        // SQLite writes the full-text index's own tables, so their definitions are not Muesli's to pin.
        command.CommandText = """
            SELECT type || ' ' || name || ' ' || sql FROM sqlite_master
            WHERE sql IS NOT NULL AND NOT (type = 'table' AND (
                name GLOB '*_data' OR name GLOB '*_idx' OR name GLOB '*_content' OR name GLOB '*_docsize' OR name GLOB '*_config'))
            ORDER BY type, name;
            """;
        var definitions = new StringBuilder();
        using (var reader = command.ExecuteReader())
        {
            // Line endings follow the checkout.
            while (reader.Read()) definitions.Append(Regex.Replace(reader.GetString(0), @"\s+", " ")).Append('\n');
        }

        Assert.Equal(fingerprint, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definitions.ToString())))[..16]);
    }

    private static MeetingChatCoordinator Coordinator(MuesliPersistenceStore store, string reply) =>
        new(new MeetingChatStore(store.Database), () => new Replies(reply));

    private static SqliteConnection OpenAt(string path, int version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        SchemaMigrator.Migrate(connection, [.. PersistenceSchema.Migrations.Where(migration => migration.Version <= version)]);
        return connection;
    }
}
