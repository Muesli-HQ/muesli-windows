using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Muesli.Windows.Cli;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

public sealed class MuesliCliTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 3, 14, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SpecListsEveryCommandAndNeedsNoLibrary()
    {
        using var profile = new TestDirectory();

        var result = Run(profile, "spec");

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Json.GetProperty("ok").GetBoolean());
        Assert.Equal("muesli-cli spec", result.Json.GetProperty("command").GetString());
        Assert.Equal(
            ["spec", "info", "meetings list", "meetings get", "dictations list", "dictations get"],
            result.Data.GetProperty("commands").EnumerateArray().Select(command => command.GetProperty("name").GetString()));
        Assert.False(Directory.Exists(Path.Combine(profile.Path, "data")));
    }

    [Fact]
    public void NoArgumentsPrintsTheSpec()
    {
        using var profile = new TestDirectory();

        var result = Run(profile);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("muesli-cli", result.Json.GetProperty("command").GetString());
        Assert.True(result.Data.TryGetProperty("commands", out _));
    }

    [Fact]
    public void InfoReportsTheResolvedLibraryWithoutCreatingIt()
    {
        using var profile = new TestDirectory();

        var result = Run(profile, "info");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(profile.Path, result.Data.GetProperty("supportDirectory").GetString());
        Assert.Equal(DatabasePath(profile), result.Data.GetProperty("databasePath").GetString());
        Assert.False(result.Data.GetProperty("databaseExists").GetBoolean());
        Assert.Equal("windows", result.Data.GetProperty("platform").GetString());
        Assert.Equal(DatabasePath(profile), result.Meta.GetProperty("dbPath").GetString());
        Assert.Equal(1, result.Meta.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("2026-12-02T12:00:00Z", result.Meta.GetProperty("generatedAt").GetString());
        Assert.False(Directory.Exists(Path.Combine(profile.Path, "data")));
    }

    [Fact]
    public void LibraryIsChosenByOptionThenVariableThenDefault()
    {
        using var profile = new TestDirectory();
        using var other = new TestDirectory();
        var variables = new Dictionary<string, string>
        {
            ["MUESLI_DB_PATH"] = Path.Combine(other.Path, "env", "data", "muesli.db"),
            ["MUESLI_SUPPORT_DIR"] = Path.Combine(other.Path, "env-support")
        };

        // The default profile, when nothing else names one.
        Assert.Equal(profile.Path, Run(profile, "info").Data.GetProperty("supportDirectory").GetString());

        // The database variable wins over the support variable, which still names the root.
        var fromVariables = Run(profile, variables, "info").Data;
        Assert.Equal(variables["MUESLI_DB_PATH"], fromVariables.GetProperty("databasePath").GetString());
        Assert.Equal(variables["MUESLI_SUPPORT_DIR"], fromVariables.GetProperty("supportDirectory").GetString());

        // An option wins over both variables.
        var explicitRoot = Path.Combine(other.Path, "explicit");
        var fromSupportOption = Run(profile, variables, "info", "--support-dir", explicitRoot).Data;
        Assert.Equal(explicitRoot, fromSupportOption.GetProperty("supportDirectory").GetString());
        Assert.Equal(
            Path.Combine(explicitRoot, "data", "muesli.db"),
            fromSupportOption.GetProperty("databasePath").GetString());

        // A database path alone implies its profile root when it sits in the app's layout.
        var explicitDatabase = Path.Combine(other.Path, "copy", "data", "muesli.db");
        var fromDatabaseOption = Run(profile, variables, "info", $"--db-path={explicitDatabase}").Data;
        Assert.Equal(explicitDatabase, fromDatabaseOption.GetProperty("databasePath").GetString());
        Assert.Equal(Path.Combine(other.Path, "copy"), fromDatabaseOption.GetProperty("supportDirectory").GetString());
    }

    [Fact]
    public void ListsOverAMissingLibraryAreEmptyWithAWarning()
    {
        using var profile = new TestDirectory();

        foreach (var noun in new[] { "meetings", "dictations" })
        {
            var result = Run(profile, noun, "list");

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(0, result.Data.GetArrayLength());
            Assert.Equal(
                "No muesli database exists at the resolved path.",
                Assert.Single(result.Meta.GetProperty("warnings").EnumerateArray()).GetString());
        }

        Assert.False(Directory.Exists(Path.Combine(profile.Path, "data")));
    }

    [Fact]
    public void GetOverAMissingLibraryIsDatabaseUnavailable()
    {
        using var profile = new TestDirectory();

        var result = Run(profile, "meetings", "get", "m1");

        Assert.Equal(5, result.ExitCode);
        Assert.False(result.Json.GetProperty("ok").GetBoolean());
        Assert.Equal("database_unavailable", result.Error.GetProperty("code").GetString());
        Assert.Equal("muesli-cli meetings get m1", result.Json.GetProperty("command").GetString());
    }

    [Fact]
    public void DictationsListNewestFirstAndGetReturnsTheText()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            for (var index = 1; index <= 3; index++)
            {
                store.Dictations.Upsert(new DictationRecord
                {
                    Id = $"d{index}",
                    CreatedAtUtc = Anchor.AddMinutes(index),
                    UpdatedAtUtc = Anchor.AddMinutes(index),
                    Text = $"Dictation number {index}",
                    DurationMs = 1500 * index,
                    WordCount = 3,
                    // Only the newest was pasted into an app (schema 2).
                    AppId = index == 3 ? "slack" : null,
                    AppName = index == 3 ? "Slack" : null
                });
            }
        }

        var list = Run(profile, "dictations", "list", "--limit", "2");

        Assert.Equal(0, list.ExitCode);
        Assert.Equal(["d3", "d2"], list.Data.EnumerateArray().Select(row => row.GetProperty("id").GetString()));
        var first = list.Data[0];
        Assert.Equal("2026-03-14T09:33:00Z", first.GetProperty("timestamp").GetString());
        Assert.Equal(4.5, first.GetProperty("durationSeconds").GetDouble());
        Assert.Equal(3, first.GetProperty("wordCount").GetInt32());
        Assert.Equal("slack", first.GetProperty("appContext").GetString());
        Assert.Equal("", list.Data[1].GetProperty("appContext").GetString());
        Assert.False(first.TryGetProperty("rawText", out _));

        var detail = Run(profile, "dictations", "get", "d2");

        Assert.Equal(0, detail.ExitCode);
        Assert.Equal("Dictation number 2", detail.Data.GetProperty("rawText").GetString());
        Assert.Equal("d2", detail.Data.GetProperty("id").GetString());
    }

    [Fact]
    public void MeetingsCarryTheMacFieldNamesAndDerivedNotesState()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Folders.Upsert(new FolderRecord { Id = "f1", Name = "Clients", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor });
            store.Templates.Upsert(new TemplateRecord { Id = "t1", Name = "Stand-up", Prompt = "List blockers.", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor });
            store.Meetings.Upsert(Meeting("notes", 3) with { FolderId = "f1", TemplateName = "Stand-up", DurationMs = 90_000 });
            store.Meetings.SetTranscript("notes", MeetingTranscriptKind.Raw, "[00:00:01] Speaker 1: raw words");
            store.Meetings.SetTranscript("notes", MeetingTranscriptKind.Edited, "[00:00:01] Speaker 1: edited words");
            store.Meetings.SetNote("notes", MeetingNoteKind.Generated, "## Summary\nShipped.");
            store.Meetings.SetNote("notes", MeetingNoteKind.Manual, "ask about pricing");
            store.Meetings.ReplaceSpeakerAliases("notes", new Dictionary<string, string> { ["Speaker 1"] = "Asha" });

            store.Meetings.Upsert(Meeting("transcript-only", 2));
            store.Meetings.SetTranscript("transcript-only", MeetingTranscriptKind.Raw, "just the transcript");

            store.Meetings.Upsert(Meeting("empty", 1) with { WordCount = 0, SessionState = MeetingSessionState.Finalizing });
        }

        var list = Run(profile, "meetings", "list");

        Assert.Equal(0, list.ExitCode);
        Assert.Equal(
            ["notes", "transcript-only", "empty"],
            list.Data.EnumerateArray().Select(row => row.GetProperty("id").GetString()));
        Assert.Equal(
            ["structured_notes", "raw_transcript_fallback", "missing"],
            list.Data.EnumerateArray().Select(row => row.GetProperty("notesState").GetString()));
        Assert.Equal(
            ["completed", "completed", "processing"],
            list.Data.EnumerateArray().Select(row => row.GetProperty("status").GetString()));
        var row = list.Data[0];
        Assert.Equal("Meeting notes", row.GetProperty("title").GetString());
        Assert.Equal("2026-03-14T09:33:00Z", row.GetProperty("startTime").GetString());
        Assert.Equal(90, row.GetProperty("durationSeconds").GetDouble());
        Assert.Equal("f1", row.GetProperty("folderID").GetString());
        Assert.Equal("t1", row.GetProperty("selectedTemplateID").GetString());
        Assert.Equal("Stand-up", row.GetProperty("selectedTemplateName").GetString());
        Assert.Equal("custom", row.GetProperty("selectedTemplateKind").GetString());

        // A list row never carries meeting content, and an absent value is an absent key.
        Assert.False(row.TryGetProperty("rawTranscript", out _));
        Assert.False(row.TryGetProperty("formattedNotes", out _));
        Assert.False(row.TryGetProperty("manualNotes", out _));
        Assert.False(list.Data[1].TryGetProperty("folderID", out _));
        Assert.Equal("auto", list.Data[1].GetProperty("selectedTemplateKind").GetString());

        var filtered = Run(profile, "meetings", "list", "--folder-id", "f1");
        Assert.Equal(["notes"], filtered.Data.EnumerateArray().Select(item => item.GetProperty("id").GetString()));

        var detail = Run(profile, "meetings", "get", "notes").Data;

        Assert.Equal("[00:00:01] Speaker 1: edited words", detail.GetProperty("rawTranscript").GetString());
        Assert.Equal("## Summary\nShipped.", detail.GetProperty("formattedNotes").GetString());
        Assert.Equal("ask about pricing", detail.GetProperty("manualNotes").GetString());
        Assert.Equal("structured_notes", detail.GetProperty("notesState").GetString());
        Assert.Equal("List blockers.", detail.GetProperty("selectedTemplatePrompt").GetString());
        Assert.Equal("Asha", detail.GetProperty("speakerAliases").GetProperty("Speaker 1").GetString());
        Assert.Equal(@"C:\captures\notes-mic.wav", detail.GetProperty("micAudioPath").GetString());
        Assert.False(detail.TryGetProperty("systemAudioPath", out _));
        Assert.False(detail.TryGetProperty("calendarEventID", out _));

        var transcriptOnly = Run(profile, "meetings", "get", "transcript-only").Data;
        Assert.Equal("just the transcript", transcriptOnly.GetProperty("rawTranscript").GetString());
        Assert.Equal("raw_transcript_fallback", transcriptOnly.GetProperty("notesState").GetString());
        Assert.Equal("", transcriptOnly.GetProperty("formattedNotes").GetString());
    }

    [Fact]
    public void AnUnknownIdIsNotFound()
    {
        using var profile = new TestDirectory();
        using (MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
        }

        foreach (var noun in new[] { "meetings", "dictations" })
        {
            var result = Run(profile, noun, "get", "nope");

            Assert.Equal(3, result.ExitCode);
            Assert.Equal("not_found", result.Error.GetProperty("code").GetString());
            Assert.Contains($"muesli-cli {noun} list", result.Error.GetProperty("fix").GetString());
            Assert.Equal(DatabasePath(profile), result.Meta.GetProperty("dbPath").GetString());
        }
    }

    [Theory]
    [InlineData(4, "invalid_input", "dictations", "list", "--limit", "0")]
    [InlineData(4, "invalid_input", "meetings", "list", "--limit", "many")]
    [InlineData(64, "usage_error", "meetings", "list", "--bogus", "1")]
    [InlineData(64, "usage_error", "meetings", "list", "--limit")]
    [InlineData(64, "usage_error", "meetings", "list", "--limit", "1", "--limit", "2")]
    [InlineData(64, "usage_error", "dictations", "list", "--folder-id", "f1")]
    [InlineData(64, "usage_error", "meetings")]
    [InlineData(64, "usage_error", "meetings", "update-notes", "m1")]
    [InlineData(64, "usage_error", "meetings", "get")]
    [InlineData(64, "usage_error", "meetings", "get", "a", "b")]
    [InlineData(64, "usage_error", "transcribe", "call.wav")]
    [InlineData(64, "usage_error", "spec", "extra")]
    public void BadInputFailsWithTheEnvelopeAndADocumentedExitCode(int exitCode, string code, params string[] arguments)
    {
        using var profile = new TestDirectory();

        var result = Run(profile, arguments);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.False(result.Json.GetProperty("ok").GetBoolean());
        Assert.Equal(code, result.Error.GetProperty("code").GetString());
        Assert.Equal("muesli-cli " + string.Join(' ', arguments), result.Json.GetProperty("command").GetString());
    }

    [Fact]
    public void OutputIsAsciiWithSortedKeysAndUnixNewlines()
    {
        using var profile = new TestDirectory();
        const string text = "Zo\u00eb said \u201cna\u00efve\u201d \u2014 \u65e5\u672c\u8a9e \ud83d\ude00";
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Dictations.Upsert(new DictationRecord { Id = "d1", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor, Text = text });
        }

        var result = Run(profile, "dictations", "get", "d1");

        Assert.All(result.Text, character => Assert.InRange(character, '\n', '~'));
        Assert.DoesNotContain('\r', result.Text);
        Assert.EndsWith("}\n", result.Text);
        Assert.Equal(text, result.Data.GetProperty("rawText").GetString());
        Assert.Equal(["command", "data", "meta", "ok"], result.Json.EnumerateObject().Select(property => property.Name));
        var names = result.Data.EnumerateObject().Select(property => property.Name).ToList();
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
    }

    [Fact]
    public void ReadingLeavesTheLibraryFileUntouched()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Dictations.Upsert(new DictationRecord { Id = "d1", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor, Text = "hello" });
        }

        var before = Hash(DatabasePath(profile));

        Assert.Equal(0, Run(profile, "dictations", "list").ExitCode);
        Assert.Equal(0, Run(profile, "dictations", "get", "d1").ExitCode);
        Assert.Equal(0, Run(profile, "meetings", "list").ExitCode);

        Assert.Equal(before, Hash(DatabasePath(profile)));

        // And the app can still open it afterwards.
        using var reopened = MuesliDatabase.OpenExisting(DatabasePath(profile));
        Assert.Equal(PersistenceSchema.CurrentVersion, reopened.SchemaVersion);
    }

    [Fact]
    public void ReadsWorkWhileTheAppHoldsTheLibraryOpen()
    {
        using var profile = new TestDirectory();
        using var app = MuesliPersistenceStore.Open(DatabasePath(profile));
        app.Dictations.Upsert(new DictationRecord { Id = "d1", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor, Text = "first" });

        Assert.Equal(1, Run(profile, "dictations", "list").Data.GetArrayLength());

        // A write the app commits after the first read is visible to the next one, and the app
        // can keep writing in between: the reader holds nothing open.
        app.Dictations.Upsert(new DictationRecord { Id = "d2", CreatedAtUtc = Anchor.AddMinutes(1), UpdatedAtUtc = Anchor, Text = "second" });

        Assert.Equal("second", Run(profile, "dictations", "get", "d2").Data.GetProperty("rawText").GetString());
    }

    [Fact]
    public void ALibraryFromANewerBuildIsRefusedAndNotMigrated()
    {
        using var profile = new TestDirectory();
        using (MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
        }

        Execute(DatabasePath(profile), $"PRAGMA user_version={PersistenceSchema.CurrentVersion + 1};");
        var before = Hash(DatabasePath(profile));

        var result = Run(profile, "meetings", "list");

        Assert.Equal(5, result.ExitCode);
        Assert.Equal("database_unavailable", result.Error.GetProperty("code").GetString());
        Assert.Contains("Update Muesli", result.Error.GetProperty("message").GetString());
        Assert.Equal(before, Hash(DatabasePath(profile)));
    }

    [Fact]
    public void AFileThatIsNotAMuesliLibraryIsRefusedUntouched()
    {
        using var profile = new TestDirectory();
        Directory.CreateDirectory(Path.Combine(profile.Path, "data"));

        // A schema but not Muesli's application id.
        Execute(DatabasePath(profile), "CREATE TABLE meetings(id TEXT); PRAGMA user_version=1;");
        var before = Hash(DatabasePath(profile));

        var foreign = Run(profile, "meetings", "list");

        Assert.Equal(5, foreign.ExitCode);
        Assert.Equal("database_unavailable", foreign.Error.GetProperty("code").GetString());
        Assert.Equal(before, Hash(DatabasePath(profile)));

        // An empty file, such as an interrupted copy.
        File.WriteAllBytes(DatabasePath(profile), []);

        var empty = Run(profile, "dictations", "list");

        Assert.Equal(5, empty.ExitCode);
        Assert.Equal(0, new FileInfo(DatabasePath(profile)).Length);
    }

    [Theory]
    [InlineData("--db-path")]
    [InlineData("--support-dir")]
    [InlineData("--profile-root")]
    public void AnEmptyLibraryOptionIsInvalidInputAndNeverFallsBackToAnotherLibrary(string option)
    {
        // What a script gets from `--db-path "$UNSET"`. The default profile here has records, so
        // falling through to it would answer with the wrong library.
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Dictations.Upsert(new DictationRecord { Id = "d1", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor, Text = "private" });
        }

        foreach (var arguments in new[] { new[] { option, "" }, [$"{option}="], [option, "  "] })
        {
            var result = Run(profile, ["dictations", "list", .. arguments]);

            Assert.Equal(4, result.ExitCode);
            Assert.Equal("invalid_input", result.Error.GetProperty("code").GetString());
            Assert.DoesNotContain("private", result.Text);
        }

        Assert.Equal(4, Run(profile, "meetings", "list", "--folder-id", "").ExitCode);
    }

    [Fact]
    public void ALibraryThatCannotBeLookedAtIsAnErrorAndNotAnEmptyLibrary()
    {
        using var profile = new TestDirectory();
        Func<string, FileAttributes> denied = _ => throw new UnauthorizedAccessException("Access to the path is denied.");

        foreach (var arguments in new[] { new[] { "meetings", "list" }, ["dictations", "list"], ["meetings", "get", "m1"] })
        {
            var result = Run(profile, denied, arguments);

            Assert.Equal(5, result.ExitCode);
            Assert.Equal("database_unavailable", result.Error.GetProperty("code").GetString());
            Assert.Contains("cannot be read", result.Error.GetProperty("message").GetString());
        }

        // info still answers, and says why it cannot vouch for the library.
        var info = Run(profile, denied, "info");
        Assert.Equal(0, info.ExitCode);
        Assert.False(info.Data.GetProperty("databaseExists").GetBoolean());
        Assert.Contains("cannot be read", Assert.Single(info.Meta.GetProperty("warnings").EnumerateArray()).GetString());

        // A folder where the database should be is not a missing library either.
        Directory.CreateDirectory(DatabasePath(profile));
        Assert.Equal(5, Run(profile, "dictations", "list").ExitCode);
    }

    [Fact]
    public void OneAnswerIsReadFromOneStateOfTheLibrary()
    {
        using var profile = new TestDirectory();
        using var app = MuesliPersistenceStore.Open(DatabasePath(profile));
        app.Dictations.Upsert(new DictationRecord { Id = "d1", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor, Text = "first" });
        using var reader = MuesliPersistenceStore.OpenReadOnly(DatabasePath(profile));

        var (before, after) = reader.ReadSnapshot(() =>
        {
            var first = reader.Dictations.Count();

            // The app commits in the middle of the reader's answer.
            app.Dictations.Upsert(new DictationRecord { Id = "d2", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor, Text = "second" });
            return (first, reader.Dictations.Count());
        });

        Assert.Equal((1, 1), (before, after));

        // The snapshot ends with the answer: the next read sees the write, and nothing is held.
        Assert.Equal(2, reader.Dictations.Count());
        Assert.Equal(2, Run(profile, "dictations", "list").Data.GetArrayLength());
    }

    [Fact]
    public void AMeetingWhoseCustomTemplateWasDeletedIsStillCustom()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Meetings.Upsert(Meeting("deleted-template", 2) with { TemplateName = "Board prep" });
            store.Meetings.Upsert(Meeting("built-in", 1) with
            {
                TemplateName = Muesli.Windows.Services.MeetingSummaryService.BuiltInTemplateNames[0]
            });
        }

        var rows = Run(profile, "meetings", "list").Data;

        Assert.Equal("custom", rows[0].GetProperty("selectedTemplateKind").GetString());
        Assert.Equal("", rows[0].GetProperty("selectedTemplateID").GetString());
        Assert.Equal("builtin", rows[1].GetProperty("selectedTemplateKind").GetString());
    }

    [Fact]
    public void ABlankEditedTranscriptIsShownAsTheAppShowsIt()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Meetings.Upsert(Meeting("blanked", 1));
            store.Meetings.SetTranscript("blanked", MeetingTranscriptKind.Raw, "what the model heard");
            store.Meetings.SetTranscript("blanked", MeetingTranscriptKind.Edited, " \n");
        }

        var detail = Run(profile, "meetings", "get", "blanked").Data;

        Assert.Equal(" \n", detail.GetProperty("rawTranscript").GetString());
        Assert.DoesNotContain("what the model heard", detail.GetRawText());
    }

    [Fact]
    public void SavedRecordingPathIsOnlyEverOneFile()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Meetings.Upsert(Meeting("imported", 2) with
            {
                Audio = new MeetingAudioOwnership { SourcePath = @"C:\calls\import.m4a" }
            });
            store.Meetings.Upsert(Meeting("two-tracks", 1) with
            {
                Audio = new MeetingAudioOwnership
                {
                    SourcePath = @"C:\captures\mic.wav; C:\captures\system.wav",
                    MicrophoneAudioPath = @"C:\captures\mic.wav",
                    SystemAudioPath = @"C:\captures\system.wav"
                }
            });
        }

        Assert.Equal(
            @"C:\calls\import.m4a",
            Run(profile, "meetings", "get", "imported").Data.GetProperty("savedRecordingPath").GetString());

        var twoTracks = Run(profile, "meetings", "get", "two-tracks").Data;
        Assert.False(twoTracks.TryGetProperty("savedRecordingPath", out _));
        Assert.Equal(@"C:\captures\mic.wav", twoTracks.GetProperty("micAudioPath").GetString());
        Assert.Equal(@"C:\captures\system.wav", twoTracks.GetProperty("systemAudioPath").GetString());
    }

    [Fact]
    public void SpecNamesTheOptionsThatChooseTheLibrary()
    {
        using var profile = new TestDirectory();

        var options = Run(profile, "spec").Data.GetProperty("globalOptions");

        Assert.Equal(
            CliArguments.LibraryOptions,
            options.EnumerateArray().Select(option => option.GetProperty("name").GetString()));
    }

    [Fact]
    public void AReadOnlyDatabaseRefusesEveryWrite()
    {
        using var profile = new TestDirectory();
        using (MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
        }

        using var store = MuesliPersistenceStore.OpenReadOnly(DatabasePath(profile));

        Assert.True(store.Database.IsReadOnly);
        Assert.Throws<PersistenceException>(() =>
            store.Dictations.Upsert(new DictationRecord { Id = "d1", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor }));
        Assert.Throws<PersistenceException>(() => store.BeginTransaction());
        Assert.Throws<PersistenceException>(() => store.Database.Checkpoint());
        Assert.Equal(0, store.Dictations.Count());
    }

    [Fact]
    public void OpeningReadOnlyNeverCreatesALibrary()
    {
        using var profile = new TestDirectory();

        Assert.Throws<PersistenceException>(() => MuesliDatabase.OpenReadOnly(DatabasePath(profile)));
        Assert.False(Directory.Exists(Path.Combine(profile.Path, "data")));
    }

    [Fact]
    public void TheToolCannotReachCredentialsOrTheNetwork()
    {
        var references = typeof(CliApp).Assembly.GetReferencedAssemblies().Select(reference => reference.Name).ToList();

        Assert.Contains("Muesli.Windows.Core", references);
        Assert.DoesNotContain("Muesli.Windows.Platform", references);
        Assert.DoesNotContain(references, name => name!.StartsWith("System.Net", StringComparison.Ordinal));
    }

    private static MeetingRecord Meeting(string id, int minute) => new()
    {
        Id = id,
        Title = $"Meeting {id}",
        CreatedAtUtc = Anchor.AddMinutes(minute),
        UpdatedAtUtc = Anchor.AddMinutes(minute),
        WordCount = 5,
        SessionState = MeetingSessionState.Completed,
        Audio = new MeetingAudioOwnership { MicrophoneAudioPath = $@"C:\captures\{id}-mic.wav" }
    };

    private static string DatabasePath(TestDirectory profile) => Path.Combine(profile.Path, "data", "muesli.db");

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Execute(string databasePath, string sql)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static CliResult Run(TestDirectory profile, params string[] arguments) =>
        Run(profile, new Dictionary<string, string>(), arguments);

    private static CliResult Run(TestDirectory profile, Func<string, FileAttributes> readAttributes, params string[] arguments) =>
        Run(profile, new Dictionary<string, string>(), readAttributes, arguments);

    private static CliResult Run(TestDirectory profile, Dictionary<string, string> variables, params string[] arguments) =>
        Run(profile, variables, File.GetAttributes, arguments);

    private static CliResult Run(
        TestDirectory profile,
        Dictionary<string, string> variables,
        Func<string, FileAttributes> readAttributes,
        string[] arguments)
    {
        var host = new CliHost
        {
            ReadAttributes = readAttributes,
            Environment = variables.GetValueOrDefault,
            DefaultProfileRoot = () => profile.Path,
            Now = () => Now,
            ExecutablePath = @"C:\tools\muesli-cli.exe",
            AppVersion = "9.9.9"
        };
        using var stdout = new StringWriter { NewLine = "\n" };
        var exitCode = CliApp.Run(arguments, stdout, host);
        return new CliResult(exitCode, stdout.ToString());
    }

    private sealed record CliResult(int ExitCode, string Text)
    {
        public JsonElement Json { get; } = JsonDocument.Parse(Text).RootElement;
        public JsonElement Data => Json.GetProperty("data");
        public JsonElement Meta => Json.GetProperty("meta");
        public JsonElement Error => Json.GetProperty("error");
    }
}
