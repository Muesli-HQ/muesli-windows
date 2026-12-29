using Muesli.Windows.Core.Insights;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.Platform.Profiles;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// WinUI's composition boundary for local history. Production launches use the canonical
/// Muesli profile; tests can opt into an isolated profile with <c>MUESLI_PROFILE_ROOT</c>.
/// No sample rows are manufactured when the profile is empty.
/// </summary>
public sealed class WinUiLibraryContext : IDisposable
{
    private readonly IMuesliProfileLease? _profileLease;

    private readonly string _libraryId;

    /// <param name="deleteTheRest">
    /// Asks the user again about a deletion that was interrupted: true deletes the rest, false keeps what
    /// is left. Without it such a library is only reported.
    /// </param>
    public WinUiLibraryContext(IMuesliProfilePaths paths, Action<string>? log = null, Func<LibraryStartupResult, bool>? deleteTheRest = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        // The library folders are not created here: until ManagedLibrary has decided which folder the
        // library is in, putting anything in one could make a missing library look like an empty one.
        Directory.CreateDirectory(paths.RootDirectory);
        Directory.CreateDirectory(paths.LogDirectory);
        _profileLease = WindowsProfileLeaseFactory.Instance.TryAcquire(paths, TimeSpan.Zero)
            ?? throw new InvalidOperationException(
                $"The WinUI profile is already in use: {paths.RootDirectory}");
        try
        {
            // Before the library is looked at, so a meeting clip left by a crash goes even when it cannot be opened.
            MeetingGapAudio.DeleteAbandoned(MeetingGapAudio.DirectoryIn(paths));

            // SQLite is the only history store. The check finds or creates the library and otherwise
            // refuses with a reason the shell shows the user; it never reads or converts JSON history
            // from earlier development builds.
            log ??= message => new AppLogService().Info(message);
            var startup = ManagedLibrary.Prepare(paths, log);
            if (startup.Outcome == LibraryStartupOutcome.DeletionUnfinished && deleteTheRest is not null)
                startup = ManagedLibrary.ContinueUnfinishedDeletion(paths, deleteTheRest(startup), log);
            if (!startup.IsReady) throw new LibraryUnavailableException(startup);
            _libraryId = startup.LibraryId;
            Profile = paths.WithLibrary(startup.LibraryDirectory);
            Directory.CreateDirectory(Profile.CaptureDirectory);
            History = SqliteLibraryHistoryAdapter.Open(Profile.DataDirectory);
            AppIcons = new AppIconCache(Path.Combine(paths.RootDirectory, "app-icons"), IsAppInUse);
            // This process holds the profile lease, so no icon is being written: every temporary
            // icon file left by an earlier run is abandoned.
            try { AppIcons.DeleteAbandonedTemporaryFiles(TimeSpan.Zero); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            // A deletion's pruning can be cut short (the app closed after the delete committed, or a
            // file was briefly locked), so every start prunes again, off the startup path. It is
            // safe beside a dictation being saved: both sides take the cache's lock.
            _ = Task.Run(PruneAppIcons);
        }
        catch
        {
            _profileLease.Dispose();
            throw;
        }
    }

    public IMuesliProfilePaths Profile { get; }

    public ILibraryHistoryAdapter History { get; }

    /// <summary>
    /// Raised after a meeting, dictation or folder was edited or deleted through this class, on the
    /// calling thread. New recordings are reported by their engines instead.
    /// </summary>
    public event Action? HistoryChanged;

    private long _untrackedRevision;

    /// <summary>
    /// Changes whenever anything is written to the library, and is free to read. Pages compare it
    /// with the value they last loaded at, so a notification that saved nothing costs no query and
    /// no reload. A store that cannot count its writes reports a new value every time, which makes
    /// callers reload as they did before.
    /// </summary>
    public long Revision => History is SqliteLibraryHistoryAdapter sqlite
        ? sqlite.Store.Database.ChangeCount
        : Interlocked.Increment(ref _untrackedRevision);

    /// <summary>The newest dictations, newest first.</summary>
    public IReadOnlyList<PersistedDictation> RecentDictations(int limit) =>
        History is SqliteLibraryHistoryAdapter sqlite
            ? sqlite.RecentDictations(limit)
            : History.LoadDictations().OrderByDescending(item => item.Timestamp).Take(limit).ToList();

    public DictationCorrectionResult CorrectDictation(DictationCorrectionSelection selection, string replacement,
        bool remember, IReadOnlyList<DictionaryEntryRecord>? confirmedConflicts = null)
    {
        var result = new DictationCorrectionService(History).Save(selection, replacement, remember, confirmedConflicts);
        HistoryChanged?.Invoke();
        return result;
    }

    /// <summary>
    /// Permanently removes one dictation from the active profile. The privacy-sensitive
    /// save path also removes recoverable temporary copies that could otherwise retain deleted
    /// transcript text.
    /// </summary>
    public bool DeleteDictation(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        bool removed;
        if (History is SqliteLibraryHistoryAdapter sqlite)
        {
            removed = sqlite.DeleteDictation(id);
        }
        else
        {
            var dictations = History.LoadDictations().ToList();
            removed = dictations.RemoveAll(item =>
                string.Equals(item.Id, id, StringComparison.Ordinal)) > 0;
            if (removed)
            {
                History.SaveDictations(dictations, afterExplicitDeletion: true);
            }
        }

        if (removed) PruneAppIcons();
        if (removed) HistoryChanged?.Invoke();
        return removed;
    }

    public PersistedMeeting? FindMeeting(string id) => History is SqliteLibraryHistoryAdapter sqlite
        ? sqlite.FindMeeting(id)
        : History.LoadMeetings().FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    // Notes autosave and live meetings write one meeting at a time. SQLite upserts only that row
    // (SaveMeetings never deletes rows it was not given); the JSON library is a single document,
    // so it is rewritten whole.
    public bool UpdateMeeting(PersistedMeeting meeting)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        if (History is SqliteLibraryHistoryAdapter sqlite)
        {
            if (sqlite.FindMeeting(meeting.Id) is null) return false;
            sqlite.SaveMeetings([meeting]);
            HistoryChanged?.Invoke();
            return true;
        }
        var meetings = History.LoadMeetings().ToList();
        var index = meetings.FindIndex(item => string.Equals(item.Id, meeting.Id, StringComparison.Ordinal));
        if (index < 0) return false;
        meetings[index] = meeting;
        History.SaveMeetings(meetings);
        return true;
    }

    /// <summary>Inserts or replaces one meeting; a new or updated meeting is listed first.</summary>
    public void SaveMeeting(PersistedMeeting meeting)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        if (History is SqliteLibraryHistoryAdapter sqlite)
        {
            sqlite.SaveMeetings([meeting]);
            return;
        }
        var meetings = History.LoadMeetings().ToList();
        meetings.RemoveAll(existing => string.Equals(existing.Id, meeting.Id, StringComparison.Ordinal));
        meetings.Insert(0, meeting);
        History.SaveMeetings(meetings);
    }

    public bool DeleteMeeting(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var meeting = FindMeeting(id);
        if (meeting is null) return false;
        if (History is SqliteLibraryHistoryAdapter sqlite) sqlite.DeleteMeeting(id);
        else History.SaveMeetings(History.LoadMeetings().Where(item => item.Id != id), afterExplicitDeletion: true);
        HistoryChanged?.Invoke();
        // macOS deletes the saved recording with the meeting. Only Muesli-owned capture files under
        // recordings/<id> are touched; imported originals are never deleted.
        var cleanup = new CaptureStorageService(Profile.CaptureDirectory).DeleteOwnedMeetingAudio(
            id, new[] { meeting.MicrophoneAudioPath, meeting.SystemAudioPath }.OfType<string>());
        if (cleanup.FailedPaths.Count > 0)
            new AppLogService().Error($"Deleted meeting audio could not be removed. failed={cleanup.FailedPaths.Count}");
        return true;
    }

    /// <summary>
    /// Takes one capture's audio out of a meeting: the meeting is pointed back at
    /// <paramref name="keep"/> (the recording it had before a resume, or nothing) first, so a file
    /// that cannot be deleted is no longer offered for playback, then the capture's Muesli-owned
    /// files under recordings/&lt;id&gt; are deleted (never an imported original). Notes and transcript
    /// are kept. Returns how many files could not be removed.
    /// </summary>
    public int RemoveCaptureAudio(string id, MeetingRecordingPaths keep, IReadOnlyCollection<string> captureFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(captureFiles);
        if (FindMeeting(id) is not { } meeting) return 0;
        if (History is SqliteLibraryHistoryAdapter sqlite)
        {
            sqlite.SetMeetingAudio(id, keep.SourcePath, keep.MicrophonePath, keep.SystemPath);
        }
        else
        {
            SaveMeeting(meeting with
            {
                SourcePath = keep.SourcePath,
                MicrophoneAudioPath = keep.MicrophonePath,
                SystemAudioPath = keep.SystemPath
            });
        }
        var cleanup = new CaptureStorageService(Profile.CaptureDirectory).DeleteOwnedMeetingAudio(id, captureFiles);
        return cleanup.FailedPaths.Count;
    }

    public bool SupportsMeetingThreads => History is SqliteLibraryHistoryAdapter;

    public void LinkFollowUp(PersistedMeeting predecessor, PersistedMeeting successor)
    {
        if (History is not SqliteLibraryHistoryAdapter sqlite) throw new InvalidOperationException("Meeting threads require the SQLite library.");
        sqlite.Store.Meetings.UpsertFollowUp(new FollowUpRecord
        {
            Id = $"meeting_thread_{successor.Id}", MeetingId = predecessor.Id, LinkedMeetingId = successor.Id,
            Text = successor.Title, CreatedAtUtc = new DateTimeOffset(successor.CreatedAt).ToUniversalTime(),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    public PersistedMeeting? Predecessor(string id) => History is SqliteLibraryHistoryAdapter sqlite
        ? sqlite.Store.Meetings.ListFollowUpsLinkedTo(id).Where(link => link.Id == $"meeting_thread_{id}")
            .Select(link => FindMeeting(link.MeetingId)).FirstOrDefault() : null;

    public IReadOnlyList<PersistedMeeting> RelatedMeetings(string id)
    {
        if (History is not SqliteLibraryHistoryAdapter sqlite) return [];
        var parent = Predecessor(id);
        var children = sqlite.Store.Meetings.ListFollowUps(id)
            .Where(link => link.LinkedMeetingId is { } childId && link.Id == $"meeting_thread_{childId}")
            .Select(link => FindMeeting(link.LinkedMeetingId!)).OfType<PersistedMeeting>();
        return (parent is null ? children : new[] { parent }.Concat(children)).OrderBy(meeting => meeting.CreatedAt).ToList();
    }

    public int ClearDictations()
    {
        var count = History.LoadDictations().Count;
        if (count > 0) History.SaveDictations([], afterExplicitDeletion: true);
        // Also when nothing was left to delete: an earlier pruning may have been cut short.
        PruneAppIcons();
        if (count > 0) HistoryChanged?.Invoke();
        return count;
    }

    /// <summary>The icons of the apps dictations were pasted into, kept in this profile.</summary>
    public AppIconCache AppIcons { get; }

    /// <summary>Records the app a saved dictation was delivered to, after its paste succeeded.</summary>
    public bool RecordDictationApp(string id, DictationApp app) =>
        History is SqliteLibraryHistoryAdapter sqlite && sqlite.TrySetDictationApp(id, app.Id, app.Name);

    /// <summary>
    /// Deleting the last dictation for an app also deletes that app's icon, so the profile keeps no
    /// trace of which apps received dictations that were removed.
    /// </summary>
    // Targeted queries: icon bookkeeping never reads transcripts. The fallback serves only a store
    // that is not SQLite, which the app does not ship.
    private IEnumerable<string?> AppIdsInUse() => History is SqliteLibraryHistoryAdapter sqlite
        ? sqlite.Store.Dictations.AppIds()
        : History.LoadDictations().Select(dictation => dictation.AppId);

    private bool IsAppInUse(string appId) => History is SqliteLibraryHistoryAdapter sqlite
        ? sqlite.Store.Dictations.HasApp(appId)
        : History.LoadDictations().Any(dictation => string.Equals(dictation.AppId, appId, StringComparison.Ordinal));

    private void PruneAppIcons()
    {
        try
        {
            AppIcons.Prune(AppIdsInUse);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            new AppLogService().Error("App icons could not be pruned after a dictation deletion.", exception);
        }
    }

    public int ClearMeetings()
    {
        var count = History.LoadMeetings().Count;
        if (count == 0) return 0;
        History.SaveMeetings([], afterExplicitDeletion: true);
        HistoryChanged?.Invoke();
        return count;
    }

    public IReadOnlyList<PersistedMeetingTemplate> LoadMeetingTemplates() =>
        History.LoadMeetingTemplates();

    public void SaveMeetingTemplates(IEnumerable<PersistedMeetingTemplate> templates) =>
        History.SaveMeetingTemplates(templates.ToList());

    public PersistedMeetingFolder SaveMeetingFolder(string? id, string name, string? parentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var folders = History.LoadMeetingFolders().ToList();
        var existing = folders.FirstOrDefault(item => item.Id == id);
        var folder = new PersistedMeetingFolder(
            string.IsNullOrWhiteSpace(id) ? $"folder_{Guid.NewGuid():N}" : id,
            name.Trim(), existing?.ParentId ?? parentId);
        var index = folders.FindIndex(item => item.Id == folder.Id);
        if (index >= 0) folders[index] = folder;
        else folders.Add(folder);
        History.SaveMeetingFolders(folders);
        return folder;
    }

    public bool DeleteMeetingFolder(string id)
    {
        var removed = History is ILibraryFolderAdapter folders && folders.DeleteMeetingFolder(id);
        if (removed) HistoryChanged?.Invoke();
        return removed;
    }

    public void MoveMeetingFolder(string id, string? parentId)
    {
        if (History is not ILibraryFolderAdapter folders)
            throw new InvalidOperationException("Folder moves are unavailable.");
        folders.MoveMeetingFolder(id, string.IsNullOrWhiteSpace(parentId) ? null : parentId);
    }

    public IReadOnlyList<DictionaryEntryRecord> LoadDictionary() => History.LoadDictionary();

    public void SaveDictionary(IEnumerable<DictionaryEntryRecord> entries) =>
        History.SaveDictionary(entries.ToList());

    public WinUiLibrarySnapshot ReadSnapshot()
    {
        var dictations = History.LoadDictations()
            .OrderByDescending(item => item.Timestamp)
            .ToList();
        var meetings = History.LoadMeetings()
            .OrderByDescending(item => item.CreatedAt)
            .ToList();
        var folders = History.LoadMeetingFolders()
            .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var dictionary = History.LoadDictionary();
        var templates = History.LoadMeetingTemplates();

        // P2-02: a dictation row has one piece of text. Passing item.Text as both Title and
        // Detail printed every transcript twice — once bold, once as the secondary line.
        // The transcript is the row's title; only a meeting carries a separate summary line.
        var timeline = dictations
            .Select(item => new WinUiTimelineEntry(
                WinUiTimelineKind.Dictation,
                item.Timestamp,
                string.IsNullOrWhiteSpace(item.Text) ? "Untitled dictation" : item.Text.Trim(),
                "",
                item.DurationMs,
                item.ModelProfile,
                null,
                item.Id,
                item.AppId,
                item.AppName))
            .Concat(meetings.Select(item => new WinUiTimelineEntry(
                WinUiTimelineKind.Meeting,
                item.CreatedAt,
                string.IsNullOrWhiteSpace(item.Title) ? "Untitled meeting" : item.Title,
                item.Summary,
                item.DurationMs,
                item.ModelProfile,
                item.SessionState.ToString(),
                item.Id)))
            .OrderByDescending(item => item.Timestamp)
            .ToList();

        var dictationWords = dictations.Sum(item => CountWords(item.Text));
        var meetingWords = meetings.Sum(item => item.WordCount > 0 ? item.WordCount : CountWords(item.Transcript));
        // P2-01: pace is dictation-only (see LibraryMetrics), so the two durations stay separate.
        // TotalDurationMs remains the whole library's recorded time for the library-info surface.
        var dictationDurationMs = dictations.Sum(item => Math.Max(0, item.DurationMs));
        var totalDurationMs = dictationDurationMs +
                              meetings.Sum(item => Math.Max(0, item.DurationMs));
        var activeDays = timeline
            .Select(item => item.Timestamp.Date)
            .Distinct()
            .OrderByDescending(date => date)
            .ToList();

        return new WinUiLibrarySnapshot(
            dictations,
            meetings,
            folders,
            dictionary,
            templates,
            timeline,
            dictationWords + meetingWords,
            dictationWords,
            meetingWords,
            totalDurationMs,
            dictationDurationMs,
            activeDays.Count,
            // Prompt 9: dictation-only streak, one definition shared with Insights (LibraryMetrics).
            LibraryMetrics.CurrentStreakDays(dictations.Select(item => item.Timestamp.Date), DateTime.Today),
            LibraryMetrics.LongestStreakDays(dictations.Select(item => item.Timestamp.Date)),
            History.LastWarning);
    }

    /// <summary>Why the open library cannot be deleted by the app, or null.</summary>
    public string? ReasonNotDeletable() => LibraryEraser.ReasonNotAllowed(Profile, _libraryId);

    /// <summary>Records that the user confirmed deleting the open library. <see cref="DisposeAndErase"/> does it.</summary>
    public void ConfirmDeletion() => LibraryEraser.Begin(Profile, _libraryId);

    /// <summary>
    /// Closes the library and deletes it, still holding the profile so no other Muesli can open it in
    /// between. If something cannot be deleted now, the next launch asks the user again. Call it in place
    /// of <see cref="Dispose"/>.
    /// </summary>
    public LibraryEraseResult DisposeAndErase()
    {
        try
        {
            (History as IDisposable)?.Dispose();
            return LibraryEraser.Finish(Profile);
        }
        finally
        {
            _profileLease?.Dispose();
        }
    }

    public void Dispose()
    {
        (History as IDisposable)?.Dispose();
        _profileLease?.Dispose();
    }

    private static int CountWords(string? text) => LibraryMetrics.CountWords(text);
}

public enum WinUiTimelineKind
{
    Dictation,
    Meeting
}

public sealed record WinUiTimelineEntry(
    WinUiTimelineKind Kind,
    DateTime Timestamp,
    string Title,
    string Detail,
    int DurationMs,
    string ModelProfile,
    string? Status,
    string Id,
    string? AppId = null,
    string? AppName = null)
{
    public bool IsMeeting => Kind == WinUiTimelineKind.Meeting;

    public string KindLabel => IsMeeting ? "Meeting" : "Dictation";

    public string TimeLabel => Timestamp.ToLocalTime().ToString("hh:mm tt");

    public string DateLabel => Timestamp.ToLocalTime().Date == DateTime.Today
        ? "Today"
        : Timestamp.ToLocalTime().ToString("MMM d, yyyy");

    /// <summary>Row title on one line, so a multi-line dictation still ellipsizes (P2-03).</summary>
    public string TitleLabel => (Title ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>
    /// P2-02: the secondary line exists only when there is genuinely a second piece of text (a
    /// meeting summary). It is no longer padded out with "No transcript or summary saved".
    /// </summary>
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    public string DetailLabel => (Detail ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');

    public string DurationLabel => DurationMs <= 0
        ? ""
        : TimeSpan.FromMilliseconds(DurationMs).TotalHours >= 1
            ? TimeSpan.FromMilliseconds(DurationMs).ToString(@"h\:mm\:ss")
            : TimeSpan.FromMilliseconds(DurationMs).ToString(@"m\:ss");

    public string StatusLabel => string.IsNullOrWhiteSpace(Status) ? "Local" : Status!;
}

public sealed record WinUiLibrarySnapshot(
    IReadOnlyList<PersistedDictation> Dictations,
    IReadOnlyList<PersistedMeeting> Meetings,
    IReadOnlyList<PersistedMeetingFolder> Folders,
    IReadOnlyList<DictionaryEntryRecord> Dictionary,
    IReadOnlyList<PersistedMeetingTemplate> Templates,
    IReadOnlyList<WinUiTimelineEntry> Timeline,
    int TotalWords,
    int DictationWords,
    int MeetingWords,
    int TotalDurationMs,
    int DictationDurationMs,
    int ActiveDays,
    int CurrentStreak,
    int LongestStreak,
    string? PersistenceWarning)
{
    public int MeetingCount => Meetings.Count;

    public int DictationCount => Dictations.Count;

    /// <summary>
    /// P2-01 — the one pace figure. Every surface that prints "avg WPM" reads this property (or
    /// the range-scoped equivalent in <see cref="LibraryMetrics"/>) instead of dividing its own
    /// pair of numbers.
    /// </summary>
    public int AverageWordsPerMinute =>
        LibraryMetrics.AverageWordsPerMinute(DictationWords, DictationDurationMs);
}
