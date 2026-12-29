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
            ["spec", "info", "meetings list", "meetings get", "dictations list", "dictations get", "history sample", "history read"],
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

    [Fact]
    public void HistorySampleTakesAtMostTwoRecordsFromEachSixthOfTheInterval()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            // Five dictations in the first hour of a six-hour interval, one in the last, one
            // exactly at the end (outside a half-open interval) and one exactly at the start.
            foreach (var minute in new[] { 0, 10, 20, 30, 40, 330, 360 })
            {
                store.Dictations.Upsert(Dictation($"d{minute:D3}", minute, $"said at minute {minute}"));
            }

            foreach (var minute in new[] { 5, 15, 25, 359 })
            {
                store.Meetings.Upsert(Meeting($"m{minute:D3}", minute));
                store.Meetings.SetTranscript($"m{minute:D3}", MeetingTranscriptKind.Raw, $"talked at minute {minute}");
            }
        }

        var result = Run(profile, "history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T21:00:00+05:30",
            "--sources", "meetings,dictations");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("muesli-cli history sample", result.Json.GetProperty("command").GetString());
        Assert.Equal("2026-03-14T09:30:00.000Z", result.Data.GetProperty("from").GetString());
        Assert.Equal("2026-03-14T15:30:00.000Z", result.Data.GetProperty("until").GetString());

        // The newest two of the busy first hour, then the quiet last hour: oldest first overall.
        Assert.Equal(
            ["d030", "d040", "d330"],
            result.Data.GetProperty("history").EnumerateArray().Select(source => source.GetProperty("id").GetString()));
        Assert.Equal(
            ["m015", "m025", "m359"],
            result.Data.GetProperty("meetings").EnumerateArray().Select(passage => passage.GetProperty("meetingID").GetString()));

        var source = result.Data.GetProperty("history")[0];
        Assert.Equal("dictations", source.GetProperty("kind").GetString());
        Assert.Equal("d030", source.GetProperty("parentID").GetString());
        Assert.Equal("2026-03-14T10:00:00.000Z", source.GetProperty("date").GetString());
        Assert.Equal("said at minute 30", source.GetProperty("text").GetString());
        Assert.False(source.GetProperty("textIsTruncated").GetBoolean());
        Assert.Equal(64, source.GetProperty("revision").GetString()!.Length);

        var passage = result.Data.GetProperty("meetings")[0];
        Assert.Equal("S1", passage.GetProperty("sourceKey").GetString());
        Assert.Equal("transcript", passage.GetProperty("kind").GetString());
        Assert.Equal("talked at minute 15", passage.GetProperty("excerpt").GetString());
        Assert.Equal(0, passage.GetProperty("range").GetProperty("location").GetInt32());
        Assert.Equal(19, passage.GetProperty("range").GetProperty("length").GetInt32());
        Assert.Equal("Meeting m015", passage.GetProperty("title").GetString());

        // The macOS packet's shape, including the part Windows has nothing for.
        Assert.Equal(0, result.Data.GetProperty("captures").GetArrayLength());
        Assert.Contains("Partial samples", result.Data.GetProperty("coverage").GetString());
        Assert.Equal(0, result.Meta.GetProperty("warnings").GetArrayLength());
    }

    [Fact]
    public void HistorySampleQueryNarrowsBeforeSamplingAndQuotesAroundTheMatch()
    {
        using var profile = new TestDirectory();
        var filler = string.Join(' ', Enumerable.Repeat("filler", 200));
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            // Three later dictations would fill the portion's two places if the query came second.
            store.Dictations.Upsert(Dictation("match", 1, "we agreed the Kestrel budget"));
            store.Dictations.Upsert(Dictation("other1", 2, "nothing relevant"));
            store.Dictations.Upsert(Dictation("other2", 3, "nothing relevant"));
            store.Dictations.Upsert(Dictation("other3", 4, "nothing relevant"));

            store.Meetings.Upsert(Meeting("planning", 5));
            store.Meetings.SetNote("planning", MeetingNoteKind.Generated, "## Summary\nGeneral planning.");
            store.Meetings.SetTranscript("planning", MeetingTranscriptKind.Raw, $"{filler} then the kestrel launch slipped a week");
            store.Meetings.Upsert(Meeting("unrelated", 6));
            store.Meetings.SetTranscript("unrelated", MeetingTranscriptKind.Raw, "lunch plans");
        }

        var result = Run(profile, "history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
            "--sources", "meetings,dictations", "--query", "Kestrel");

        Assert.Equal(["match"], result.Data.GetProperty("history").EnumerateArray().Select(source => source.GetProperty("id").GetString()));
        var passage = Assert.Single(result.Data.GetProperty("meetings").EnumerateArray());
        Assert.Equal("planning", passage.GetProperty("meetingID").GetString());

        // The notes come first without a query; with one, the text that has the word is quoted.
        Assert.Equal("transcript", passage.GetProperty("kind").GetString());
        Assert.Contains("kestrel launch slipped", passage.GetProperty("excerpt").GetString());
        Assert.Equal(filler.Length + 10 - 200, passage.GetProperty("range").GetProperty("location").GetInt32());

        var unqueried = Run(profile, "history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
            "--sources", "meetings").Data.GetProperty("meetings");
        Assert.Equal("generatedNotes", unqueried.EnumerateArray()
            .Single(item => item.GetProperty("meetingID").GetString() == "planning").GetProperty("kind").GetString());
    }

    [Fact]
    public void HistorySamplePassesOverRecordsWithNoTextBeforeCountingTwo()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            // More empty records than one page of candidates, all newer than the ones with text.
            foreach (var minute in Enumerable.Range(20, 12))
            {
                store.Dictations.Upsert(Dictation($"blank{minute}", minute, " "));
                store.Meetings.Upsert(Meeting($"recording{minute}", minute));
            }

            foreach (var minute in new[] { 1, 2, 3 })
            {
                store.Dictations.Upsert(Dictation($"d{minute}", minute, $"said at minute {minute}"));
                store.Meetings.Upsert(Meeting($"m{minute}", minute));
                store.Meetings.SetTranscript($"m{minute}", MeetingTranscriptKind.Raw, $"talked at minute {minute}");
            }
        }

        var data = Run(profile, "history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
            "--sources", "meetings,dictations").Data;

        Assert.Equal(["d2", "d3"], data.GetProperty("history").EnumerateArray().Select(source => source.GetProperty("id").GetString()));
        Assert.Equal(["m2", "m3"], data.GetProperty("meetings").EnumerateArray().Select(passage => passage.GetProperty("meetingID").GetString()));
    }

    [Fact]
    public void AHistoryQueryMatchesDictationsAsMacOSDoesAndMeetingsByTheTextQuoted()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            // The macOS rule for a dictation: the query anywhere in its text or title, any case.
            store.Dictations.Upsert(Dictation("word", 1, "the CAT sat"));
            store.Dictations.Upsert(Dictation("inside", 11, "see the catalog"));
            store.Dictations.Upsert(Dictation("titled", 21, "nothing relevant") with { Title = "Cat notes" });
            store.Dictations.Upsert(Dictation("other", 31, "lunch plans"));

            // Each of these is in the full-text index under the word, but not in any text a
            // passage is cut from: a title, a speaker's name, a transcript an edit replaced.
            store.Meetings.Upsert(Meeting("titled", 4) with { Title = "Cat licensing" });
            store.Meetings.SetTranscript("titled", MeetingTranscriptKind.Raw, "nothing relevant");
            store.Meetings.Upsert(Meeting("edited", 5));
            store.Meetings.SetTranscript("edited", MeetingTranscriptKind.Raw, "the cat sat");
            store.Meetings.SetTranscript("edited", MeetingTranscriptKind.Edited, "the dog sat");
            store.Meetings.Upsert(Meeting("spoken", 6));
            store.Meetings.SetNote("spoken", MeetingNoteKind.Manual, "Bring the CAT. Then lunch.");
        }

        string[] sample = ["history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
            "--sources", "meetings,dictations", "--query"];

        var cat = Run(profile, [.. sample, "cat"]).Data;
        var history = cat.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(["word", "inside", "titled"], history.Select(source => source.GetProperty("id").GetString()));
        Assert.Equal("Cat notes", history[2].GetProperty("title").GetString());
        var passage = Assert.Single(cat.GetProperty("meetings").EnumerateArray());
        Assert.Equal("spoken", passage.GetProperty("meetingID").GetString());
        Assert.Equal("manualNotes", passage.GetProperty("kind").GetString());
    }

    [Fact]
    public void TheShippedToolIgnoresCaseAndAccentsWhenItMatchesAMeeting()
    {
        // The executable itself, because its globalization settings are its own: built without the
        // system's Unicode data it would stop ignoring accents while the test host still did.
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Meetings.Upsert(Meeting("accent", 1));
            store.Meetings.SetNote("accent", MeetingNoteKind.Manual, "We met at the café.");
            store.Meetings.Upsert(Meeting("case", 2));
            store.Meetings.SetNote("case", MeetingNoteKind.Manual, "Visit to the ÉCOLE on Friday.");
            store.Meetings.Upsert(Meeting("other", 3));
            store.Meetings.SetNote("other", MeetingNoteKind.Manual, "lunch plans");
        }

        // The tool's own build output, the only place its runtime sits beside it. The copy in
        // this test folder has no runtime to start from. Both projects are built with the same
        // properties, so the tool is at the same place under its bin folder as this test is under
        // its own: bin\x64\Release when a platform is named, bin\Release when, as in CI, it is not.
        var projects = Path.Combine(TestRepositoryLayout.Root, "windows-native");
        var build = Path.GetRelativePath(Path.Combine(projects, "Muesli.Windows.Tests", "bin"), AppContext.BaseDirectory);
        var tool = Path.Combine(projects, "Muesli.Windows.Cli", "bin", build, "win-x64", "muesli-cli.exe");
        Assert.True(File.Exists(tool), $"The command line tool was not built at {tool}.");

        string[] Sampled(string query)
        {
            var start = new System.Diagnostics.ProcessStartInfo(tool)
            {
                RedirectStandardOutput = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in new[]
            {
                "history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
                "--sources", "meetings", "--query", query, "--support-dir", profile.Path
            })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            using var json = JsonDocument.Parse(output);
            return [.. json.RootElement.GetProperty("data").GetProperty("meetings").EnumerateArray()
                .Select(passage => passage.GetProperty("meetingID").GetString()!)];
        }

        Assert.Equal(["accent"], Sampled("cafe"));
        Assert.Equal(["accent"], Sampled("CAFÉ"));
        Assert.Equal(["case"], Sampled("école"));
        Assert.Equal(["case"], Sampled("ecole"));
    }

    [Theory]
    [InlineData("άλφα", "αλφα")]
    [InlineData("ΆΛΦΑ", "άλφα")]
    [InlineData("ёлка", "елка")]
    [InlineData("école", "e\u0301cole")]
    [InlineData("e\u0301cole", "ÉCOLE")]
    public void AHistoryQueryIgnoresAccentsInAnyAlphabetAndHoweverTheyAreEncoded(string written, string query)
    {
        using var store = MuesliPersistenceStore.OpenInMemory();
        store.Meetings.Upsert(Meeting("accent", 1));
        store.Meetings.SetNote("accent", MeetingNoteKind.Manual, $"Notes: {written}, then lunch.");
        store.Meetings.Upsert(Meeting("other", 2));
        store.Meetings.SetNote("other", MeetingNoteKind.Manual, "lunch plans");

        var packet = new LibraryHistoryReader(store).Sample(
            Anchor, Anchor.AddHours(1), new HashSet<LibraryHistoryKind> { LibraryHistoryKind.Meetings }, query);

        var passage = Assert.Single(packet.Meetings);
        Assert.Equal("accent", passage.MeetingId);
        Assert.StartsWith("Notes: ", passage.Excerpt);
    }

    [Fact]
    public void AHistoryQueryKeepsLettersOutsideTheBasicPlaneWhole()
    {
        // The first character of the name is a surrogate pair in UTF-16.
        using var store = MuesliPersistenceStore.OpenInMemory();
        store.Meetings.Upsert(Meeting("whole", 1));
        store.Meetings.SetNote("whole", MeetingNoteKind.Manual, "😀 met 𠮷田 today");
        store.Meetings.Upsert(Meeting("part", 11));
        store.Meetings.SetNote("part", MeetingNoteKind.Manual, "met 田 today");
        store.Meetings.Upsert(Meeting("single", 21));
        store.Meetings.SetNote("single", MeetingNoteKind.Manual, "the character 𠮷, alone");

        string[] Sampled(string query) =>
            [.. new LibraryHistoryReader(store).Sample(
                Anchor, Anchor.AddHours(1), new HashSet<LibraryHistoryKind> { LibraryHistoryKind.Meetings }, query)
                .Meetings.Select(passage => passage.MeetingId)];

        Assert.Equal(["whole"], Sampled("𠮷田"));
        Assert.Equal(["part"], Sampled("田"));
        Assert.Equal(["single"], Sampled("𠮷"));
        Assert.Empty(Sampled("😀"));
    }

    [Theory]
    [InlineData("日", "語", 100)]
    [InlineData("😀", "𠮷", 75)]
    [InlineData("日", "e\u0301", 100)]
    public void AMeetingExcerptHoldsTheWholeMatchedWordHoweverManyBytesComeBeforeIt(string before, string letter, int letters)
    {
        using var store = MuesliPersistenceStore.OpenInMemory();
        var word = string.Concat(Enumerable.Repeat(letter, letters));
        var note = $"{string.Concat(Enumerable.Repeat(before, 500))} {word} and more";
        store.Meetings.Upsert(Meeting("m", 1));
        store.Meetings.SetNote("m", MeetingNoteKind.Manual, note);

        var passage = Assert.Single(new LibraryHistoryReader(store).Sample(
            Anchor, Anchor.AddHours(1), new HashSet<LibraryHistoryKind> { LibraryHistoryKind.Meetings }, word).Meetings);

        Assert.Contains(word, passage.Excerpt, StringComparison.Ordinal);
        Assert.StartsWith(before, passage.Excerpt, StringComparison.Ordinal);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(passage.Excerpt), 1, LibraryHistoryReader.PassageLimitBytes);
        Assert.Equal(note.Substring(passage.Location, passage.Length), passage.Excerpt);
    }

    [Fact]
    public void AHistoryQueryOfSeveralWordsIsAPhraseForDictationsAndEveryWordForMeetings()
    {
        using var profile = new TestDirectory();
        var filler = string.Join(' ', Enumerable.Repeat("filler", 4000));
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Dictations.Upsert(Dictation("phrase", 1, "a cat, dog and bird shop"));
            store.Dictations.Upsert(Dictation("apart", 2, "the dog chased the cat"));

            // Longer than one source's 16,000 bytes, with the phrase only after that. As on
            // macOS it is sampled and its beginning is what comes back.
            store.Dictations.Upsert(Dictation("late", 3, $"{filler} and then the Cat, Dog show"));

            // The words are in different texts of the same meeting.
            store.Meetings.Upsert(Meeting("spread", 4));
            store.Meetings.SetNote("spread", MeetingNoteKind.Manual, "Ask about the dog.");
            store.Meetings.SetTranscript("spread", MeetingTranscriptKind.Raw, "we discussed the cat at length");
            store.Meetings.Upsert(Meeting("half", 5));
            store.Meetings.SetTranscript("half", MeetingTranscriptKind.Raw, "only the cat came up");
        }

        string[] sample = ["history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
            "--sources", "meetings,dictations", "--query"];

        var data = Run(profile, [.. sample, "cat, dog"]).Data;
        var history = data.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(["phrase", "late"], history.Select(source => source.GetProperty("id").GetString()));

        var late = history[1];
        Assert.True(late.GetProperty("textIsTruncated").GetBoolean());
        Assert.StartsWith("filler filler", late.GetProperty("text").GetString());

        // For a meeting, punctuation separates words exactly as a space does.
        var passage = Assert.Single(data.GetProperty("meetings").EnumerateArray());
        Assert.Equal("spread", passage.GetProperty("meetingID").GetString());
        Assert.Equal("manualNotes", passage.GetProperty("kind").GetString());

        // No dictation contains these characters, and a meeting has no word to look for.
        var punctuation = Run(profile, [.. sample, "?!"]).Data;
        Assert.Equal(0, punctuation.GetProperty("history").GetArrayLength());
        Assert.Equal(0, punctuation.GetProperty("meetings").GetArrayLength());
    }

    [Fact]
    public void HistoryTextIsBoundedInBytesWithoutSplittingACharacter()
    {
        using var profile = new TestDirectory();
        var longText = string.Concat(Enumerable.Repeat("日😀", 4000));
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Dictations.Upsert(Dictation("long", 1, longText));
            store.Meetings.Upsert(Meeting("long-meeting", 2));
            store.Meetings.SetTranscript("long-meeting", MeetingTranscriptKind.Raw, longText);
        }

        var read = Run(profile, "history", "read", "dictations", "long").Data;
        var text = read.GetProperty("text").GetString()!;

        Assert.True(read.GetProperty("textIsTruncated").GetBoolean());
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(text), 15_993, 16_000);
        Assert.StartsWith(text, longText);
        Assert.False(char.IsHighSurrogate(text[^1]));

        var passage = Run(profile, "history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
            "--sources", "meetings").Data.GetProperty("meetings")[0];
        var excerpt = passage.GetProperty("excerpt").GetString()!;
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(excerpt), 793, 800);
        Assert.Equal(excerpt.Length, passage.GetProperty("range").GetProperty("length").GetInt32());
    }

    [Fact]
    public void HistoryReadReturnsARevisionThatChangesWithTheRecord()
    {
        using var profile = new TestDirectory();
        using var store = MuesliPersistenceStore.Open(DatabasePath(profile));
        store.Dictations.Upsert(Dictation("d1", 1, "first wording"));

        var first = Run(profile, "history", "read", "dictations", "d1");

        Assert.Equal(0, first.ExitCode);
        Assert.Equal("muesli-cli history read", first.Json.GetProperty("command").GetString());
        Assert.Equal("first wording", first.Data.GetProperty("text").GetString());
        Assert.Equal("", first.Data.GetProperty("title").GetString());
        Assert.Equal(
            first.Data.GetProperty("revision").GetString(),
            Run(profile, "history", "read", "dictations", "d1").Data.GetProperty("revision").GetString());

        store.Dictations.Upsert(Dictation("d1", 1, "second wording"));

        Assert.NotEqual(
            first.Data.GetProperty("revision").GetString(),
            Run(profile, "history", "read", "dictations", "d1").Data.GetProperty("revision").GetString());

        var missing = Run(profile, "history", "read", "dictations", "nope");
        Assert.Equal(3, missing.ExitCode);
        Assert.Equal("not_found", missing.Error.GetProperty("code").GetString());
    }

    [Fact]
    public void HistorySourcesWindowsDoesNotRecordAreEmptyWithAWarningNotAnError()
    {
        using var profile = new TestDirectory();
        using (var store = MuesliPersistenceStore.Open(DatabasePath(profile)))
        {
            store.Dictations.Upsert(Dictation("d1", 1, "hello"));
        }

        string[] interval = ["--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z"];

        var mixed = Run(profile, ["history", "sample", .. interval, "--sources", "dictations,chat,vidshots"]);
        Assert.Equal(0, mixed.ExitCode);
        Assert.Equal(1, mixed.Data.GetProperty("history").GetArrayLength());
        Assert.Equal(2, mixed.Meta.GetProperty("warnings").GetArrayLength());
        Assert.Contains("chat", mixed.Meta.GetProperty("warnings")[0].GetString());

        // No selection is never widened to everything.
        var none = Run(profile, ["history", "sample", .. interval]);
        Assert.Equal(0, none.ExitCode);
        Assert.Equal(0, none.Data.GetProperty("history").GetArrayLength());
        Assert.Equal(0, none.Data.GetProperty("meetings").GetArrayLength());
        Assert.Contains("--sources", Assert.Single(none.Meta.GetProperty("warnings").EnumerateArray()).GetString());

        var unknown = Run(profile, ["history", "sample", .. interval, "--sources", "dictations,emails"]);
        Assert.Equal(4, unknown.ExitCode);
        Assert.Contains("emails", unknown.Error.GetProperty("message").GetString());

        var readAbsent = Run(profile, "history", "read", "chat", "abc");
        Assert.Equal(3, readAbsent.ExitCode);
    }

    [Fact]
    public void HistoryOverAMissingLibraryIsAnEmptySampleAndAnUnavailableRead()
    {
        using var profile = new TestDirectory();

        var sample = Run(profile, "history", "sample", "--from", "2026-03-14T09:30:00Z", "--until", "2026-03-14T10:30:00Z",
            "--sources", "meetings,dictations");

        Assert.Equal(0, sample.ExitCode);
        Assert.Equal(0, sample.Data.GetProperty("history").GetArrayLength());
        Assert.Equal(
            "No muesli database exists at the resolved path.",
            Assert.Single(sample.Meta.GetProperty("warnings").EnumerateArray()).GetString());
        Assert.Equal(5, Run(profile, "history", "read", "dictations", "d1").ExitCode);
        Assert.False(Directory.Exists(Path.Combine(profile.Path, "data")));
    }

    [Theory]
    [InlineData(64, "usage_error", "history")]
    [InlineData(64, "usage_error", "history", "search")]
    [InlineData(64, "usage_error", "history", "sample", "--until", "2026-03-15T00:00:00Z")]
    [InlineData(64, "usage_error", "history", "sample", "--from", "2026-03-14T00:00:00Z")]
    [InlineData(64, "usage_error", "history", "sample", "--from", "2026-03-14T00:00:00Z", "--until", "2026-03-15T00:00:00Z", "extra")]
    [InlineData(4, "invalid_input", "history", "sample", "--from", "2026-03-14T00:00:00", "--until", "2026-03-15T00:00:00Z")]
    [InlineData(4, "invalid_input", "history", "sample", "--from", "2026-03-14", "--until", "2026-03-15T00:00:00Z")]
    [InlineData(4, "invalid_input", "history", "sample", "--from", "yesterdayTnoonZ", "--until", "2026-03-15T00:00:00Z")]
    [InlineData(4, "invalid_input", "history", "sample", "--from", "2026-03-15T00:00:00Z", "--until", "2026-03-15T00:00:00Z")]
    [InlineData(4, "invalid_input", "history", "sample", "--from", "2026-03-15T00:00:00Z", "--until", "2026-03-14T00:00:00Z")]
    [InlineData(4, "invalid_input", "history", "sample", "--from", "2026-03-01T00:00:00Z", "--until", "2026-04-01T00:00:01Z")]
    [InlineData(64, "usage_error", "history", "read", "dictations")]
    [InlineData(64, "usage_error", "history", "read", "dictations", "a", "b")]
    [InlineData(4, "invalid_input", "history", "read", "meetings", "m1")]
    [InlineData(4, "invalid_input", "history", "read", "emails", "e1")]
    public void BadHistoryInputFailsWithADocumentedExitCode(int exitCode, string code, params string[] arguments)
    {
        using var profile = new TestDirectory();

        var result = Run(profile, arguments);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(code, result.Error.GetProperty("code").GetString());
    }

    [Fact]
    public void AHistoryQueryLongerThanThreeHundredBytesIsInvalid()
    {
        using var profile = new TestDirectory();
        string[] interval = ["history", "sample", "--from", "2026-03-14T00:00:00Z", "--until", "2026-03-15T00:00:00Z", "--query"];

        // Bytes, not characters: 101 three-byte characters are over, 300 one-byte ones are not.
        Assert.Equal(4, Run(profile, [.. interval, new string('日', 101)]).ExitCode);
        Assert.Equal(0, Run(profile, [.. interval, new string('a', 300)]).ExitCode);
    }

    private static DictationRecord Dictation(string id, int minute, string text) => new()
    {
        Id = id,
        CreatedAtUtc = Anchor.AddMinutes(minute),
        UpdatedAtUtc = Anchor.AddMinutes(minute),
        Text = text,
        WordCount = text.Split(' ').Length
    };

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
            DefaultLibraryDirectory = () => profile.Path,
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
