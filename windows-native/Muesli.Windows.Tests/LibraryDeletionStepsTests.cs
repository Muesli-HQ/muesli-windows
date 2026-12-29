using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI
{
    /// <summary>Stands in for the shell, which <see cref="WinUiMeetingContext"/> only asks for usage analytics.</summary>
    internal static class App
    {
        internal static Muesli.Windows.Services.TelemetryDeckClient? Telemetry => null;
    }
}

namespace Muesli.Windows.Tests
{
    /// <summary>
    /// Deleting the library from Settings, up to the point where the app closes. The meeting service is the
    /// app's own, with a synthetic library, so what is checked is that it really writes notes afterwards.
    /// </summary>
    [Collection(TimingSensitiveCollection.Name)]
    public sealed class LibraryDeletionStepsTests : IDisposable
    {
        private const string Transcript = "We agreed to ship the Windows build on Friday. Dana will write the release notes.";
        private readonly TestDirectory _directory = new();
        private readonly string? _previousRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
        private readonly WinUiLibraryContext _library;
        private readonly WinUiMeetingContext _meetings;

        public LibraryDeletionStepsTests()
        {
            // Everything that asks for the current profile, such as the log, stays in the test folder.
            Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", _directory.File("current"));
            _library = new WinUiLibraryContext(
                MuesliProfilePaths.Managed(_directory.File("state"), _directory.File("Muesli")), _ => { });
            var settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
            settings.Save(settings.Load() with { MeetingSummaryProvider = "local", EnableLocalCleanup = false });
            _meetings = new WinUiMeetingContext(_library, settings);
        }

        public void Dispose()
        {
            File.SetAttributes(Marker, FileAttributes.Normal);
            _meetings.Dispose();
            _library.Dispose();
            Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", _previousRoot);
            _directory.Dispose();
        }

        private string Marker => LibraryMarker.PathIn(_library.Profile.LibraryDirectory);

        private LibraryState State => LibraryMarker.Read(_library.Profile.LibraryDirectory).Marker!.State;

        /// <summary>Waits without leaving this thread, which has to release the profile it took.</summary>
        private static void Run(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();

        private string NotesFor(string id)
        {
            var meeting = new PersistedMeeting { Id = id, Title = "Planning", CreatedAt = DateTime.Now, Transcript = Transcript, SessionState = MeetingSessionState.Completed };
            _library.History.SaveMeetings([meeting]);
            Run(() => _meetings.QueueNotes(meeting).WaitAsync(TimeSpan.FromSeconds(30)));
            return _library.FindMeeting(id)!.Summary;
        }

        private void Delete(List<string> happened, params Func<Task>[] first) => Run(() => LibraryDeletionSteps.RunAsync(
            () => { _library.ConfirmDeletion(); happened.Add("confirmed"); },
            [.. first, async () => { await _meetings.PreserveForShutdownAsync(); happened.Add("stopped"); }],
            exception => happened.Add($"reported {exception.Message}"),
            () => happened.Add("closed")));

        [Fact]
        public void WhenTheDeletionCannotBeConfirmedMeetingNotesGoOnWorking()
        {
            Assert.NotEmpty(NotesFor("meet_1767000000000_0a1b2c3d"));
            File.SetAttributes(Marker, FileAttributes.ReadOnly);
            Assert.Null(_library.ReasonNotDeletable());

            var happened = new List<string>();
            Assert.Throws<UnauthorizedAccessException>(() => Delete(happened));

            // The app stays open, so the next meeting has to get its notes.
            Assert.NotEmpty(NotesFor("meet_1767000000001_0a1b2c3d"));
            Assert.Empty(happened);
            Assert.Equal(LibraryState.Ready, State);
            Assert.Equal([LibraryMarker.FileName], Directory.GetFiles(_library.Profile.LibraryDirectory).Select(path => Path.GetFileName(path)));

            // And once the cause is gone the deletion works.
            File.SetAttributes(Marker, FileAttributes.Normal);
            Delete(happened);
            Assert.Equal(["confirmed", "stopped", "closed"], happened);
            Assert.Equal(LibraryState.Erasing, State);
        }

        [Fact]
        public void OnceConfirmedTheAppClosesEvenIfSomethingWillNotStop()
        {
            var happened = new List<string>();
            Delete(happened, () => throw new InvalidOperationException("dictation"), () => Task.FromException(new IOException("chat")));

            // Left open, it would go on using a library that is marked for deletion.
            Assert.Equal(["confirmed", "reported dictation", "reported chat", "stopped", "closed"], happened);
            // The notes stop only now, when the app is closing.
            Assert.Empty(NotesFor("meet_1767000000002_0a1b2c3d"));
        }
    }
}
