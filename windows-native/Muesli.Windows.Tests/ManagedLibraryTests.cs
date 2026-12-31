using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Data.Sqlite;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

/// <summary>
/// Where an installed app's library is, that it is found again, and that neither starting the app nor
/// deleting the library can lose, replace or mix up anything else. Every profile here is made of temporary
/// folders.
/// </summary>
public sealed class ManagedLibraryTests
{
    private const string MeetingId = "meet_1767000000000_0a1b2c3d";
    private const string Unique = "0123456789abcdef0123456789abcdef";

    private static MuesliProfilePaths Profile(TestDirectory directory) =>
        MuesliProfilePaths.Managed(directory.File(Path.Combine("appdata", "muesli")), directory.File(Path.Combine("home", "Muesli")));

    private static string Preferred(MuesliProfilePaths profile) => profile.PreferredLibraryDirectory!;

    private static string Fallback(MuesliProfilePaths profile) => LibraryLocation.FallbackFor(Preferred(profile));

    private static LibraryMarker Marker(string library) => LibraryMarker.Read(library).Marker!;

    private static string Put(string content, params string[] path)
    {
        var file = Path.Combine(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    private static string MarkerText(object? format = null, string kind = "muesli-library", string id = Unique, string state = "Ready") =>
        JsonSerializer.Serialize(new { kind, format = format ?? 1, libraryId = id, state });

    private static void Dictate(IMuesliProfilePaths profile, string text)
    {
        using var library = SqliteLibraryHistoryAdapter.Open(profile.DataDirectory);
        library.AppendDictation(new PersistedDictation(Guid.NewGuid().ToString("N"), DateTime.Now, text, 1, "model"));
    }

    private static string[] Dictated(IMuesliProfilePaths profile)
    {
        using var library = SqliteLibraryHistoryAdapter.Open(profile.DataDirectory);
        return library.LoadDictations().Select(item => item.Text).Order().ToArray();
    }

    /// <summary>Every file with its content, and every folder: equal snapshots mean nothing was written.</summary>
    private static string Snapshot(string directory) => string.Join('\n', Directory
        .EnumerateFileSystemEntries(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        .Order(StringComparer.Ordinal)
        .Select(path => Path.GetRelativePath(directory, path) + (Directory.Exists(path) ? "\\" : " " + Convert.ToHexString(File.ReadAllBytes(path)))));

    private static LibraryStartupResult RefusedWithoutAWrite(TestDirectory directory, MuesliProfilePaths profile, LibraryStartupOutcome outcome)
    {
        var before = Snapshot(directory.Path);
        var refused = ManagedLibrary.Prepare(profile);
        Assert.Equal(outcome, refused.Outcome);
        Assert.NotEmpty(refused.Message);
        // The command line tool says the same instead of listing nothing.
        Assert.NotNull(ManagedLibrary.ReasonNotReadable(profile));
        Assert.Equal(before, Snapshot(directory.Path));
        return refused;
    }

    // ---- Location ---------------------------------------------------------------------------

    [Fact]
    public void AnInstalledAppKeepsItsLibraryInTheUserFolderAndItsStateInAppData()
    {
        var installed = MuesliProfilePaths.Production();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        Assert.Equal(Path.Combine(home, "Muesli"), Preferred(installed));
        Assert.Equal(Path.Combine(home, "Muesli Library"), Fallback(installed));
        Assert.Equal(Path.Combine(appData, "muesli", "windows-settings.json"), installed.SettingsPath);
        Assert.Equal(Path.Combine(appData, "muesli", "logs"), installed.LogDirectory);
    }

    [Fact]
    public void TheFirstLaunchCreatesAMarkedLibraryWithNothingToSetUp()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.Null(ManagedLibrary.ReasonNotReadable(profile));

        var started = ManagedLibrary.Prepare(profile);

        Assert.True(started.IsReady, started.Message);
        Assert.True(started.CreatedDatabase);
        Assert.Equal(Preferred(profile), started.LibraryDirectory);
        Assert.Equal(started.LibraryDirectory, profile.LibraryDirectory);
        Assert.Equal(new LibraryMarker(started.LibraryId, LibraryState.Ready), Marker(started.LibraryDirectory));
        Assert.False(ManagedLibrary.Prepare(profile).CreatedDatabase);
        Assert.Equal(["Muesli"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Preferred(profile))!).Select(Path.GetFileName));
    }

    [Fact]
    public void AReinstalledAppFindsTheLibraryAgain()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var first = ManagedLibrary.Prepare(profile);
        Dictate(profile, "kept");
        // Uninstalling clears the app data folder of a packaged app and leaves the user folder.
        if (Directory.Exists(profile.RootDirectory)) Directory.Delete(profile.RootDirectory, recursive: true);

        var again = ManagedLibrary.Prepare(Profile(directory));

        Assert.True(again.IsReady, again.Message);
        Assert.Equal((false, first.LibraryId), (again.CreatedDatabase, again.LibraryId));
        Assert.Equal(["kept"], Dictated(profile));
    }

    [Fact]
    public void AnOlderSchemaIsUpdatedInPlace()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        new LibraryMarker(Unique, LibraryState.Ready).WriteNew(Directory.CreateDirectory(Preferred(profile)).FullName);
        var database = PersistencePaths.DatabasePathFor(Directory.CreateDirectory(profile.DataDirectory).FullName);
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            SchemaMigrator.Migrate(connection, PersistenceSchema.Migrations.Where(migration => migration.Version == 1).ToList());
        }

        Assert.True(ManagedLibrary.Prepare(profile).IsReady);

        using var updated = MuesliDatabase.OpenReadOnly(database);
        Assert.Equal(PersistenceSchema.CurrentVersion, updated.SchemaVersion);
        Assert.Equal(Unique, Marker(Preferred(profile)).LibraryId);
    }

    [Fact]
    public void AnIsolatedProfileIsOneFolderAndCannotBeAnInstalledLibrary()
    {
        using var directory = new TestDirectory();
        var isolated = MuesliProfilePaths.Isolated(directory.File("profile"));
        Assert.Equal(isolated.RootDirectory, isolated.LibraryDirectory);
        Assert.True(ManagedLibrary.Prepare(isolated).IsReady);
        Assert.False(File.Exists(LibraryMarker.PathIn(isolated.RootDirectory)));
        Assert.Contains("test profile", LibraryEraser.ReasonNotAllowed(isolated));
        Assert.Equal(["profile"], Directory.EnumerateFileSystemEntries(directory.Path).Select(Path.GetFileName));

        var installed = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(installed).IsReady);
        var before = Snapshot(directory.Path);
        Assert.Equal(LibraryStartupOutcome.LocationInUse, ManagedLibrary.Prepare(MuesliProfilePaths.Isolated(Preferred(installed))).Outcome);
        Assert.Equal(before, Snapshot(directory.Path));
    }

    // ---- A name that is taken -----------------------------------------------------------------

    [Theory]
    [InlineData("a folder")]
    [InlineData("a file")]
    [InlineData("a link")]
    public void WhenSomethingElseHasTheNameTheLibraryGoesBesideItAndIsAlwaysFoundThere(string kind)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var outside = Path.GetDirectoryName(Put("someone else's", directory.Path, "outside", "file.txt"))!;
        Directory.CreateDirectory(Path.GetDirectoryName(Preferred(profile))!);
        if (kind == "a file") File.WriteAllText(Preferred(profile), "a file");
        else if (kind == "a link") Junction(Preferred(profile), outside);
        else Put("a source checkout", Preferred(profile), "data", "README.md");
        var conflict = kind == "a file" ? "a file" : Snapshot(Preferred(profile));

        var first = ManagedLibrary.Prepare(profile);

        Assert.True(first.IsReady, first.Message);
        Assert.Equal(Fallback(profile), first.LibraryDirectory);
        Dictate(profile, "in the fallback");
        Assert.Equal(conflict, kind == "a file" ? File.ReadAllText(Preferred(profile)) : Snapshot(Preferred(profile)));

        // After a reinstall, with the conflict still there and with it gone.
        for (var launch = 0; launch < 2; launch++)
        {
            var again = ManagedLibrary.Prepare(Profile(directory));
            Assert.Equal((LibraryStartupOutcome.Ready, false, first.LibraryId), (again.Outcome, again.CreatedDatabase, again.LibraryId));
            Assert.Equal(["in the fallback"], Dictated(profile));
            if (launch > 0) break;
            if (kind == "a file") File.Delete(Preferred(profile));
            else if (kind == "a link") Directory.Delete(Preferred(profile));
            else Directory.Delete(Preferred(profile), recursive: true);
        }

        Assert.False(Directory.Exists(Preferred(profile)));
        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(outside, "file.txt")));
    }

    [Fact]
    public void WhenBothNamesAreTakenNothingIsWritten()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Put("one", Preferred(profile), "one.txt");
        Put("two", Fallback(profile), "two.txt");

        var refused = RefusedWithoutAWrite(directory, profile, LibraryStartupOutcome.LocationInUse);
        Assert.Contains(Fallback(profile), refused.Message);
    }

    [Fact]
    public void AnEmptyFolderWithTheNameIsUsed()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Directory.CreateDirectory(Preferred(profile));

        Assert.Equal(Preferred(profile), ManagedLibrary.Prepare(profile).LibraryDirectory);
    }

    [Fact]
    public void TwoLibrariesAreReportedAndNeitherIsChosen()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Put("in the way", Preferred(profile), "file.txt");
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        Directory.Delete(Preferred(profile), recursive: true);
        Assert.True(ManagedLibrary.Prepare(MuesliProfilePaths.Managed(directory.File("other"), directory.File("elsewhere"))).IsReady);
        Directory.Move(directory.File("elsewhere"), Preferred(profile));

        var refused = RefusedWithoutAWrite(directory, profile, LibraryStartupOutcome.LocationAmbiguous);
        Assert.Contains(Preferred(profile), refused.Message);
        Assert.Contains(Fallback(profile), refused.Message);
    }

    public static TheoryData<string, bool> UnclearFolders()
    {
        var data = new TheoryData<string, bool>();
        foreach (var problem in new[] { "damaged marker", "missing marker", "locked marker", "access denied", "broken link" })
        {
            data.Add(problem, true);
            data.Add(problem, false);
        }

        return data;
    }

    /// <summary>
    /// The unclear folder may be the library with the newer history, so opening the other one would look like
    /// lost history and would put new history in the wrong place.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnclearFolders))]
    public void ALibraryIsNotOpenedWhileTheOtherFolderMayBeOneToo(string problem, bool preferredIsUnclear)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var (unclear, valid) = preferredIsUnclear ? (Preferred(profile), Fallback(profile)) : (Fallback(profile), Preferred(profile));
        void Library(string at, string text)
        {
            var other = MuesliProfilePaths.Managed(directory.File("other-state"), directory.File("being-made"));
            Assert.True(ManagedLibrary.Prepare(other).IsReady);
            Dictate(other, text);
            Directory.CreateDirectory(Path.GetDirectoryName(at)!);
            Directory.Move(directory.File("being-made"), at);
        }

        Library(valid, "in the recognized library");
        Library(unclear, "in the other library");
        var marker = LibraryMarker.PathIn(unclear);
        if (problem == "damaged marker") File.WriteAllText(marker, "{}");
        if (problem == "missing marker") File.Delete(marker);
        if (problem == "broken link")
        {
            Directory.Move(unclear, directory.File("not-connected"));
            JunctionToNowhere(unclear, directory.File("unplugged-drive"));
        }

        string Everything() => Snapshot(valid) + (problem == "broken link" ? Snapshot(directory.File("not-connected")) : Snapshot(unclear));
        var before = Everything();
        var denied = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        void Deny(bool deny)
        {
            var folder = new DirectoryInfo(unclear);
            var security = folder.GetAccessControl();
            if (deny) security.AddAccessRule(denied); else security.RemoveAccessRule(denied);
            folder.SetAccessControl(security);
        }

        LibraryStartupResult refused;
        string? toldByTheCommandLine;
        using (problem == "locked marker" ? new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            if (problem == "access denied") Deny(true);
            try
            {
                refused = ManagedLibrary.Prepare(profile);
                toldByTheCommandLine = ManagedLibrary.ReasonNotReadable(profile);
            }
            finally
            {
                if (problem == "access denied") Deny(false);
            }
        }

        Assert.Equal((LibraryStartupOutcome.LocationAmbiguous, unclear), (refused.Outcome, refused.LibraryDirectory));
        Assert.Contains(unclear, refused.Message);
        Assert.Equal(refused.Message, toldByTheCommandLine);
        if (problem.EndsWith(" marker") && problem != "locked marker") Assert.Contains($"to use the library in {valid}", refused.Message);
        Assert.Equal(before, Everything());

        // Once the user moves the unclear folder away, the recognized library is found as always.
        if (problem == "broken link") Directory.Delete(unclear); else Directory.Move(unclear, directory.File("moved-away"));
        var opened = ManagedLibrary.Prepare(profile);
        Assert.Equal((LibraryStartupOutcome.Ready, valid, false), (opened.Outcome, opened.LibraryDirectory, opened.CreatedDatabase));
        Assert.Equal(["in the recognized library"], Dictated(profile));
    }

    // ---- A folder that proves nothing -----------------------------------------------------------

    public static TheoryData<string> InvalidMarkers() =>
    [
        "{}",
        "{\"state\":\"Ready\"}",
        "{\"state\":\"Erasing\"}",
        "{ not json",
        "",
        "[]",
        JsonSerializer.Serialize(new { format = 1, libraryId = Unique, state = "Erasing" }),
        JsonSerializer.Serialize(new { kind = "muesli-library", libraryId = Unique, state = "Erasing" }),
        JsonSerializer.Serialize(new { kind = "muesli-library", format = 1, state = "Erasing" }),
        JsonSerializer.Serialize(new { kind = "muesli-library", format = 1, libraryId = Unique }),
        MarkerText(kind: "other", state: "Erasing"),
        MarkerText(format: 0, state: "Erasing"),
        MarkerText(format: "1", state: "Erasing"),
        MarkerText(id: "", state: "Erasing"),
        MarkerText(id: "not-an-id", state: "Erasing"),
        MarkerText(state: "erasing"),
        MarkerText(state: "Erased")
    ];

    [Theory]
    [MemberData(nameof(InvalidMarkers))]
    public void AMarkerThatIsNotCompleteProvesNothingAndNothingIsTouched(string marker)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Put(marker, Preferred(profile), LibraryMarker.FileName);
        var database = Put("unrelated", Preferred(profile), "data", "muesli.db");

        RefusedWithoutAWrite(directory, profile, LibraryStartupOutcome.LocationAmbiguous);
        Assert.NotNull(LibraryEraser.ReasonNotAllowed(profile));
        Assert.Throws<InvalidOperationException>(() => LibraryEraser.Begin(profile));
        Assert.Throws<InvalidOperationException>(() => LibraryEraser.Finish(profile));
        Assert.NotEqual(LibraryStartupOutcome.Ready, ManagedLibrary.ContinueUnfinishedDeletion(profile, deleteTheRest: true).Outcome);
        Assert.Equal("unrelated", File.ReadAllText(database));
    }

    [Theory]
    [InlineData("muesli.db")]
    [InlineData("muesli.db-wal")]
    public void ADatabaseWithoutAMarkerIsNeitherTakenOverNorPassedBy(string name)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        Dictate(profile, "history");
        File.Delete(LibraryMarker.PathIn(Preferred(profile)));
        if (name != "muesli.db") File.Move(Path.Combine(Preferred(profile), "data", "muesli.db"), Path.Combine(Preferred(profile), "data", name));

        var refused = RefusedWithoutAWrite(directory, profile, LibraryStartupOutcome.LocationAmbiguous);
        Assert.Contains(LibraryMarker.FileName, refused.Message);
    }

    [Fact]
    public void ALinkToAPlaceThatCannotBeReachedIsReported()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var drive = Directory.CreateDirectory(directory.File("other-drive")).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(Preferred(profile))!);
        Junction(Preferred(profile), drive);
        Directory.Delete(drive);

        // Its library may be on a drive that is not connected.
        Assert.Equal(LibraryStartupOutcome.LocationAmbiguous, ManagedLibrary.Prepare(profile).Outcome);
        Assert.False(Directory.Exists(Fallback(profile)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"state\":\"Ready\"}")]
    [InlineData("{\"state\":\"Preparing\"}")]
    public void OtherFoldersBesideTheLibraryAreNeverTouched(string marker)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var importing = Preferred(profile) + ".importing";
        Put("mine", importing, "work.txt");
        Put(marker, importing, LibraryMarker.FileName);
        // What a development build before the first release kept in the app data folder.
        Put("old audio", profile.RootDirectory, "captures", "recordings", MeetingId, "system.wav");
        using (var old = TestLibrary.Open(Path.Combine(profile.RootDirectory, "data")))
            old.AppendDictation(new PersistedDictation("old", DateTime.Now, "from before", 1, "model"));
        var before = (Snapshot(importing), Snapshot(profile.RootDirectory));

        Assert.True(ManagedLibrary.Prepare(profile).CreatedDatabase);
        Assert.Empty(Dictated(profile));
        LibraryEraser.Begin(profile);
        Assert.True(LibraryEraser.Finish(profile).Completed);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);

        Assert.Equal(before, (Snapshot(importing), Snapshot(profile.RootDirectory)));
    }

    // ---- Damage and interruption ----------------------------------------------------------------

    [Fact]
    public void ALibraryWithoutItsDatabaseIsReportedAndNotReplacedByAnEmptyOne()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        var database = PersistencePaths.DatabasePathFor(profile.DataDirectory);
        File.Delete(database);

        RefusedWithoutAWrite(directory, profile, LibraryStartupOutcome.DatabaseMissing);

        File.WriteAllText(database, "not a database");
        Assert.Equal(LibraryStartupOutcome.DatabaseUnreadable, ManagedLibrary.Prepare(profile).Outcome);
        Assert.Equal("not a database", File.ReadAllText(database));
        Assert.False(Directory.Exists(Fallback(profile)));
    }

    [Fact]
    public void ALibraryMarkedByANewerBuildIsRefused()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Put(MarkerText(format: LibraryMarker.CurrentFormat + 1, state: "SomethingNew"), Preferred(profile), LibraryMarker.FileName);

        RefusedWithoutAWrite(directory, profile, LibraryStartupOutcome.DatabaseFromNewerBuild);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreatingALibraryThatWasInterruptedIsFinished(bool databaseFileExists)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        new LibraryMarker(Unique, LibraryState.Empty).WriteNew(Directory.CreateDirectory(Preferred(profile)).FullName);
        if (databaseFileExists) Put("", Preferred(profile), "data", "muesli.db");

        var started = ManagedLibrary.Prepare(profile);

        Assert.True(started.IsReady, started.Message);
        Assert.Equal(new LibraryMarker(Unique, LibraryState.Ready), Marker(Preferred(profile)));
    }

    [Fact]
    public void AnotherProgramsDatabaseIsNotTurnedIntoALibrary()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        new LibraryMarker(Unique, LibraryState.Empty).WriteNew(Directory.CreateDirectory(profile.DataDirectory).Parent!.FullName);
        using (var other = new SqliteConnection($"Data Source={PersistencePaths.DatabasePathFor(profile.DataDirectory)};Pooling=False"))
        {
            other.Open();
            using var command = other.CreateCommand();
            command.CommandText = "CREATE TABLE recipes (name TEXT)";
            command.ExecuteNonQuery();
        }

        var before = Snapshot(directory.Path);
        Assert.False(ManagedLibrary.Prepare(profile).IsReady);
        Assert.Equal(before, Snapshot(directory.Path));
    }

    // ---- The command line tool ----------------------------------------------------------------

    [Fact]
    public void TheCommandLineToolReadsTheLibraryTheAppUses()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var host = new Muesli.Windows.Cli.CliHost
        {
            Environment = _ => null,
            DefaultLibraryDirectory = () => profile.LibraryDirectory,
            DefaultLibraryProblem = () => ManagedLibrary.ReasonNotReadable(profile),
            Now = () => DateTimeOffset.UtcNow,
            ExecutablePath = "muesli-cli.exe",
            AppVersion = "0"
        };
        (int ExitCode, JsonElement Json) Run(params string[] arguments)
        {
            using var output = new StringWriter();
            var exitCode = Muesli.Windows.Cli.CliApp.Run(arguments, output, host);
            return (exitCode, JsonDocument.Parse(output.ToString()).RootElement);
        }

        Put("in the way", Preferred(profile), "file.txt");
        var none = Run("dictations", "list");
        Assert.Equal((0, 0), (none.ExitCode, none.Json.GetProperty("data").GetArrayLength()));
        Assert.False(Directory.Exists(Fallback(profile)));

        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        Dictate(profile, "in the fallback");
        var listed = Run("dictations", "list");
        Assert.Equal((0, 1), (listed.ExitCode, listed.Json.GetProperty("data").GetArrayLength()));
        Assert.Equal(Fallback(profile), Run("info").Json.GetProperty("data").GetProperty("supportDirectory").GetString());

        // Not an empty list when the answer is unclear, or when a deletion was interrupted.
        LibraryEraser.Begin(profile);
        Assert.NotEqual(0, Run("dictations", "list").ExitCode);
        File.WriteAllText(LibraryMarker.PathIn(Fallback(profile)), "{}");
        Assert.NotEqual(0, Run("dictations", "list").ExitCode);
        Assert.NotEmpty(Run("info").Json.GetProperty("meta").GetProperty("warnings").EnumerateArray());
        Assert.Equal(0, Run("dictations", "list", "--support-dir", Fallback(profile)).ExitCode);
    }

    // ---- Permanent deletion -------------------------------------------------------------------

    /// <summary>Fills a library through the services that write to it, so their file names are the real ones.</summary>
    private static void Fill(IMuesliProfilePaths profile, string id)
    {
        Dictate(profile, "a dictated line");
        var captures = profile.CaptureDirectory;
        var live = $"1767000000123-{Unique}.wav";
        void Audio(params string[] path)
        {
            var file = Path.Combine(path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var writer = new NAudio.Wave.WaveFileWriter(file, new NAudio.Wave.WaveFormat(16000, 16, 1));
            writer.Write(new byte[32000], 0, 32000);
        }

        var journals = new MeetingSessionJournalStore(captures);
        journals.Create(id, "Planning", DateTimeOffset.UtcNow, "mic", "model", retainRecording: true, targetProcessId: null);
        Audio(captures, "in-progress", id, MeetingSessionJournalStore.MicrophoneCapturePrefix + live);
        Audio(captures, "in-progress", id, MeetingSessionJournalStore.SystemCapturePrefix + live);
        var journal = Assert.Single(journals.DiscoverRecoverable()).Journal;
        var tracks = journals.BuildFinalTracks(journal);
        journals.BuildFinalTracks(journal with { RetainRecording = false });
        var resumed = journal with { ResumedMeeting = new PersistedMeeting { Id = id, MicrophoneAudioPath = tracks.MicrophonePath, SystemAudioPath = tracks.SystemPath } };
        var second = journals.BuildFinalTracks(resumed);
        journals.BuildResumedPlaybackTracks(resumed, second.MicrophonePath, second.SystemPath);
        Audio(captures, "in-progress", id, MeetingSessionJournalStore.MicrophoneCapturePrefix + live);
        Audio(captures, "last-dictation.wav");
        Audio(captures, DictationTemporaryAudioPolicy.SegmentPrefix + live);

        var candidates = new RetranscriptionCandidateStore(Path.Combine(profile.DataDirectory, "retranscription"));
        for (var save = 0; save < 2; save++) candidates.Save(new RetranscriptionScratchState { MeetingId = id, Transcript = "candidate" });
        candidates.SetGeneratedNotesStale(id, "edited", DateTimeOffset.UtcNow);
        new WaveformPeakCache(Path.Combine(profile.RootDirectory, "cache", "waveforms"))
            .SaveAsync(tracks.MicrophonePath!, new double[WaveformPeakCache.BucketCount]).GetAwaiter().GetResult();
    }

    [Fact]
    public void DeletingTheLibraryRemovesWhatMuesliMadeAndNothingElse()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var imported = Put("the user's own file", directory.Path, "interview.wav");
        var context = new WinUiLibraryContext(profile, _ => { });
        Fill(context.Profile, MeetingId);
        context.History.SaveMeetings([new PersistedMeeting { Id = MeetingId, Title = "Planning", CreatedAt = DateTime.Now, SourcePath = imported }]);
        var library = context.Profile.LibraryDirectory;
        var recordings = Path.Combine(library, "captures", "recordings");
        File.SetAttributes(Path.Combine(recordings, MeetingId, "system.wav"), FileAttributes.ReadOnly);

        // Everything below is someone else's, much of it named to look like Muesli's.
        string[] others =
        [
            Put("user", recordings, "family", "system-backup.wav"),
            Put("user", recordings, "family", "original.wav"),
            Put("user", recordings, "family", "microphone.wav"),
            Put("user", recordings, "system.wav"),
            Put("user", recordings, MeetingId, "system-backup.wav"),
            Put("user", recordings, MeetingId, "microphone.wav.bak"),
            Put("user", recordings, MeetingId, "mine", "microphone.wav"),
            Put("user", library, "captures", "in-progress", MeetingId, "session.json.txt"),
            Put("user", library, "captures", "in-progress", "holiday", "session.json"),
            Put("user", library, "captures", "native-song.wav"),
            Put("user", library, "captures", "last-dictation.wav.mp3"),
            Put("user", library, "captures", "dictation-tmp-draft.wav"),
            Put("user", library, "data", "retranscription", "my-candidate.json.bak"),
            Put("user", library, "data", "retranscription", "my-candidate.json"),
            Put("user", library, "data", "muesli.db.backup"),
            Put("user", library, "holiday.jpg"),
            Put("user", profile.RootDirectory, "cache", "waveforms", "a.json"),
            Put("user", profile.RootDirectory, "cache", "other", "b.json"),
            Put("user", profile.RootDirectory, "muesli-activity-preview-mine.png"),
            Put("user", profile.SettingsPath)
        ];
        Put("ours", profile.RootDirectory, $"muesli-activity-preview-{Unique}.png");
        var outside = Path.GetDirectoryName(Put("someone else's", directory.Path, "outside", "microphone.wav"))!;
        Junction(Path.Combine(recordings, "meet_1767000000001_0a1b2c3d"), outside);

        context.ConfirmDeletion();
        var erased = context.DisposeAndErase();

        Assert.True(erased.Completed, erased.Message);
        Assert.Equal(new LibraryMarker(Marker(library).LibraryId, LibraryState.Empty), Marker(library));
        var left = new[] { library, profile.RootDirectory }
            .SelectMany(root => Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            .Where(path => !path.StartsWith(profile.LogDirectory, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(others.Append(LibraryMarker.PathIn(library)).Order(StringComparer.Ordinal), left.Order(StringComparer.Ordinal));
        Assert.All(others, path => Assert.Equal("user", File.ReadAllText(path)));
        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(outside, "microphone.wav")));
        Assert.Equal("the user's own file", File.ReadAllText(imported));
        Assert.True(erased.OthersRemain);
        Assert.Contains(library, erased.Message);
    }

    /// <summary>
    /// When a file and its backup are both unreadable, both are set aside, and they can hold transcript text.
    /// The names come from the code that sets them aside, not from this test.
    /// </summary>
    [Fact]
    public void UnreadableFilesThatWereSetAsideAreDeletedWithTheLibrary()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        var session = Path.Combine(profile.CaptureDirectory, "in-progress", MeetingId);
        var retranscription = Path.Combine(profile.DataDirectory, "retranscription");
        foreach (var file in new[]
                 {
                     Path.Combine(session, "session.json"),
                     Path.Combine(retranscription, $"{MeetingId}-candidate.json"),
                     Path.Combine(retranscription, $"{MeetingId}-notes-stale.json")
                 })
        {
            Put("{ \"transcript\": \"private", file);
            Put("{ \"transcript\": \"private", file + ".bak");
            new AtomicJsonFile().Load(file, new object());
            var aside = Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + "*").Select(path => Path.GetFileName(path)!).ToList();
            Assert.Equal(2, aside.Count);
            Assert.Single(aside, name => name.StartsWith(Path.GetFileName(file) + ".bak.corrupt-", StringComparison.Ordinal));
        }

        const string when = "20261229-123456789";
        string[] others = new[] { (session, "session.json"), (retranscription, $"{MeetingId}-candidate.json"), (retranscription, "my-candidate.json") }
            .SelectMany(item => new[]
            {
                Put("user", item.Item1, $"{item.Item2}.bak.corrupt-{when}-{Unique}.json.bak"),
                Put("user", item.Item1, $"{item.Item2}.bak.corrupt-{when}-{Unique[1..]}.json"),
                Put("user", item.Item1, $"{item.Item2}.bak.corrupt-20261229-{Unique}.json"),
                Put("user", item.Item1, $"{item.Item2}.bak.bak.corrupt-{when}-{Unique}.json"),
                Put("user", item.Item1, $"{item.Item2}.bak.corrupt-mine.json"),
                Put("user", item.Item1, $"my {item.Item2}.bak.corrupt-{when}-{Unique}.json")
            })
            .Append(Put("user", retranscription, $"my-candidate.json.bak.corrupt-{when}-{Unique}.json"))
            .ToArray();

        LibraryEraser.Begin(profile);
        var erased = LibraryEraser.Finish(profile);

        Assert.True(erased.Completed, erased.Message);
        Assert.Equal(others.Append(LibraryMarker.PathIn(Preferred(profile))).Order(StringComparer.Ordinal),
            Directory.GetFiles(Preferred(profile), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
        Assert.All(others, path => Assert.Equal("user", File.ReadAllText(path)));
    }

    [Fact]
    public void ADeletedLibraryLeavesOnlyItsMarkerAndTheNextLaunchStartsEmpty()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        Fill(profile, MeetingId);
        LibraryEraser.Begin(profile);
        var erased = LibraryEraser.Finish(profile);

        Assert.Equal((true, false), (erased.Completed, erased.OthersRemain));
        Assert.Equal([LibraryMarker.FileName], Directory.EnumerateFileSystemEntries(Preferred(profile)).Select(Path.GetFileName));
        for (var launch = 0; launch < 2; launch++)
        {
            var started = ManagedLibrary.Prepare(profile);
            Assert.Equal((LibraryStartupOutcome.Ready, launch == 0), (started.Outcome, started.CreatedDatabase));
            Assert.Empty(Dictated(profile));
        }
    }

    [Fact]
    public void AnInterruptedDeletionIsNotContinuedUntilTheUserSaysSoAgain()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        Fill(profile, MeetingId);
        LibraryEraser.Begin(profile);

        var refused = RefusedWithoutAWrite(directory, profile, LibraryStartupOutcome.DeletionUnfinished);
        var before = Snapshot(directory.Path);
        Assert.Throws<LibraryUnavailableException>(() => new WinUiLibraryContext(profile, _ => { }));
        Assert.Equal(before, Snapshot(directory.Path).Replace("appdata\\muesli\\logs\\\n", ""));

        // No: what is left is a library again.
        var asked = new List<string>();
        using (var kept = new WinUiLibraryContext(profile, _ => { }, unfinished => { asked.Add(unfinished.Message); return false; }))
            Assert.Equal("a dictated line", Assert.Single(kept.History.LoadDictations()).Text);
        Assert.Equal([refused.Message], asked);
        Assert.Equal(LibraryState.Ready, Marker(Preferred(profile)).State);

        // Yes: the rest goes and an empty library is opened.
        LibraryEraser.Begin(profile);
        using (var emptied = new WinUiLibraryContext(profile, _ => { }, _ => true))
            Assert.Empty(emptied.History.LoadDictations());
        Assert.False(Directory.Exists(Path.Combine(Preferred(profile), "captures", "recordings")));
    }

    [Fact]
    public void WhatCannotBeDeletedIsReportedAndAskedAboutAgain()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        var context = new WinUiLibraryContext(profile, _ => { });
        Fill(context.Profile, MeetingId);
        var recording = Path.Combine(context.Profile.CaptureDirectory, "recordings", MeetingId, "microphone.wav");
        context.ConfirmDeletion();
        using (new FileStream(recording, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var partly = context.DisposeAndErase();
            Assert.Equal((false, recording), (partly.Completed, Assert.Single(partly.FailedPaths)));
            Assert.Equal(LibraryStartupOutcome.DeletionUnfinished, ManagedLibrary.Prepare(profile).Outcome);
        }

        // The history went, so there is nothing to keep: No changes nothing.
        var before = Snapshot(Preferred(profile));
        Assert.Equal(LibraryStartupOutcome.DeletionUnfinished, ManagedLibrary.ContinueUnfinishedDeletion(profile, deleteTheRest: false).Outcome);
        Assert.Equal(before, Snapshot(Preferred(profile)));

        Assert.True(ManagedLibrary.ContinueUnfinishedDeletion(profile, deleteTheRest: true).IsReady);
        Assert.False(File.Exists(recording));
    }

    [Fact]
    public void DeletionIsRefusedUnlessTheFolderIsTheOpenedLibrary()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.NotNull(LibraryEraser.ReasonNotAllowed(profile));
        using (var context = new WinUiLibraryContext(profile, _ => { }))
        {
            Assert.Null(context.ReasonNotDeletable());
            // Another library was put in its place while the app was open.
            (Marker(Preferred(profile)) with { LibraryId = Unique }).Write(Preferred(profile));
            Assert.NotNull(context.ReasonNotDeletable());
            Assert.Throws<InvalidOperationException>(context.ConfirmDeletion);
        }

        // Not confirmed.
        Assert.Throws<InvalidOperationException>(() => LibraryEraser.Finish(profile));

        // Confirmed, and then the database is someone else's.
        var database = PersistencePaths.DatabasePathFor(profile.DataDirectory);
        LibraryEraser.Begin(profile);
        File.WriteAllText(database, "unrelated");
        var recording = Put("audio", Preferred(profile), "captures", "last-dictation.wav");
        Assert.False(LibraryEraser.Finish(profile).Completed);
        Assert.Equal("unrelated", File.ReadAllText(database));
        Assert.True(File.Exists(recording));
    }

    [Fact]
    public void DeletionIsRefusedThroughALink()
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        var elsewhere = Path.GetDirectoryName(Put("audio", directory.Path, "other-drive", "last-dictation.wav"))!;
        Junction(profile.CaptureDirectory, elsewhere);

        Assert.Contains("link", LibraryEraser.ReasonNotAllowed(profile));
        Assert.Throws<InvalidOperationException>(() => LibraryEraser.Begin(profile));
        Assert.Equal(LibraryState.Ready, Marker(Preferred(profile)).State);
        Assert.True(File.Exists(Path.Combine(elsewhere, "last-dictation.wav")));
    }

    // ---- Links ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkedCacheIsNotFollowedIntoSomeoneElsesFolder(bool madeAfterConfirming)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        Dictate(profile, "a dictated line");
        var file = Put("someone else's", directory.Path, "unrelated", "waveforms", new string('a', 64) + ".json");
        void Link()
        {
            Directory.CreateDirectory(profile.RootDirectory);
            Junction(Path.Combine(profile.RootDirectory, "cache"), directory.File("unrelated"));
        }

        if (!madeAfterConfirming)
        {
            Link();
            Record.Exception(() => { LibraryEraser.Begin(profile); LibraryEraser.Finish(profile); });
            Assert.True(File.Exists(file), "The file behind the link was deleted.");
            Assert.Contains("link", LibraryEraser.ReasonNotAllowed(profile));
            Assert.Equal(LibraryState.Ready, Marker(Preferred(profile)).State);
        }
        else
        {
            LibraryEraser.Begin(profile);
            Link();
            var erased = LibraryEraser.Finish(profile);
            Assert.True(File.Exists(file), "The file behind the link was deleted.");
            Assert.Equal((false, 0), (erased.Completed, erased.DeletedFiles));
            Assert.Contains("link", erased.Message);

            // The user is not stuck: asked again, Yes is still refused and No keeps the library.
            Assert.Equal(LibraryStartupOutcome.DeletionUnfinished, ManagedLibrary.ContinueUnfinishedDeletion(profile, deleteTheRest: true).Outcome);
            Assert.True(ManagedLibrary.ContinueUnfinishedDeletion(profile, deleteTheRest: false).IsReady);
        }

        Assert.Equal("someone else's", File.ReadAllText(file));
        Assert.Equal(["a dictated line"], Dictated(profile));
    }

    public static TheoryData<string, bool> LinkedFolders()
    {
        var data = new TheoryData<string, bool>();
        foreach (var folder in new[]
                 {
                     "appdata", @"appdata\muesli", @"appdata\muesli\cache", @"appdata\muesli\cache\waveforms", @"appdata\muesli\cache\meeting-gaps",
                     "home", @"home\Muesli", @"home\Muesli\data", @"home\Muesli\data\retranscription",
                     @"home\Muesli\captures", @"home\Muesli\captures\recordings", @"home\Muesli\captures\in-progress"
                 })
        {
            data.Add(folder, false);
            data.Add(folder, true);
        }

        return data;
    }

    /// <summary>Any folder on the way to a file that would be deleted, not only the last one.</summary>
    [Theory]
    [MemberData(nameof(LinkedFolders))]
    public void NothingIsDeletedWhileAnyFolderOnTheWayIsALink(string folder, bool madeAfterConfirming)
    {
        using var directory = new TestDirectory();
        var profile = Profile(directory);
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        Fill(profile, MeetingId);
        Put("ours", profile.RootDirectory, $"muesli-activity-preview-{Unique}.png");
        Put("ours", MeetingGapAudio.DirectoryIn(profile), $"muesli-gap-{Unique}.wav");
        var link = directory.File(folder);
        var elsewhere = directory.File("elsewhere");
        string[] Files() => Directory.GetFiles(elsewhere, "*", SearchOption.AllDirectories);

        if (madeAfterConfirming) LibraryEraser.Begin(profile);
        Directory.Move(link, elsewhere);
        Junction(link, elsewhere);
        var files = Files();
        var everything = Snapshot(directory.Path);
        Assert.NotEmpty(files);

        if (madeAfterConfirming)
        {
            var erased = LibraryEraser.Finish(profile);
            Assert.Equal(files, Files());
            Assert.Equal((false, 0), (erased.Completed, erased.DeletedFiles));
            Assert.Contains(link + " is a link", erased.Message);
        }
        else
        {
            var refused = Record.Exception(() => { LibraryEraser.Begin(profile); LibraryEraser.Finish(profile); });
            Assert.Equal(files, Files());
            Assert.Contains(link + " is a link", Assert.IsType<InvalidOperationException>(refused).Message);
        }

        Assert.Equal(everything, Snapshot(directory.Path));

        // With the link gone and the folder back, the same deletion is ordinary again.
        Directory.Delete(link);
        Directory.Move(elsewhere, link);
        if (!madeAfterConfirming) LibraryEraser.Begin(profile);
        var finished = LibraryEraser.Finish(profile);
        Assert.Equal((true, false), (finished.Completed, finished.OthersRemain));
        Assert.Equal([LibraryMarker.PathIn(Preferred(profile))], Directory.GetFiles(directory.File("home"), "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(directory.File("appdata"), "*", SearchOption.AllDirectories));
    }

    /// <summary>What keeps a check from going stale: no folder on the way can be exchanged while files are being deleted.</summary>
    [Fact]
    public void AFolderBeingDeletedFromCannotBeReplaced()
    {
        using var directory = new TestDirectory();
        var file = Put("ours", directory.Path, "state", "cache", "waveforms", "a.json");
        var waveforms = Path.GetDirectoryName(file)!;
        string[] onTheWay = [directory.File("state"), directory.File(Path.Combine("state", "cache")), waveforms];

        using (var held = HeldFolder.Open(waveforms)!)
        {
            Assert.All(onTheWay, folder => Assert.ThrowsAny<IOException>(() => Directory.Move(folder, directory.File("moved"))));
            held.RemoveIfEmpty();
        }

        Assert.True(File.Exists(file), "A folder that is not empty must stay.");
        File.Delete(file);
        using (var held = HeldFolder.Open(waveforms)!) held.RemoveIfEmpty();
        Assert.False(Directory.Exists(waveforms));
        Assert.Null(HeldFolder.Open(waveforms));

        Directory.Move(directory.File("state"), directory.File("moved"));
        Junction(directory.File("state"), directory.File("moved"));
        Assert.Equal(directory.File("state"), Assert.Throws<LinkedFolderException>(() => HeldFolder.Open(onTheWay[1])).Link);
    }

    /// <summary>The cleanup Muesli does by itself chooses files by pattern, so a link would hand it someone else's.</summary>
    [Fact]
    public async Task RoutineCleanupDoesNotReachThroughALink()
    {
        using var directory = new TestDirectory();
        var outside = directory.File("unrelated");
        string[] files =
        [
            Put("user", outside, "icons", "holiday.png"),
            Put("user", outside, "icons", "download.tmp"),
            Put("user", outside, "captures", $"dictation-tmp-1767000000123-{Unique}.wav"),
            Put("user", outside, "recording", "microphone.wav"),
            Put("user", outside, "waveforms", "notes.json"),
            Put("user", outside, "waveforms", "download.tmp")
        ];
        var linked = directory.File("linked");
        Junction(linked, outside);

        var icons = new AppIconCache(Path.Combine(linked, "icons"));
        Assert.Equal(0, icons.DeleteAbandonedTemporaryFiles(TimeSpan.Zero));
        Assert.Equal(0, icons.Prune(() => []));
        var captures = Path.Combine(linked, "captures");
        Assert.Equal(0, DictationTemporaryAudioPolicy.CleanupInterruptedFiles(captures).DeletedCount);
        Assert.Equal(0, await new WaveformPeakCache(Path.Combine(linked, "waveforms")).CleanupAsync());
        var recordings = Directory.CreateDirectory(directory.File(Path.Combine("captures", "recordings"))).FullName;
        Junction(Path.Combine(recordings, MeetingId), Path.Combine(outside, "recording"));
        var recording = Path.Combine(recordings, MeetingId, "microphone.wav");
        var removed = new CaptureStorageService(directory.File("captures")).DeleteOwnedMeetingAudio(MeetingId, [recording]);
        Assert.Equal((0, recording), (removed.DeletedCount, Assert.Single(removed.FailedPaths)));

        Assert.All(files, file => Assert.Equal("user", File.ReadAllText(file)));
    }

    [Fact]
    public void OnlyWholeGeneratedNamesAreMuesliFiles()
    {
        string[] captures =
        [
            "last-dictation.wav", $"last-dictation.wav.{Unique}.tmp", $"dictation-tmp-1767000000123-{Unique}.wav",
            $"dictation-merged-{Unique}.wav", $"meeting-system-normalized-{Unique}.wav", $"meeting-system-live-1767000000123-{Unique}.wav"
        ];
        string[] session =
        [
            "session.json", "session.json.bak", $".session.json.{Unique}.tmp", $"session.json.{Unique}.recovery.tmp",
            $"session.json.corrupt-20260101-120000123-{Unique}.json", $"session.json.bak.corrupt-20260101-120000123-{Unique}.json",
            "microphone-part-0001.wav", "system-final.wav",
            $"system-part-0002.wav.{Unique}.tmp", $"meeting-mic-merged-{Unique}.wav", $"meeting-mic-live-1767000000123-{Unique}.wav"
        ];
        Assert.All(captures, name => Assert.True(LibraryFiles.IsCaptureFileName(name), name));
        Assert.All(session, name => Assert.True(LibraryFiles.IsSessionFileName(name), name));
        foreach (var (names, isOwned) in new (string[], Func<string, bool>)[] { (captures, LibraryFiles.IsCaptureFileName), (session, LibraryFiles.IsSessionFileName) })
            Assert.All(names.SelectMany(name => new[] { "my " + name, name + ".bak2", name + "\n", name.ToUpperInvariant() }), name => Assert.False(isOwned(name), name));

        Assert.True(LibraryFiles.IsMeetingFolderName(MeetingId));
        Assert.All(["family", "meet_1", "meet_family", MeetingId + "x", "m1"], name => Assert.False(LibraryFiles.IsMeetingFolderName(name), name));
    }

    [Fact]
    public void TheShownSizeCountsTheLibraryAndDoesNotFollowLinks()
    {
        using var directory = new TestDirectory();
        var library = directory.File("library");
        Put(new string('a', 1000), library, "captures", "a.wav");
        Put(new string('b', 5000), library, "unrelated.bin");
        var outside = Path.GetDirectoryName(Put(new string('c', 9000), directory.Path, "outside", "big.wav"))!;
        Junction(Path.Combine(library, "captures", "linked"), outside);

        Assert.Equal(1000, LibraryFiles.MeasureBytes(library));
    }

    private static void JunctionToNowhere(string link, string target)
    {
        Directory.CreateDirectory(target);
        Junction(link, target);
        Directory.Delete(target);
    }

    /// <summary>A junction, which unlike a symbolic link needs no special rights.</summary>
    internal static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target])
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(LibraryFiles.IsLinkedDirectory(link));
    }
}
