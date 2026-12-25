using Muesli.Windows.Core.Insights;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Cotypist;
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

    public WinUiLibraryContext(IMuesliProfilePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Directory.CreateDirectory(paths.RootDirectory);
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CaptureDirectory);
        Directory.CreateDirectory(paths.LogDirectory);
        _profileLease = WindowsProfileLeaseFactory.Instance.TryAcquire(paths, TimeSpan.Zero)
            ?? throw new InvalidOperationException(
                $"The WinUI profile is already in use: {paths.RootDirectory}");
        try
        {
            // SQLite is the only history store. The check creates an empty database for a new
            // profile and otherwise refuses with a reason the shell shows the user; it never
            // reads or converts JSON history from earlier development builds.
            var startup = LibraryDatabaseStartup.Prepare(paths.DataDirectory);
            if (!startup.IsReady) throw new LibraryUnavailableException(startup);
            History = SqliteLibraryHistoryAdapter.Open(paths.DataDirectory);
            Profile = paths;
            Recordings = new DictationRecordings(paths, new AppLogService().Error);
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

    public DictationRecordings Recordings { get; }

    /// <summary>
    /// Raised after a meeting, dictation or folder was edited or deleted through this class, on the
    /// calling thread. New recordings are reported by their engines instead.
    /// </summary>
    public event Action? HistoryChanged;

    public event Action? DictationsClearing;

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

    public void UpdateDictation(PersistedDictation dictation)
    {
        History.SaveDictations([dictation]);
        HistoryChanged?.Invoke();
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

        if (removed)
        {
            Recordings.Discard(id);
            ComputerUseRun.Delete(Profile.RootDirectory, id);
            PruneAppIcons();
        }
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

    public void SettleInterruptedMeetings(Func<IEnumerable<string>> recoverableIds)
    {
        var interrupted = ReadSnapshot().Meetings.Where(meeting => meeting.SessionState is
            MeetingSessionState.Preparing or MeetingSessionState.Recording or MeetingSessionState.DegradedRecording or
            MeetingSessionState.Stopping or MeetingSessionState.Finalizing or MeetingSessionState.RecoverableInterruption).ToList();
        if (interrupted.Count == 0) return;
        var recoverable = recoverableIds().ToHashSet(StringComparer.Ordinal);
        foreach (var meeting in interrupted)
        {
            var settled = recoverable.Contains(meeting.Id) ? MeetingSessionState.RecoverableInterruption : MeetingSessionState.NoteOnly;
            if (meeting.SessionState != settled) UpdateMeeting(meeting with { SessionState = settled });
        }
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

    /// <summary>
    /// macOS importGranola: new meetings go into the top-level "Granola" folder, created only when a meeting is
    /// new. Existing ids are skipped and never overwritten. The meetings are written in one transaction (SQLite)
    /// or one document write (JSON); a folder created for them is removed again if that write fails.
    /// </summary>
    public GranolaImportReport ImportGranola(IReadOnlyList<GranolaImportRecord> records)
    {
        var existing = History.LoadMeetings();
        var folders = History.LoadMeetingFolders();
        var (meetings, newFolder, report) = GranolaImport.Plan(records, existing.Select(item => item.Id).ToHashSet(StringComparer.Ordinal), folders);
        if (meetings.Count == 0) return report;
        if (newFolder is not null) History.SaveMeetingFolders([.. folders, newFolder]);
        try
        {
            if (History is SqliteLibraryHistoryAdapter sqlite) sqlite.SaveMeetings(meetings);
            else History.SaveMeetings([.. existing, .. meetings]);
        }
        catch
        {
            if (newFolder is not null)
            {
                try { DeleteMeetingFolder(newFolder.Id); }
                catch (Exception cleanup) { new AppLogService().Error("The empty Granola folder could not be removed after a failed import.", cleanup); }
            }
            throw;
        }
        var importedAt = DateTimeOffset.UtcNow;
        var imported = meetings.Select(meeting => meeting.Id).ToHashSet(StringComparer.Ordinal);
        try
        {
            MeetingImports.Record(Profile.RootDirectory, records.Where(record => imported.Contains(record.SyncIdentity))
                .Select(record => (record.SyncIdentity, new MeetingImportProvenance("granola", record.Id, record.Workspace, record.OwnerEmail, importedAt))));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The meetings are saved and their ids still mark them as imported; only workspace/email are lost.
            new AppLogService().Error("Granola import provenance could not be saved.", exception);
        }
        return report;
    }

    public bool DeleteMeeting(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var meeting = FindMeeting(id);
        if (meeting is null) return false;
        if (History is SqliteLibraryHistoryAdapter sqlite) sqlite.DeleteMeeting(id);
        else History.SaveMeetings(History.LoadMeetings().Where(item => item.Id != id), afterExplicitDeletion: true);
        MeetingParticipants.RemoveMeeting(Profile.RootDirectory, id);
        MeetingImports.RemoveMeeting(Profile.RootDirectory, id);
        HistoryChanged?.Invoke();
        // macOS deletes the saved recording with the meeting. Only Muesli-owned capture files under
        // recordings/<id> are touched; imported originals are never deleted.
        var cleanup = new CaptureStorageService(Profile.CaptureDirectory).DeleteMeetingAudio(id);
        if (cleanup.FailedPaths.Count > 0)
            new AppLogService().Error($"Deleted meeting audio could not be removed. failed={cleanup.FailedPaths.Count}");
        try { new RetranscriptionCandidateStore(Path.Combine(Profile.DataDirectory, "retranscription")).DeleteAllForMeeting(id); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            new AppLogService().Error("A deleted meeting's new transcript could not be removed.", exception);
        }
        return true;
    }

    public void RemoveRecordingParts(string id, IReadOnlyCollection<string> parts)
    {
        if (parts.Count == 0 || FindMeeting(id) is not { } meeting) return;
        SaveMeeting(meeting with { SourcePath = MeetingRecordingCapture.WithoutParts(meeting.SourcePath, parts) });
        var cleanup = new CaptureStorageService(Profile.CaptureDirectory).DeleteOwnedMeetingAudio(id, parts);
        if (cleanup.FailedPaths.Count > 0)
            new AppLogService().Error($"Joined meeting audio parts could not be removed. failed={cleanup.FailedPaths.Count}");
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

    private const string ThreadLinkPrefix = "meeting_thread_";

    public bool SupportsMeetingThreads => History is SqliteLibraryHistoryAdapter;

    public void LinkFollowUp(PersistedMeeting predecessor, PersistedMeeting successor)
    {
        if (History is not SqliteLibraryHistoryAdapter sqlite) throw new InvalidOperationException("Meeting threads require the SQLite library.");
        sqlite.Store.Meetings.UpsertFollowUp(new FollowUpRecord
        {
            Id = ThreadLinkPrefix + successor.Id, MeetingId = predecessor.Id, LinkedMeetingId = successor.Id,
            Text = successor.Title, CreatedAtUtc = new DateTimeOffset(successor.CreatedAt).ToUniversalTime(),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    public PersistedMeeting? Predecessor(string id) => History is SqliteLibraryHistoryAdapter sqlite
        ? sqlite.Store.Meetings.ListFollowUpsLinkedTo(id).Where(link => link.Id == ThreadLinkPrefix + id)
            .Select(link => FindMeeting(link.MeetingId)).FirstOrDefault() : null;

    /// <summary>
    /// The meetings that follow up another (<c>FollowUps</c>) and the meetings that have follow-ups
    /// (<c>Parents</c>), for the browser's relationship icons.
    /// </summary>
    public (HashSet<string> FollowUps, HashSet<string> Parents) ThreadLinks(IEnumerable<string> ids)
    {
        var followUps = new HashSet<string>(StringComparer.Ordinal);
        var parents = new HashSet<string>(StringComparer.Ordinal);
        if (History is not SqliteLibraryHistoryAdapter sqlite) return (followUps, parents);
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var (parent, child) in sqlite.Store.Meetings.ListFollowUpLinks(ThreadLinkPrefix).Where(link => wanted.Contains(link.MeetingId)))
        {
            followUps.Add(child);
            parents.Add(parent);
        }
        return (followUps, parents);
    }

    /// <summary>The direct follow-ups of a meeting, oldest first.</summary>
    public IReadOnlyList<PersistedMeeting> FollowUps(string id) => History is SqliteLibraryHistoryAdapter sqlite
        ? sqlite.Store.Meetings.ListFollowUps(id)
            .Where(link => link.LinkedMeetingId is { } childId && link.Id == ThreadLinkPrefix + childId)
            .Select(link => FindMeeting(link.LinkedMeetingId!)).OfType<PersistedMeeting>()
            .OrderBy(meeting => meeting.CreatedAt).ToList()
        : [];

    /// <summary>Every meeting in the thread this one belongs to, root included (macOS threadContext.count).</summary>
    public int ThreadSize(string id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };
        var root = id;
        while (Predecessor(root) is { } parent && seen.Add(parent.Id)) root = parent.Id;
        var count = 0;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current)) continue;
            count++;
            foreach (var child in FollowUps(current)) pending.Push(child.Id);
        }
        return count;
    }

    public int ClearDictations(out bool recordingsRemain)
    {
        DictationsClearing?.Invoke();
        recordingsRemain = !Recordings.DiscardAll();
        var count = History.LoadDictations().Count;
        if (count > 0) History.SaveDictations([], afterExplicitDeletion: true);
        var runs = Path.GetDirectoryName(ComputerUseConfiguration.RunStepsPath(Profile.RootDirectory, "x"))!;
        try { if (Directory.Exists(runs)) Directory.Delete(runs, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            new AppLogService().Error("Cleared Computer Use steps could not be removed from disk.", exception);
        }
        // Also when nothing was left to delete: an earlier pruning may have been cut short.
        PruneAppIcons();
        HistoryChanged?.Invoke();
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
        if (new CaptureStorageService(Profile.CaptureDirectory).DeleteAllMeetingAudio().FailedPaths.Count > 0)
            throw new IOException("Saved meeting audio files could not be deleted, so meeting history was left in place. Stop anything that is playing them, then try again.");
        DeleteFiles(Path.Combine(Profile.RootDirectory, "cache", "waveforms"));
        DeleteFiles(Path.Combine(Profile.DataDirectory, "retranscription"));
        var count = History.LoadMeetings().Count;
        if (count > 0) History.SaveMeetings([], afterExplicitDeletion: true);
        // The people and import details (names, emails, workspaces) go with the meetings they describe.
        foreach (var clear in new Action<string>[] { MeetingParticipants.Clear, MeetingImports.Clear })
        {
            try { clear(Profile.RootDirectory); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                new AppLogService().Error("Cleared meeting details could not be removed from disk.", exception);
            }
        }
        if (count > 0) HistoryChanged?.Invoke();
        return count;
    }

    private static void DeleteFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.GetFiles(directory)) File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            new AppLogService().Error("Cleared meeting details could not be removed from disk.", exception);
        }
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

    public IReadOnlyList<WinUiTimelineEntry> ReadAutoTypeEntries() =>
        History is SqliteLibraryHistoryAdapter sqlite
            ? new CotypistHistoryStore(sqlite.Store.Database).Sessions()
                .Where(session => session.Acceptances.Count > 0)
                .Select(WinUiTimelineEntry.From)
                .ToList()
            : [];

    public void DeleteAutoTypeSession(long id)
    {
        if (History is not SqliteLibraryHistoryAdapter sqlite) return;
        new CotypistHistoryStore(sqlite.Store.Database).DeleteSession(id);
        HistoryChanged?.Invoke();
    }

    public WinUiLibrarySnapshot ReadSnapshot()
    {
        var revision = Revision;
        var today = DateTime.Today;
        if (_lastSnapshot is { } last && last.Revision == revision && last.Today == today) return last.Snapshot;
        var snapshot = LoadSnapshot();
        _lastSnapshot = new CachedSnapshot(revision, today, snapshot);
        return snapshot;
    }

    private sealed record CachedSnapshot(long Revision, DateTime Today, WinUiLibrarySnapshot Snapshot);

    private volatile CachedSnapshot? _lastSnapshot;

    private WinUiLibrarySnapshot LoadSnapshot()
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
                item.AppName) { Dictation = item })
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

        var totals = LibraryMetrics.Summarize(
            dictations.Select(item => (item.Timestamp, CountWords(item.Text), item.DurationMs)), DateTime.Today);
        var dictationWords = totals.Words;
        var meetingWords = meetings.Sum(item => item.WordCount > 0 ? item.WordCount : CountWords(item.Transcript));
        // P2-01: pace is dictation-only (see LibraryMetrics), so the two durations stay separate.
        // TotalDurationMs remains the whole library's recorded time for the library-info surface.
        var dictationDurationMs = LibraryMetrics.TotalDurationMs(dictations.Select(item => item.DurationMs));
        var totalDurationMs = dictationDurationMs + LibraryMetrics.TotalDurationMs(meetings.Select(item => item.DurationMs));
        var activeDays = timeline
            .Select(item => item.Timestamp.ToLocalTime().Date)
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
            totals.CurrentStreakDays,
            totals.LongestStreakDays,
            History.LastWarning)
        {
            AverageWordsPerMinute = totals.AverageWordsPerMinute,
        };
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
    Meeting,
    AutoType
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
    private const int ShownAcceptances = 3;

    public bool IsMeeting => Kind == WinUiTimelineKind.Meeting;
    public bool IsDictation => Kind == WinUiTimelineKind.Dictation;
    public bool IsAutoType => Kind == WinUiTimelineKind.AutoType;

    public DictationApp? TargetApp => HistoryApps.Of(AppId, AppName);

    public PersistedDictation? Dictation { get; init; }

    public CotypistSession? AutoType { get; init; }
    public IReadOnlyList<CotypistAcceptance> AutoTypeSentences => AutoType?.Acceptances.Take(ShownAcceptances).ToList() ?? [];
    public int HiddenAutoTypeSentences => Math.Max(0, (AutoType?.Acceptances.Count ?? 0) - ShownAcceptances);
    public bool HasHiddenAutoTypeSentences => HiddenAutoTypeSentences > 0;
    public string HiddenAutoTypeLabel => HasHiddenAutoTypeSentences ? $"+{HiddenAutoTypeSentences:N0} more" : "";

    public static WinUiTimelineEntry From(CotypistSession session) => new(
        WinUiTimelineKind.AutoType,
        session.StartedAt.LocalDateTime,
        string.Join(Environment.NewLine, session.Acceptances.Select(acceptance => acceptance.ContextBefore + acceptance.Text)),
        "",
        0,
        "",
        null,
        $"autotype:{session.Id}",
        DictationApps.NormalizeId(session.TargetAppId),
        DictationApps.NormalizeName(session.TargetAppName))
    {
        AutoType = session,
    };

    public string KindLabel => IsMeeting ? "Meeting" : IsAutoType ? "AutoType" : "Dictation";

    public string TimeLabel => HistoryFormat.Time(Timestamp);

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

    /// <summary>macOS MeetingStatusDisplay.displayLabel for the Windows session states.</summary>
    public string StatusLabel => Status switch
    {
        nameof(MeetingSessionState.Recording) or nameof(MeetingSessionState.DegradedRecording) or nameof(MeetingSessionState.Preparing) => "Recording",
        nameof(MeetingSessionState.Stopping) or nameof(MeetingSessionState.Finalizing) => "Processing",
        nameof(MeetingSessionState.NoteOnly) => "Note only",
        nameof(MeetingSessionState.Failed) or nameof(MeetingSessionState.RecoverableInterruption) => "Needs attention",
        nameof(MeetingSessionState.Cancelled) => "Cancelled",
        _ => "Completed",
    };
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
    long TotalDurationMs,
    long DictationDurationMs,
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
    public int AverageWordsPerMinute { get; init; } =
        LibraryMetrics.AverageWordsPerMinute(DictationWords, DictationDurationMs);
}
