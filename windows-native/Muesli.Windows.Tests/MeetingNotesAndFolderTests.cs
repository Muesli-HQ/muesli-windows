using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

/// <summary>
/// Out-of-date notes and folder-aware creation, through the app's own services with a synthetic
/// library. The notes provider is a server in this process; nothing leaves the machine.
/// </summary>
[Collection(TimingSensitiveCollection.Name)]
public sealed class MeetingNotesAndFolderTests : IDisposable
{
    private const string Id = "meet_1767000000000_0a1b2c3d";
    private const string Original = "We agreed to ship the Windows build on Friday. Dana will write the release notes.";
    private const string Edited = "We agreed to ship the Windows build on Monday. Dana will write the release notes.";
    private const string OldNotes = "## Summary\n- Ship on Friday";
    private const string Written = "Ask Dana about the installer.";
    private const string Template = "Standard Meeting Notes";

    private readonly TestDirectory _directory = new();
    private readonly string? _previousRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
    private readonly NotesProvider _provider = new();
    private WinUiLibraryContext _library = null!;
    private WinUiSettingsContext _settings = null!;
    private WinUiMeetingContext _meetings = null!;
    private WinUiMeetingDetailContext _detail = null!;

    public MeetingNotesAndFolderTests()
    {
        // Everything that asks for the current profile, such as the journals, stays in the test folder.
        Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", _directory.File("current"));
        Open();
        Configure("lmstudio");
    }

    public void Dispose()
    {
        Close();
        _provider.Dispose();
        Environment.SetEnvironmentVariable("MUESLI_PROFILE_ROOT", _previousRoot);
        _directory.Dispose();
    }

    private void Open()
    {
        _library = new WinUiLibraryContext(
            MuesliProfilePaths.Managed(_directory.File("state"), _directory.File("Muesli")), _ => { });
        _settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
        var model = TranscriptionModelCatalog.GetRequired(_settings.Load().FinalMeetingModelId);
        _meetings = new WinUiMeetingContext(_library, _settings,
            transcription: new NativeTranscriptionClient(model, new StubSpeech(), _ => true));
        _detail = new WinUiMeetingDetailContext(_library, _settings);
    }

    private void Close()
    {
        _detail.Dispose();
        _meetings.Dispose();
        _library.Dispose();
    }

    private void Restart()
    {
        Close();
        Open();
    }

    private void Configure(string provider, string model = "test-model") =>
        _settings.Save(_settings.Load() with
        {
            MeetingSummaryProvider = provider,
            LmStudioEndpoint = _provider.Url,
            LmStudioModel = model,
            MeetingSummaryTemplate = Template,
            EnableLocalCleanup = false
        });

    /// <summary>Waits without leaving this thread, which has to release the profile it took.</summary>
    private static T Run<T>(Func<Task<T>> work) =>
        Task.Run(work).WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();

    private PersistedMeeting Stored(string id = Id) => _library.FindMeeting(id)!;

    private PersistedMeeting AddMeeting(string? folderId = null)
    {
        _library.SaveMeeting(new PersistedMeeting
        {
            SchemaVersion = PersistedMeeting.CurrentSchemaVersion, Id = Id, Title = "Release planning", TitleIsManual = true,
            CreatedAt = DateTime.Now, Transcript = Original, Summary = OldNotes, ManualNotes = Written,
            TemplateName = Template, SessionState = MeetingSessionState.Completed, FolderId = folderId
        });
        return Stored();
    }

    private void MakeStale(string? folderId = null)
    {
        Assert.True(_detail.SaveTranscript(AddMeeting(folderId), Edited).RequestsResummary);
        Assert.True(_detail.AreNotesStale(Id));
    }

    private SummaryGenerationResult Resummarize(CancellationToken cancellationToken = default) =>
        Run(() => _detail.GenerateSummaryAsync(Stored(), Template, cancellationToken));

    [Theory]
    [InlineData("", "")]
    [InlineData(OldNotes, "")]
    [InlineData("", Written)]
    [InlineData(OldNotes, Written)]
    public void CompletedMeetingTabsDoNotDependOnContent(string summary, string manual)
    {
        var meeting = AddMeeting() with { Summary = summary, ManualNotes = manual };
        Assert.True(WinUiMeetingDetailContext.UsesSeparateNotes(meeting));
        Assert.False(WinUiMeetingDetailContext.UsesSeparateNotes(meeting with { SessionState = MeetingSessionState.Recording }));
    }

    private TranscriptResummaryAction Ask(TranscriptEditResult result, PromptDialog dialog, CancellationToken token = default) =>
        Run(() => _detail.ConfirmTranscriptResummaryAsync(result, dialog, token));

    [Fact]
    public void NotNowPreservesTheEditAndDoesNotPromptAgainOnUnchangedSave()
    {
        Configure("local");
        var dialog = new PromptDialog(AppDialogChoice.Cancel);
        var saved = _detail.SaveTranscript(AddMeeting(), Edited);
        Assert.Equal(TranscriptResummaryAction.None, Ask(saved, dialog));
        Assert.Equal(("Re-summarize Notes?", "Re-summarize", "Not Now"), dialog.Labels);
        Assert.Equal("Your transcript edits may change the generated notes. Re-summarize now to update them from the edited transcript.", dialog.Message);
        Restart();
        Assert.Equal((Edited, OldNotes, Written), (Stored().Transcript, Stored().Summary, Stored().ManualNotes));
        Assert.True(_detail.AreNotesStale(Id));
        Assert.Equal(TranscriptResummaryAction.None, Ask(_detail.SaveTranscript(Stored(), Edited), dialog));
        Assert.Equal(1, dialog.Count);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("## Raw Transcript")]
    [InlineData("  ## RAW TRANSCRIPT\r\nThe original words.")]
    public void MissingAndRawFallbackNotesNeverPrompt(string summary)
    {
        var meeting = AddMeeting() with { Summary = summary };
        Assert.True(_library.UpdateMeeting(meeting));
        var dialog = new PromptDialog(AppDialogChoice.Primary);
        var result = _detail.SaveTranscript(meeting, Edited);
        Assert.True(result.AppliedToMeeting);
        Assert.Equal(TranscriptResummaryAction.None, Ask(result, dialog));
        Assert.Equal(0, dialog.Count);
    }

    [Fact]
    public void OnlyAnExplicitResponseCanRequestRegeneration()
    {
        var result = _detail.SaveTranscript(AddMeeting(), Edited);
        var dialog = new PromptDialog(AppDialogChoice.Primary);
        Assert.Equal(TranscriptResummaryAction.None, Ask(result with { Succeeded = false }, dialog));
        Assert.Equal(0, dialog.Count);
        Assert.Equal(TranscriptResummaryAction.Regenerate, Ask(result, dialog));
        Assert.Equal(1, dialog.Count);
        Assert.Empty(_provider.Requests);
        Resummarize();
        Assert.Single(_provider.Requests);
        Assert.Equal(Written, Stored().ManualNotes);
    }

    [Fact]
    public void MissingProviderOffersSettingsAndKeepsExistingNotes()
    {
        Configure("lmstudio", "");
        var dialog = new PromptDialog(AppDialogChoice.Primary);
        var saved = _detail.SaveTranscript(AddMeeting(), Edited);
        Assert.Equal(TranscriptResummaryAction.Configure, Ask(saved, dialog));
        Assert.Equal(("Re-summarize Notes?", "Configure LM Studio in Settings…", "Not Now"), dialog.Labels);
        Assert.Contains("Existing notes are kept.", dialog.Message);
        Assert.Empty(_provider.Requests);
        Assert.Equal(OldNotes, Stored().Summary);
    }

    [Fact]
    public void CancelledOrSupersededPromptCannotAuthorizeARequest()
    {
        var result = _detail.SaveTranscript(AddMeeting(), Edited);
        using var stop = new CancellationTokenSource();
        Assert.Equal(TranscriptResummaryAction.None, Ask(result, new PromptDialog(AppDialogChoice.Primary, stop.Cancel), stop.Token));
        var newer = new PromptDialog(AppDialogChoice.Primary, () => _detail.SaveTranscript(Stored(), "A later edit."));
        Assert.Equal(TranscriptResummaryAction.None, Ask(result, newer));
        Assert.Equal("A later edit.", Stored().Transcript);
        Assert.Empty(_provider.Requests);
    }

    private sealed class PromptDialog(AppDialogChoice answer, Action? beforeAnswer = null) : IAppDialogService
    {
        public int Count { get; private set; }
        public (string Title, string Primary, string Cancel) Labels { get; private set; }
        public string Message { get; private set; } = "";

        public Task<AppDialogChoice> ConfirmAsync(string message, string title, string primaryLabel,
            string cancelLabel, CancellationToken cancellationToken = default)
        {
            Count++;
            Message = message;
            Labels = (title, primaryLabel, cancelLabel);
            beforeAnswer?.Invoke();
            return Task.FromResult(answer);
        }

        public Task<AppDialogChoice> ConfirmAsync(string message, string title, CancellationToken token) => throw new NotSupportedException();
        public Task ShowInfoAsync(string message, string title, CancellationToken token) => throw new NotSupportedException();
        public Task ShowWarningAsync(string message, string title, CancellationToken token) => throw new NotSupportedException();
    }

    // ---- Internal summary freshness and write safety ----

    [Fact]
    public void InternalFreshnessMarkerSurvivesRestartWithoutPromptingOrRegenerating()
    {
        var folder = _library.SaveMeetingFolder(null, "Releases");
        MakeStale(folder.Id);
        Restart();

        Assert.True(_detail.AreNotesStale(Id));
        Assert.Equal(OldNotes, Stored().Summary);
        // Saving the edit and reopening the app asked no provider anything.
        Assert.Empty(_provider.Requests);

        _provider.Reply = "## Summary\n- Ship on Monday";
        Resummarize();

        var request = Assert.Single(_provider.Requests);
        Assert.Contains("on Monday", request);
        Assert.DoesNotContain("on Friday", request);
        Assert.False(_detail.AreNotesStale(Id));
        var meeting = Stored();
        Assert.Equal("## Summary\n- Ship on Monday", meeting.Summary);
        Assert.Equal((Edited, Written, "Release planning", folder.Id),
            (meeting.Transcript, meeting.ManualNotes, meeting.Title, meeting.FolderId));
        Restart();
        Assert.False(_detail.AreNotesStale(Id));
    }

    [Theory]
    [InlineData("test-model")] // The provider answers with an error.
    [InlineData("")] // The provider is not set up.
    public void AProviderFailureKeepsTheNotesAndTheReminder(string model)
    {
        MakeStale();
        Configure("lmstudio", model);
        _provider.Status = HttpStatusCode.InternalServerError;
        Assert.Equal(model.Length > 0, _detail.DescribeNotesProvider().IsReady);

        var failure = Assert.Throws<InvalidOperationException>(() => Resummarize());

        Assert.Contains("existing notes were kept", failure.Message);
        Assert.Equal(OldNotes, Stored().Summary);
        Assert.True(_detail.AreNotesStale(Id));
    }

    [Fact]
    public void CancellingKeepsTheNotesAndTheReminder()
    {
        MakeStale();
        using var cancel = new CancellationTokenSource();
        _provider.OnRequest = cancel.Cancel;

        Assert.ThrowsAny<OperationCanceledException>(() => Resummarize(cancel.Token));

        Assert.Equal(OldNotes, Stored().Summary);
        Assert.True(_detail.AreNotesStale(Id));
    }

    [Fact]
    public void AnEditMadeWhileNotesAreWrittenWins()
    {
        const string newer = "We agreed to ship on Wednesday.";
        MakeStale();
        _provider.OnRequest = () => Assert.True(_detail.SaveTranscript(Stored(), newer).AppliedToMeeting);

        var overtaken = Assert.Throws<InvalidOperationException>(() => Resummarize());

        Assert.Contains("newer text was kept", overtaken.Message);
        Assert.Equal((newer, OldNotes), (Stored().Transcript, Stored().Summary));
        Assert.True(_detail.AreNotesStale(Id));

        _provider.OnRequest = null;
        Resummarize();
        Assert.Equal(_provider.Reply, Stored().Summary);
        Assert.False(_detail.AreNotesStale(Id));
    }

    [Fact]
    public void WhatTheUserWritesWhileNotesAreWrittenIsKept()
    {
        var folder = _library.SaveMeetingFolder(null, "Releases");
        MakeStale();
        _provider.OnRequest = () => _library.UpdateMeeting(Stored() with
        {
            ManualNotes = "Typed meanwhile", Title = "Renamed meanwhile", TitleIsManual = true, FolderId = folder.Id
        });

        Resummarize();

        var meeting = Stored();
        Assert.Equal((_provider.Reply, "Typed meanwhile", "Renamed meanwhile", folder.Id),
            (meeting.Summary, meeting.ManualNotes, meeting.Title, meeting.FolderId));
        Assert.False(_detail.AreNotesStale(Id));
    }

    [Fact]
    public void NotesWrittenAfterAResumedRecordingClearTheReminder()
    {
        MakeStale();
        Restart(); // The queue uses the settings read when the app started or last recorded.
        Run(async () => await _meetings.QueueNotes(Stored()));
        Assert.Equal(_provider.Reply, Stored().Summary);
        Assert.False(_detail.AreNotesStale(Id));
    }

    [Fact]
    public void QueuedProviderFailureKeepsExistingNotesAndTheirWarning()
    {
        MakeStale();
        Restart(); // QueueNotes uses the settings loaded when recording starts.
        _provider.Status = HttpStatusCode.InternalServerError;
        Run(async () => await _meetings.QueueNotes(Stored()));
        Assert.NotEmpty(_provider.Requests);
        Assert.Null(_provider.Failure);
        Assert.True(_detail.AreNotesStale(Id));
        Assert.Equal(OldNotes, Stored().Summary);
    }

    [Fact]
    public void NewerTranscriptWinsOverBackgroundNotes()
    {
        MakeStale();
        Restart(); // QueueNotes uses the settings loaded when recording starts.
        _provider.OnRequest = () => _detail.SaveTranscript(Stored(), "We are shipping in May instead.");
        Run(async () => await _meetings.QueueNotes(Stored()));
        Assert.NotEmpty(_provider.Requests);
        Assert.Null(_provider.Failure);
        Assert.Equal("We are shipping in May instead.", Stored().Transcript);
        Assert.Equal(OldNotes, Stored().Summary);
        Assert.True(_detail.AreNotesStale(Id));
    }

    [Fact]
    public void NewerHandEditedSummaryWinsOverBackgroundNotes()
    {
        MakeStale();
        Restart(); // QueueNotes uses the settings loaded when recording starts.
        _provider.OnRequest = () => _library.UpdateMeeting(Stored() with { Summary = "Newer handwritten summary" });
        Run(async () => await _meetings.QueueNotes(Stored()));
        Assert.NotEmpty(_provider.Requests);
        Assert.Null(_provider.Failure);
        Assert.Equal("Newer handwritten summary", Stored().Summary);
        Assert.True(_detail.AreNotesStale(Id));
    }

    [Fact]
    public void RequestedNotesHoldTheMeetingButNotQuitting()
    {
        var first = _meetings.BeginRequestedNotes(Id);
        var second = _meetings.BeginRequestedNotes(Id);
        Assert.True(_meetings.IsWritingNotes(Id));
        Assert.False(_meetings.IsWritingNotes("meet_other"));
        Assert.False(_meetings.HasNotesInProgress);
        first.Dispose();
        first.Dispose();
        Assert.True(_meetings.IsWritingNotes(Id));
        second.Dispose();
        Assert.False(_meetings.IsWritingNotes(Id));
    }

    // ---- Folder-aware creation ----

    [Fact]
    public void AnImportIsSavedInItsFolderAndStaysThereWhileItsNotesAreWritten()
    {
        var parent = _library.SaveMeetingFolder(null, "Clients");
        var nested = _library.SaveMeetingFolder(null, "Acme", parent.Id);
        string? folderDuringNotes = null;
        _provider.OnRequest = () => folderDuringNotes = _library.History.LoadMeetings().Single().FolderId;

        var meeting = Import(nested.Id);

        Assert.Equal(nested.Id, folderDuringNotes);
        Assert.Equal(nested.Id, meeting.FolderId);
        Assert.Equal(nested.Id, Stored(meeting.Id).FolderId);
        Assert.NotEmpty(Stored(meeting.Id).Summary);
        Restart();
        Assert.Equal(nested.Id, Stored(meeting.Id).FolderId);
    }

    [Fact]
    public void AnImportWithoutAFolderOrIntoARemovedOneIsSavedUnfiled()
    {
        Assert.Null(Stored(Import(null).Id).FolderId);

        var folder = _library.SaveMeetingFolder(null, "Removed");
        Assert.True(_library.DeleteMeetingFolder(folder.Id));
        var meeting = Stored(Import(folder.Id).Id);
        Assert.Null(meeting.FolderId);
        Assert.Equal(StubSpeech.Text, meeting.Transcript);
    }

    [Fact]
    public void AnInterruptedRecordingIsRecoveredIntoItsFolder()
    {
        var parent = _library.SaveMeetingFolder(null, "Clients");
        var nested = _library.SaveMeetingFolder(null, "Acme", parent.Id);
        Interrupt(nested.Id);
        Restart();

        Assert.Equal(nested.Id, Recover().FolderId);
        Assert.Equal(nested.Id, Stored().FolderId);
        Assert.Contains(StubSpeech.Text, Stored().Transcript);
    }

    [Fact]
    public void ARecordingWhoseFolderWasRemovedIsStillRecovered()
    {
        var folder = _library.SaveMeetingFolder(null, "Removed");
        Interrupt(folder.Id);
        Assert.True(_library.DeleteMeetingFolder(folder.Id));

        Recover();

        Assert.Null(Stored().FolderId);
        Assert.Equal(MeetingSessionState.Completed, Stored().SessionState);
    }

    [Fact]
    public void MovingTheDraftWhileItRecordsWinsOverTheFolderItStartedIn()
    {
        var started = _library.SaveMeetingFolder(null, "Started here");
        var moved = _library.SaveMeetingFolder(null, "Moved here");
        Interrupt(started.Id);
        _library.SaveMeeting(new PersistedMeeting
        {
            SchemaVersion = PersistedMeeting.CurrentSchemaVersion, Id = Id, Title = "Meeting", CreatedAt = DateTime.Now,
            ManualNotes = Written, FolderId = moved.Id, SessionState = MeetingSessionState.Recording
        });

        Recover();

        Assert.Equal((moved.Id, Written), (Stored().FolderId, Stored().ManualNotes));
    }

    [Fact]
    public void AJournalFromBeforeFoldersIsRecoveredUnfiled()
    {
        var path = Path.Combine(Interrupt(null), "session.json");
        var journal = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (var name in journal.Select(property => property.Key).Where(key => key.Equals("FolderId", StringComparison.OrdinalIgnoreCase)).ToList())
            journal.Remove(name);
        File.WriteAllText(path, journal.ToJsonString());

        Recover();

        Assert.Null(Stored().FolderId);
        Assert.Equal(MeetingSessionState.Completed, Stored().SessionState);
    }

    private PersistedMeeting Import(string? folderId)
    {
        var path = _directory.File("call.wav");
        WriteWav(path);
        return Run(() => _meetings.ImportAsync(path, folderId: folderId));
    }

    /// <summary>Leaves behind what a crash does while a recording is running.</summary>
    private string Interrupt(string? folderId)
    {
        var store = new MeetingSessionJournalStore();
        var journal = store.Create(Id, "Meeting", DateTimeOffset.UtcNow, "mic",
            _settings.Load().FinalMeetingModelId, retainRecording: true, targetProcessId: null) with { FolderId = folderId };
        var audio = _directory.File("part.wav");
        WriteWav(audio);
        store.Save(store.AppendPart(journal, MeetingAudioChannel.Microphone, audio) with { State = MeetingSessionState.Recording });
        return store.GetSessionDirectory(Id);
    }

    private PersistedMeeting Recover()
    {
        var session = Assert.Single(_meetings.RecoverableSessions);
        return Run(() => _meetings.FinalizeRecoverableAsync(session));
    }

    private static void WriteWav(string path)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        for (var i = 0; i < 16000; i++) writer.WriteSample((float)(0.3 * Math.Sin(i * 0.17)));
    }

    // ---- What the pages do, which needs the app to run ----

    [Fact]
    public void TheFolderIsReadBeforeAnythingIsAwaited()
    {
        var source = Source("ViewModels", "LibraryPageViewModels.cs");
        foreach (var (method, call) in new[]
        {
            ("private async Task StartQuickNoteAsync(", "_meetingRuntime.StartQuickNoteAsync(cancellationToken, folderId)"),
            ("private async Task ImportAudioAsync(", "folderId)")
        })
        {
            var start = source.IndexOf(method, StringComparison.Ordinal);
            Assert.True(start >= 0, method);
            var snapshot = source.IndexOf("var folderId = CurrentFolderId;", start, StringComparison.Ordinal);
            var firstAwait = source.IndexOf("await ", start, StringComparison.Ordinal);
            Assert.InRange(snapshot, start, firstAwait);
            Assert.True(source.IndexOf(call, firstAwait, StringComparison.Ordinal) > 0, call);
        }
    }

    [Fact]
    public void TheMeetingPageKeepsItsAutomationIds()
    {
        var page = Source("Pages", "MeetingDetailPage.xaml") + Source("Pages", "MeetingDetailPage.xaml.cs");
        Assert.DoesNotContain("MeetingStaleNotesBar", page, StringComparison.Ordinal);
        var viewModel = Source("ViewModels", "MeetingDetailViewModel.cs");
        Assert.Contains("HasYourNotesTab = WinUiMeetingDetailContext.UsesSeparateNotes(meeting)", viewModel);
        Assert.Contains("ConfirmTranscriptResummaryAsync(result,", viewModel);
        Assert.DoesNotContain("RefreshStaleNotes(", viewModel);
        foreach (var id in new[]
        {
            "MeetingRetranscribeUnavailable", "MeetingNotesTab", "MeetingYourNotesTab", "MeetingTranscriptTab"
        })
            Assert.Contains($"\"{id}\"", page, StringComparison.Ordinal);
    }

    private static string Source(string folder, string file) => File.ReadAllText(
        TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", folder, file));

    /// <summary>A chat-completions server on this PC, in place of LM Studio.</summary>
    private sealed class NotesProvider : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly List<string> _requests = [];

        public NotesProvider()
        {
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            }
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public string Url { get; }
        public string Reply { get; set; } = "## Summary\n- Refreshed";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        /// <summary>Runs while the notes are being written, before the reply.</summary>
        public Action? OnRequest { get; set; }
        public Exception? Failure { get; private set; }
        public IReadOnlyList<string> Requests { get { lock (_requests) return [.. _requests]; } }

        private async Task ServeAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); } catch { return; }
                try
                {
                    var body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                    lock (_requests) _requests.Add(body);
                    try { OnRequest?.Invoke(); }
                    catch (Exception exception) { Failure = exception; }
                    context.Response.StatusCode = (int)Status;
                    context.Response.ContentType = "application/json";
                    context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                        new { choices = new[] { new { message = new { content = Reply } } } })));
                    context.Response.Close();
                }
                catch { context.Response.Abort(); }
            }
        }

        public void Dispose()
        {
            _listener.Close();
            Assert.Null(Failure);
        }
    }

    private sealed class StubSpeech : ITranscriptionModelSessionFactory
    {
        public const string Text = "We talked about the installer and agreed on a date.";

        public ITranscriptionModelSession Create(TranscriptionModelDefinition model) => new Session();

        private sealed class Session : ITranscriptionModelSession
        {
            public Task<ModelOperationResult> InitializeAsync() => Task.FromResult(new ModelOperationResult("stub"));

            public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords) =>
                Task.FromResult(new TranscriptionResult(Text));

            public Task<TranscriptionResult> TranscribeFileAsync(
                string title, string filePath, IProgress<TranscriptionProgress>? progress = null,
                CancellationToken cancellationToken = default, bool timeWords = true) =>
                Task.FromResult(new TranscriptionResult(Text, DurationMs: 1000, Segments: [new("1", "", 0, 1000, Text)]));

            public void Dispose()
            {
            }
        }
    }
}
