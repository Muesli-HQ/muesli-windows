using Muesli.Windows.Services.Mcp;

namespace Muesli.Windows.Services.Chat;

public enum MeetingChatActivityState { Running, Completed, Failed, Cancelled }

/// <summary>One operation the harness actually ran. Transient: never saved with the chat.</summary>
public sealed class MeetingChatActivity(string title, string detail)
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public MeetingChatActivityState State { get; set; } = MeetingChatActivityState.Running;
    public string? Output { get; set; }
    public string? Error { get; set; }
}

/// <summary>A rename or delete that has not settled. The row stays visible but inert until it does.</summary>
public enum MeetingChatPendingMutation { Renaming, Deleting }

/// <summary>
/// Port of the macOS MeetingChatCoordinator (e4a58e1): chat state shared by the Chat page and the
/// composer docked on other pages. Call members from one thread (the UI thread); store work runs on the
/// thread pool and continuations return to the caller's synchronization context. Engine progress may
/// arrive on other threads and is marshalled through <c>post</c>.
/// </summary>
public sealed class MeetingChatCoordinator
{
    private const string HistoryReadError = "Could not load chat history.";

    /// <summary>The composer that belongs to no saved conversation yet.</summary>
    private static readonly Guid Untitled = Guid.Empty;

    private readonly MeetingChatStore _store;
    private readonly MeetingChatEngine _engine;
    private readonly MeetingChatServices _services;
    private readonly Func<IMeetingTextGenerator> _generator;
    private readonly Action<Action> _post;
    private readonly Dictionary<Guid, (Task Task, CancellationTokenSource Cancel)> _tasks = [];
    private readonly Dictionary<Guid, (Guid Token, CancellationTokenSource Cancel)> _titles = [];
    private readonly Dictionary<Guid, string> _composerDrafts = [];
    private readonly Dictionary<Guid, List<ChatFileReference>> _fileDrafts = [];
    private readonly Dictionary<Guid, MeetingChatMcpSelection> _mcpDrafts = [];
    private readonly Dictionary<Guid, Guid> _composerUndoIdentities = [];
    private readonly Dictionary<Guid, MeetingChatPendingMutation> _pendingMutations = [];
    private readonly Task _initialization;
    private Guid _untitledComposerUndoIdentity = Guid.NewGuid();
    private Guid _composerEditVersion = Guid.NewGuid();
    private Guid _selectionVersion = Guid.NewGuid();
    private Guid? _activeSessionId;
    private Guid? _activitySessionId;
    private Guid? _turnsSessionId;
    private MeetingChatScope _draftScope = MeetingChatScopePolicy.Empty;
    private bool _draftScopeWasChosen;
    private bool _draftHadExplicitScope;

    // Only the newest history read may publish, so a slow read for an earlier selection never reverts
    // later navigation.
    private int _historyGeneration;
    private Task _historyLoad = Task.CompletedTask;

    // A stop shows at once but is saved in the background. History read before that save still calls the
    // attempt pending, and must not bring it back on screen.
    private readonly HashSet<Guid> _stoppedAttempts = [];
    private Task _stopSave = Task.CompletedTask;

    // A submitted attachment is kept for recovery but not shown as an unsent selection.
    private (Guid RequestId, Guid Key)? _submittedFiles;
    private (Guid RequestId, CancellationTokenSource Cancel)? _filePreparation;

    public MeetingChatCoordinator(MeetingChatStore store, Func<IMeetingTextGenerator> generator, Action<Action>? post = null, MeetingChatServices? services = null)
    {
        _store = store;
        _services = services ?? new MeetingChatServices();
        _engine = new MeetingChatEngine(store, _services);
        _generator = generator;
        _post = post ?? (action => action());
        Reload();
        SourceMutationVersion = Safe(() => store.SourceMutationVersion(), 0L);
        _initialization = InitializeAsync();
        _ = LoadChoicesAsync();
    }

    /// <summary>Raised after any observable state change, on the thread that made it.</summary>
    public event Action? Changed;

    public IReadOnlyList<MeetingChatSession> Sessions { get; private set; } = [];
    public bool HasChatHistory { get; private set; }
    public IReadOnlyList<MeetingChatTurn> Turns { get; private set; } = [];
    public Guid? SelectedSessionId { get; private set; }
    public bool IsLoadingConversation => SelectedSessionId is not null && _turnsSessionId != SelectedSessionId;
    public Guid? ActiveRequestId { get; private set; }
    public Guid? ActiveTurnId { get; private set; }
    public string Phase { get; private set; } = "";
    public List<MeetingChatActivity> Activities { get; private set; } = [];
    public Guid? ActivityTurnId { get; private set; }

    /// <summary>One public provider summary per model request of the activity turn. Display only; never saved.</summary>
    public List<string> ReasoningSummaries { get; private set; } = [];
    public bool ReasoningIsStreaming { get; private set; }

    /// <summary>The answer as written so far. It has not been checked yet, so it is never saved or citable.</summary>
    public string AnswerPreview => TurnControl?.AnswerPreview ?? "";
    public ChatTurnControl? TurnControl { get; private set; }
    public long SourceMutationVersion { get; private set; }
    public IReadOnlyList<MeetingChatSourceChoice> SourceChoices { get; private set; } = [];
    public IReadOnlyList<ChatSkill> Skills => _services.Skills();
    public bool IsUpdatingChat { get; private set; }
    public bool IsPreparingFiles { get; private set; }
    public bool IsBusy => ActiveRequestId is not null;
    /// <summary>The answer being prepared belongs to the conversation on screen.</summary>
    public bool IsSelectionActive => IsBusy && _activeSessionId == SelectedSessionId;
    private bool _savingGuidance;
    public bool CanSteerSelection => ActiveTurnId is not null && _activeSessionId == SelectedSessionId && TurnControl is { Closed: false };

    private string? _errorMessage;
    public string? ErrorMessage { get => _errorMessage; set { _errorMessage = value; Notify(); } }

    public MeetingChatPendingMutation? PendingMutation(Guid sessionId) => _pendingMutations.TryGetValue(sessionId, out var mutation) ? mutation : null;

    public MeetingChatSession? SelectedSession => Sessions.FirstOrDefault(item => item.Id == SelectedSessionId);

    public MeetingChatScope Scope => SelectedSession?.Scope ?? _draftScope;

    /// <summary>
    /// Which saved history the model may look things up in. A chat nobody narrowed may use all of it; one
    /// the user narrowed keeps that scope, and emptying it never widens it again.
    /// </summary>
    public MeetingChatScope LookupScope
    {
        get
        {
            var everything = SelectedSessionId is null ? !_draftHadExplicitScope : SelectedSession is { AllowsRequestedMeetingDiscovery: true };
            return everything && Scope.Equals(MeetingChatScopePolicy.Empty) ? MeetingChatScope.All : Scope;
        }
    }

    /// <summary>A general chat: no meetings attached, and all saved history can be looked up.</summary>
    public bool IsGeneralChat => Scope.Equals(MeetingChatScopePolicy.Empty) && LookupScope.Equals(MeetingChatScope.All);

    private Guid Key => SelectedSessionId ?? Untitled;

    /// <summary>Unsent text per conversation.</summary>
    public string ComposerDraft
    {
        get => _composerDrafts.GetValueOrDefault(Key, "");
        set
        {
            if (ComposerMcp is { InlineStart: not null } selection) SetMcp(Key, selection.AfterEdit(ComposerDraft, value));
            _composerDrafts[Key] = value;
            _composerEditVersion = Guid.NewGuid();
            // Once text is typed, the scope it was typed under stays with it.
            if (SelectedSessionId is null && value.Length > 0 && !_draftScope.Equals(MeetingChatScopePolicy.Empty)) _draftScopeWasChosen = true;
            Notify();
        }
    }

    /// <summary>Typing into an empty draft starts it on the page being viewed.</summary>
    public void EditComposerDraft(string text, MeetingChatScope pageScope)
    {
        if (ComposerDraft.Length == 0 && text.Length > 0) PrepareContextualDraft(pageScope);
        ComposerDraft = text;
    }

    public IReadOnlyList<ChatFileReference> ComposerFiles =>
        _submittedFiles is { } submitted && submitted.Key == Key ? [] : _fileDrafts.GetValueOrDefault(Key) ?? SelectedSession?.FileAttachments ?? [];

    /// <summary>The MCP connection picked for the next message. One message uses it up.</summary>
    public MeetingChatMcpSelection? ComposerMcp { get => _mcpDrafts.GetValueOrDefault(Key); set { SetMcp(Key, value); Notify(); } }

    private void SetMcp(Guid key, MeetingChatMcpSelection? selection)
    {
        if (selection is null) _mcpDrafts.Remove(key); else _mcpDrafts[key] = selection;
    }

    private void ConsumeMcp(Guid key, MeetingChatMcpSelection? used)
    {
        if (used is not null && _mcpDrafts.GetValueOrDefault(key)?.Id == used.Id) _mcpDrafts.Remove(key);
    }

    /// <summary>A change means the editor's undo history must be cleared (chat switch or accepted send).</summary>
    public Guid ComposerUndoIdentity => SelectedSessionId is { } id ? _composerUndoIdentities.GetValueOrDefault(id, id) : _untitledComposerUndoIdentity;

    private async Task InitializeAsync()
    {
        try { await Task.Run(_store.InterruptPendingTurns); await RefreshHistoryAsync(); }
        catch { ErrorMessage = "Could not recover chat history."; }
    }

    private async Task LoadChoicesAsync()
    {
        await _initialization;
        try { SourceChoices = await Task.Run(_store.SourceChoices); Notify(); }
        catch { ErrorMessage = "Could not prepare meeting search. Retry by asking a question."; }
    }

    /// <summary>Returns to the index without discarding per-conversation drafts or stopping a response.</summary>
    public void ShowIndex()
    {
        _selectionVersion = Guid.NewGuid();
        Select(null);
        _errorMessage = null;
        Notify();
    }

    /// <summary>Opening a composer is not a saved conversation. The first send registers it.</summary>
    public void StartDraft(MeetingChatScope? scope = null)
    {
        if (IsBusy || IsUpdatingChat) return;
        _selectionVersion = Guid.NewGuid();
        Select(null);
        _draftScope = scope ?? MeetingChatScopePolicy.Empty;
        _draftHadExplicitScope = _draftScopeWasChosen = scope is not null;
        _fileDrafts.Remove(Untitled);
        _composerDrafts.Remove(Untitled);
        _mcpDrafts.Remove(Untitled);
        _composerEditVersion = Guid.NewGuid();
        _untitledComposerUndoIdentity = Guid.NewGuid();
        _errorMessage = null;
        Notify();
    }

    /// <summary>
    /// Only an unused draft follows the page being viewed. Explicit choices, typed text, attached files and
    /// existing conversations keep their own scope.
    /// </summary>
    public void PrepareContextualDraft(MeetingChatScope scope)
    {
        if (SelectedSessionId is not null || _draftScopeWasChosen || ComposerDraft.Length > 0 || ComposerFiles.Count > 0 || IsBusy || IsUpdatingChat || _draftScope.Equals(scope)) return;
        _draftScope = scope;
        Notify();
    }

    /// <summary>
    /// macOS MuesliController.showMeetingChat(meetingID:): resumes the newest conversation that started on
    /// this meeting and still includes it, or prepares a draft for it. Refused while a response is running.
    /// </summary>
    public bool EnterMeetingChat(string meetingId)
    {
        if (IsBusy || IsUpdatingChat) return false;
        if (Sessions.FirstOrDefault(item => item.AnchorMeetingId == meetingId && item.Scope.Selection is { Kind: MeetingChatSelectionKind.Meetings } selection
            && selection.Ids.Contains(meetingId)) is { } session)
        {
            SelectChat(session.Id);
            return true;
        }
        ShowIndex();
        if (ComposerDraft.Length == 0 && ComposerFiles.Count == 0)
        {
            _draftScope = new MeetingChatScope(MeetingChatSelection.Meetings([meetingId]));
            _draftScopeWasChosen = true;
        }
        Notify();
        return true;
    }

    /// <summary>
    /// Reads history before returning. For construction and deletions, where removed evidence must be gone
    /// before the caller continues; everything else uses <see cref="RefreshHistoryAsync"/>.
    /// </summary>
    public void Reload()
    {
        _historyGeneration++;
        var requested = SelectedSessionId;
        try { Publish(History(requested), requested); }
        catch { FailHistoryLoad(requested); }
    }

    private Task RefreshHistoryAsync()
    {
        var generation = ++_historyGeneration;
        var requested = SelectedSessionId;
        return _historyLoad = LoadAsync();

        async Task LoadAsync()
        {
            (IReadOnlyList<MeetingChatSession>, bool, IReadOnlyList<MeetingChatTurn>)? history = null;
            try
            {
                history = await Task.Run(async () =>
                {
                    if (requested is { } id) await _engine.ValidateFileSourcesAsync(id);
                    return History(requested);
                });
            }
            catch { }
            if (_historyGeneration != generation) return;
            if (history is { } loaded) Publish(loaded, requested);
            else FailHistoryLoad(requested);
        }
    }

    private (IReadOnlyList<MeetingChatSession> Sessions, bool HasHistory, IReadOnlyList<MeetingChatTurn> Turns) History(Guid? selected)
    {
        var sessions = _store.Sessions();
        return (sessions, _store.HasChatHistory(), selected is { } id && sessions.Any(item => item.Id == id) ? _store.Turns(id) : []);
    }

    private void Publish((IReadOnlyList<MeetingChatSession> Sessions, bool HasHistory, IReadOnlyList<MeetingChatTurn> Turns) history, Guid? requested)
    {
        Sessions = history.Sessions;
        HasChatHistory = history.HasHistory;
        foreach (var turn in history.Turns.Where(turn => turn.IsPending && turn.AttemptId is { } attempt && _stoppedAttempts.Contains(attempt)))
            turn.State = MeetingChatTurnState.Stopped;
        var ids = Sessions.Select(item => item.Id).Append(Untitled).ToHashSet();
        foreach (var key in _composerDrafts.Keys.Where(key => !ids.Contains(key)).ToList()) _composerDrafts.Remove(key);
        foreach (var key in _mcpDrafts.Keys.Where(key => !ids.Contains(key)).ToList()) _mcpDrafts.Remove(key);
        if (SelectedSessionId == requested)
        {
            if (_errorMessage == HistoryReadError) _errorMessage = null;
            if (requested is { } id && ids.Contains(id)) { Turns = history.Turns; _turnsSessionId = id; }
            else Select(null);
        }
        Notify();
    }

    private void FailHistoryLoad(Guid? requested)
    {
        // An error from a conversation the user has left must not appear in the new composer.
        if (SelectedSessionId != requested) return;
        _errorMessage = HistoryReadError;
        // The conversation stays selected so opening it again retries.
        if (_turnsSessionId != requested) { Turns = []; _turnsSessionId = requested; }
        Notify();
    }

    private void Select(Guid? id)
    {
        SelectedSessionId = id;
        Turns = [];
        _turnsSessionId = null;
    }

    private async Task<Guid?> CreateChatAsync(MeetingChatScope scope, bool implicitScope = false)
    {
        if (IsUpdatingChat) return null;
        IsUpdatingChat = true;
        var version = _selectionVersion = Guid.NewGuid();
        Notify();
        try
        {
            var expected = _store.SourceMutationVersion();
            await _initialization;
            if (_selectionVersion != version) return null;
            var session = await Task.Run(() => _store.CreateSession(scope, "New chat", expectedSourceVersion: expected, allowsRequestedMeetingDiscovery: implicitScope));
            if (_selectionVersion == version) { ShowCreated(session.Id); _errorMessage = null; }
            await RefreshHistoryAsync();
            return session.Id;
        }
        catch (Exception error) { ErrorMessage = MeetingChatEngine.FailureMessage(error); return null; }
        finally { IsUpdatingChat = false; Notify(); }
    }

    /// <summary>A chat registered moments ago has no turns, so it is shown without a load.</summary>
    private void ShowCreated(Guid id)
    {
        SelectedSessionId = _turnsSessionId = id;
        Turns = [];
    }

    /// <summary>Selection is immediate; the conversation loads in the background.</summary>
    public void SelectChat(Guid id)
    {
        if (PendingMutation(id) == MeetingChatPendingMutation.Deleting) return;
        _selectionVersion = Guid.NewGuid();
        _errorMessage = null;
        if (SelectedSessionId != id) Select(id);
        _ = RefreshHistoryAsync();
        Notify();
    }

    public async Task<bool> SetScopeAsync(MeetingChatScope scope)
    {
        if (!MeetingChatScopePolicy.ValidDates(scope)) { ErrorMessage = MeetingChatScopePolicy.InvalidDatesMessage; return false; }
        if (SelectedSessionId is not { } id)
        {
            if (await CreateChatAsync(scope) is not { } created) return false;
            await AdoptUntitledComposerAsync(created);
            return true;
        }
        if (IsUpdatingChat) return false;
        IsUpdatingChat = true;
        Notify();
        try { await Task.Run(() => _store.UpdateSession(id, null, scope)); await RefreshHistoryAsync(); return true; }
        catch (Exception error) { ErrorMessage = MeetingChatEngine.FailureMessage(error); return false; }
        finally { IsUpdatingChat = false; Notify(); }
    }

    /// <summary>Attached meetings are an explicit scope, never a hint that can widen what is read.</summary>
    public Task<bool> AddMeetingToScopeAsync(string meetingId) => UpdateMeetingAttachmentAsync(meetingId, adding: true);

    public Task<bool> RemoveMeetingFromScopeAsync(string meetingId) => UpdateMeetingAttachmentAsync(meetingId, adding: false);

    private async Task<bool> UpdateMeetingAttachmentAsync(string meetingId, bool adding)
    {
        if (IsBusy || IsUpdatingChat) return false;
        var version = _selectionVersion;
        var attached = Scope.Selection.Kind == MeetingChatSelectionKind.Meetings ? Scope.Selection.Ids.ToList() : [];
        if (!adding && !attached.Remove(meetingId)) return false;
        if (adding && !attached.Contains(meetingId)) attached.Add(meetingId);
        // A chosen meeting must not remain hidden behind an old date filter.
        var scope = adding ? new MeetingChatScope(MeetingChatSelection.Meetings(attached)) : Scope with { Selection = MeetingChatSelection.Meetings(attached) };
        if (!adding && SelectedSessionId is null)
        {
            // Nothing is saved yet, so removing what the page suggested only changes this draft. It is still
            // a choice: taking the last meeting away does not open the rest of the saved history.
            _draftScope = scope;
            _draftScopeWasChosen = _draftHadExplicitScope = true;
            Notify();
            return true;
        }
        if (adding && await SourceAsync(meetingId) is not { HasText: true })
        {
            if (_selectionVersion == version) ErrorMessage = "This meeting is no longer available for chat.";
            return false;
        }
        return _selectionVersion == version && await SetScopeAsync(scope);
    }

    public async Task<bool> ApplyPreparedPromptAsync(MeetingChatPreparedPrompt prompt)
    {
        var editVersion = _composerEditVersion;
        if (!prompt.Scope.Equals(Scope) && !await SetScopeAsync(prompt.Scope)) return false;
        // Text typed while the scope was being saved wins.
        if (_composerEditVersion != editVersion) return false;
        ComposerDraft = prompt.Text;
        return true;
    }

    public async Task AttachFilesAsync(IReadOnlyList<string> paths)
    {
        var existing = ComposerFiles;
        await UpdateFilesAsync(token => ChatFileReader.ReferencesAsync(paths, existing, token));
    }

    public Task RemoveFileAsync(string id)
    {
        var files = ComposerFiles.Where(file => file.Id != id).ToList();
        return UpdateFilesAsync(_ => Task.FromResult(files));
    }

    private async Task UpdateFilesAsync(Func<CancellationToken, Task<List<ChatFileReference>>> read)
    {
        if (IsBusy || IsUpdatingChat || IsPreparingFiles) return;
        var (key, version) = (Key, _selectionVersion);
        IsPreparingFiles = true;
        Notify();
        try
        {
            var files = await Task.Run(() => read(default));
            if (_selectionVersion != version) return;
            if (key != Untitled) await Task.Run(() => _store.SetFileAttachments(key, files));
            if (_selectionVersion != version) return;
            _fileDrafts[key] = files;
            if (key == Untitled && files.Count > 0 && !_draftScope.Equals(MeetingChatScopePolicy.Empty)) _draftScopeWasChosen = true;
            _errorMessage = null;
        }
        catch (Exception error) { if (_selectionVersion == version) _errorMessage = MeetingChatEngine.FailureMessage(error); }
        finally { IsPreparingFiles = false; Notify(); }
    }

    public async Task RenameChatAsync(Guid id, string title)
    {
        if (!_pendingMutations.TryAdd(id, MeetingChatPendingMutation.Renaming)) return;
        CancelTitle(id);
        Notify();
        try { await Task.Run(() => _store.UpdateSession(id, title, null)); await RefreshHistoryAsync(); }
        catch (Exception error) { ErrorMessage = MeetingChatEngine.FailureMessage(error); }
        finally { _pendingMutations.Remove(id); Notify(); }
    }

    /// <summary>
    /// Adds guidance to the answer being written. It is saved before the composer lets go of it, so it is still
    /// there, and is used by Try again, when the answer fails, is stopped or is cut off by a restart.
    /// </summary>
    public async Task<bool> SteerAsync(string text)
    {
        if (_savingGuidance || !CanSteerSelection || TurnControl is not { } control || ActiveTurnId is not { } turnId || !control.Steer(text)) return false;
        var key = Key;
        _savingGuidance = true;
        try
        {
            var updates = control.Updates;
            await Task.Run(() => _store.SaveSteering(turnId, control.AttemptId, updates));
            if (_composerDrafts.GetValueOrDefault(key) == text)
            {
                _composerDrafts.Remove(key);
                // Guidance cannot add a connection to an answer already being written.
                if (_mcpDrafts.GetValueOrDefault(key) is { InlineStart: not null }) _mcpDrafts.Remove(key);
            }
            // The answer may have ended, and the history been read, before the guidance was saved.
            if (ActiveTurnId != turnId) await RefreshHistoryAsync();
        }
        catch (Exception error) { _errorMessage = MeetingChatEngine.FailureMessage(error); }
        finally { _savingGuidance = false; Notify(); }
        return true;
    }

    public async Task SendAsync(string question, bool isDraft = false, int? contextWindowTokens = null)
    {
        if (IsBusy || IsUpdatingChat || IsPreparingFiles) return;
        var files = ComposerFiles;
        var entered = question.Trim();
        question = entered.Length == 0 && files.Count > 0 ? "Describe the attached files." : entered;
        if (question.Length == 0) return;
        if (question.Length > 2_000) { ErrorMessage = MeetingChatException.QuestionTooLong().Message; return; }
        var (scope, lookupScope) = (Scope, LookupScope);
        if (!MeetingChatScopePolicy.ValidDates(scope)) { ErrorMessage = MeetingChatScopePolicy.InvalidDatesMessage; return; }
        var invocation = ChatSkillInvocation.Parse(question, Skills);
        if (invocation is { Skill.RequiresQuery: true, Prompt.Length: 0 }) { ErrorMessage = "Add a topic after the skill tag."; return; }

        var requestId = Guid.NewGuid();
        ActiveRequestId = requestId;
        Phase = "Saving question";
        ActivityTurnId = null;
        ReasoningSummaries = [];
        var submittedDraft = ComposerDraft;
        var selection = ComposerMcp;
        var sessionId = SelectedSessionId;
        _activeSessionId = sessionId;
        if (files.Count > 0) _submittedFiles = (requestId, Key);
        Notify();
        var generator = _generator();
        try
        {
            await _initialization;
            if (ActiveRequestId != requestId) return;
            // Checked before the question is saved: a connection that changed must be picked again, not left out.
            var mcp = await OpenMcpAsync(selection);
            if (ActiveRequestId != requestId) return;
            PreparedChatFiles? prepared = null;
            if (files.Count > 0)
            {
                Phase = "Preparing attachments";
                Notify();
                using var cancel = new CancellationTokenSource();
                _filePreparation = (requestId, cancel);
                try { prepared = await Task.Run(() => _engine.PrepareFilesAsync(files, generator, cancel.Token), cancel.Token); }
                finally { if (_filePreparation?.RequestId == requestId) _filePreparation = null; }
                if (ActiveRequestId != requestId) return;
            }
            if (sessionId is null)
            {
                if (SelectedSessionId is not null) return;
                sessionId = await CreateChatAsync(scope, implicitScope: !_draftHadExplicitScope && scope.Equals(MeetingChatScopePolicy.Empty));
                // The first send turns the untitled composer into this chat, with any edit made meanwhile.
                if (sessionId is { } created) await AdoptUntitledComposerAsync(created);
            }
            if (ActiveRequestId != requestId || sessionId is not { } id) return;
            _activeSessionId = id;
            var turn = await Task.Run(async () =>
            {
                // An answer drawn from a file that has since changed must not pass that file on to this question.
                await _engine.ValidateFileSourcesAsync(id);
                return _store.BeginTurn(id, question, scope, ProviderLabel(generator.Provider), generator.Model, requestId,
                    files, invocation?.Skill.Title, lookupScope);
            });
            if (ActiveRequestId != requestId)
            {
                await Task.Run(() => TrySetState(turn.Id, MeetingChatTurnState.Stopped, null, requestId));
                await RefreshHistoryAsync();
                return;
            }
            // An accepted send is an undo boundary even if the user started a new draft while saving.
            _composerUndoIdentities[id] = Guid.NewGuid();
            if (_composerDrafts.GetValueOrDefault(id) == submittedDraft && submittedDraft.Trim() == entered) _composerDrafts.Remove(id);
            ConsumeMcp(id, selection);
            _fileDrafts[id] = [];
            _errorMessage = null;
            Launch(turn, generator, isDraft, contextWindowTokens, prepared, mcp);
            if (SelectedSessionId == id && Turns.All(item => item.Id != turn.Id)) Turns = [.. Turns, turn];
            Notify();
            // The turn keeps its own references, so follow-ups do not need the files attached again.
            if (files.Count > 0) await Task.Run(() => _store.ConsumeFileAttachments(id, files));
            await RefreshHistoryAsync();
        }
        catch (Exception error) when (ActiveRequestId == requestId) { _errorMessage = MeetingChatEngine.FailureMessage(error); }
        catch { /* Stopped while saving: nothing was sent. */ }
        finally
        {
            if (_submittedFiles?.RequestId == requestId) _submittedFiles = null;
            if (ActiveRequestId == requestId && !_tasks.ContainsKey(requestId)) ClearActive();
            Notify();
        }
    }

    private Task<MeetingChatMcp?> OpenMcpAsync(MeetingChatMcpSelection? selection) => Task.Run(() =>
        selection is null ? null
        : _store.IsPrivate ? throw new McpConnectionException("MCP connections are not available while Privacy is on.")
        : (_services.Mcp ?? throw new McpConnectionException("Unknown MCP connection.")).Open(selection));

    /// <summary>Only the chat actually showing the composer may take its unsent text and files.</summary>
    private async Task AdoptUntitledComposerAsync(Guid sessionId)
    {
        if (SelectedSessionId != sessionId || _composerDrafts.ContainsKey(sessionId)) return;
        if (_composerDrafts.Remove(Untitled, out var draft)) _composerDrafts[sessionId] = draft;
        if (_mcpDrafts.Remove(Untitled, out var mcp)) _mcpDrafts[sessionId] = mcp;
        var files = _fileDrafts.Remove(Untitled, out var attached) ? attached : [];
        if (files.Count > 0) _fileDrafts[sessionId] = files;
        if (_submittedFiles is { } submitted && submitted.Key == Untitled) _submittedFiles = (submitted.RequestId, sessionId);
        _composerUndoIdentities[sessionId] = _untitledComposerUndoIdentity;
        _untitledComposerUndoIdentity = Guid.NewGuid();
        _draftScope = MeetingChatScopePolicy.Empty;
        _draftScopeWasChosen = _draftHadExplicitScope = false;
        Notify();
        if (files.Count > 0) await Task.Run(() => _store.SetFileAttachments(sessionId, files));
    }

    /// <summary>A question can be asked again until a later one is answered; the store enforces the same rule.</summary>
    public bool CanRetry(MeetingChatTurn turn) => turn.State != MeetingChatTurnState.SourceDeleted &&
        !Turns.Any(later => later.Ordinal > turn.Ordinal && later.State == MeetingChatTurnState.Completed);

    public async Task RetryAsync(Guid turnId, int? contextWindowTokens = null)
    {
        if (IsBusy || IsUpdatingChat || Turns.FirstOrDefault(item => item.Id == turnId) is not { } previous) return;
        var reservation = Guid.NewGuid();
        ActiveRequestId = reservation;
        Phase = "Saving question";
        ActivityTurnId = null;
        ReasoningSummaries = [];
        // Permission was for one message, so asking again uses only what is picked now.
        var (key, selection) = (Key, ComposerMcp);
        _activeSessionId = previous.SessionId;
        Notify();
        try
        {
            var generator = _generator();
            var mcp = await OpenMcpAsync(selection);
            if (ActiveRequestId != reservation) return;
            if (await Task.Run(() => _store.RestartTurn(turnId, ProviderLabel(generator.Provider), generator.Model)) is not { } turn) return;
            if (ActiveRequestId != reservation)
            {
                await Task.Run(() => TrySetState(turn.Id, MeetingChatTurnState.Stopped, null, turn.AttemptId));
                await RefreshHistoryAsync();
                return;
            }
            ConsumeMcp(key, selection);
            _errorMessage = null;
            Launch(turn, generator, turn.IsDraft, contextWindowTokens, null, mcp);
            await RefreshHistoryAsync();
        }
        catch (Exception error) { if (ActiveRequestId == reservation) _errorMessage = MeetingChatEngine.FailureMessage(error); }
        finally
        {
            if (ActiveRequestId == reservation) ClearActive();
            Notify();
        }
    }

    private void Launch(MeetingChatTurn turn, IMeetingTextGenerator generator, bool isDraft, int? contextWindowTokens, PreparedChatFiles? prepared, MeetingChatMcp? mcp)
    {
        CancelTitle(turn.SessionId);
        var requestId = turn.AttemptId ?? Guid.NewGuid();
        ActiveRequestId = requestId;
        ActiveTurnId = turn.Id;
        _activeSessionId = turn.SessionId;
        Phase = "Finding meeting context";
        Activities = [];
        ReasoningSummaries = [];
        ReasoningIsStreaming = false;
        ActivityTurnId = turn.Id;
        _activitySessionId = turn.SessionId;
        var control = TurnControl = new ChatTurnControl(requestId, turn.SteeringMessages);
        var cancel = new CancellationTokenSource();
        void OnActive(Action change) => _post(() =>
        {
            if (ActiveRequestId != requestId || cancel.IsCancellationRequested) return;
            change();
            Notify();
        });
        control.Changed += () => OnActive(() => { });
        var progress = new MeetingChatProgress
        {
            Phase = phase => OnActive(() => { ReasoningIsStreaming = false; Phase = phase; }),
            ToolStarted = (title, detail, continues) => OnActive(() =>
            {
                ReasoningIsStreaming = false;
                if (continues && Activities.Count > 0) Activities[^1].State = MeetingChatActivityState.Running;
                else Activities.Add(new MeetingChatActivity(title, detail));
            }),
            ToolFinished = () => OnActive(() => { if (Activities.Count > 0) Activities[^1].State = MeetingChatActivityState.Completed; }),
            ToolOutput = output => OnActive(() => { if (Activities.Count > 0) Activities[^1].Output = output; }),
            ReasoningSummary = async (iteration, summary) =>
            {
                if (cancel.IsCancellationRequested) return;
                // Summaries contain meeting data too. Check for deletions before showing one, even when the
                // screen has not refreshed yet.
                var valid = false;
                try { valid = await _engine.CanPublishAsync(turn); } catch { }
                OnActive(() =>
                {
                    if (!valid) { ReasoningSummaries = []; Stop(); return; }
                    while (ReasoningSummaries.Count <= iteration) ReasoningSummaries.Add("");
                    ReasoningIsStreaming = true;
                    ReasoningSummaries[iteration] = summary;
                    Phase = "Preparing answer";
                });
            }
        };
        _tasks[requestId] = (RunAsync(), cancel);

        async Task RunAsync()
        {
            await Task.Yield();
            try
            {
                var answer = await Task.Run(() => _engine.AnswerAsync(turn, generator, isDraft, progress, control, prepared, contextWindowTokens, mcp, cancel.Token), cancel.Token);
                if (ActiveRequestId == requestId && !answer.InsufficientEvidence) ScheduleTitle(turn, generator);
            }
            catch (Exception error)
            {
                control.ClearPreview();
                if (ActiveRequestId == requestId)
                {
                    var stopped = cancel.IsCancellationRequested;
                    var message = stopped ? null : MeetingChatEngine.FailureMessage(error is OperationCanceledException ? new TimeoutException() : error, ProviderLabel(generator.Provider));
                    if (!stopped) _services.Log?.Invoke($"Chat answer failed. provider={generator.Provider} reason={MeetingChatEngine.FailureCode(error)}");
                    ReasoningIsStreaming = false;
                    foreach (var activity in Activities.Where(item => item.State == MeetingChatActivityState.Running))
                    {
                        activity.State = stopped ? MeetingChatActivityState.Cancelled : MeetingChatActivityState.Failed;
                        activity.Error = message;
                    }
                    await Task.Run(() => TrySetState(turn.Id, stopped ? MeetingChatTurnState.Stopped : MeetingChatTurnState.Failed, message, turn.AttemptId));
                }
            }
            finally
            {
                control.Close();
                // Read before letting go of the turn, so the finished answer replaces the preview in one step.
                await RefreshHistoryAsync();
                _tasks.Remove(requestId);
                if (ActiveRequestId == requestId) ClearActive();
                cancel.Dispose();
                Notify();
            }
        }
    }

    private void ClearActive()
    {
        ActiveRequestId = null;
        ActiveTurnId = null;
        _activeSessionId = null;
        Phase = "";
        ReasoningIsStreaming = false;
    }

    private void ScheduleTitle(MeetingChatTurn turn, IMeetingTextGenerator generator)
    {
        CancelTitle(turn.SessionId);
        var token = Guid.NewGuid();
        var cancel = new CancellationTokenSource();
        _titles[turn.SessionId] = (token, cancel);
        _ = RunTitleAsync();

        async Task RunTitleAsync()
        {
            try
            {
                if (await Task.Run(() => _engine.GenerateTitleAsync(turn, generator, cancel.Token)) && _titles.GetValueOrDefault(turn.SessionId).Token == token)
                    await RefreshHistoryAsync();
            }
            catch (OperationCanceledException) { }
            finally { if (_titles.GetValueOrDefault(turn.SessionId).Token == token) _titles.Remove(turn.SessionId); }
        }
    }

    private void CancelTitle(Guid sessionId) { if (_titles.Remove(sessionId, out var title)) title.Cancel.Cancel(); }

    public void Stop()
    {
        TurnControl?.Close();
        _submittedFiles = null;
        _filePreparation?.Cancel.Cancel();
        _filePreparation = null;
        ActivityTurnId = null;
        ReasoningSummaries = [];
        if (ActiveRequestId is { } id)
        {
            _stoppedAttempts.Add(id);
            if (_tasks.TryGetValue(id, out var task)) task.Cancel.Cancel();
            if (ActiveTurnId is { } turnId)
            {
                if (Turns.FirstOrDefault(item => item.Id == turnId && item.IsPending) is { } turn) turn.State = MeetingChatTurnState.Stopped;
                _stopSave = Task.WhenAll(_stopSave, SaveStoppedAsync(turnId, id));
            }
            ClearActive();
        }
        Notify();

        async Task SaveStoppedAsync(Guid turnId, Guid attemptId)
        {
            await Task.Run(() => TrySetState(turnId, MeetingChatTurnState.Stopped, null, attemptId));
            await RefreshHistoryAsync();
        }
    }

    public bool IsPrivate => _store.IsPrivate;

    public void Close()
    {
        foreach (var sessionId in _titles.Keys.ToList()) CancelTitle(sessionId);
        Stop();
        _ = Task.Run(_store.Dispose);
    }

    public Task DeleteChatAsync(Guid id) => DeleteChatsAsync([id]);

    public async Task DeleteChatsAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0 || ids.Any(_pendingMutations.ContainsKey)) return;
        foreach (var id in ids)
        {
            _pendingMutations[id] = MeetingChatPendingMutation.Deleting;
            CancelTitle(id);
        }
        if (_activitySessionId is { } activity && ids.Contains(activity)) { ActivityTurnId = null; ReasoningSummaries = []; }
        if (_activeSessionId is { } active && ids.Contains(active)) Stop();
        Notify();
        try
        {
            await Task.Run(() => _store.DeleteSessions(ids));
            foreach (var id in ids)
            {
                _composerDrafts.Remove(id);
                _fileDrafts.Remove(id);
                _mcpDrafts.Remove(id);
                _composerUndoIdentities.Remove(id);
            }
            await RefreshHistoryAsync();
        }
        catch (Exception error) { ErrorMessage = MeetingChatEngine.FailureMessage(error); }
        finally
        {
            foreach (var id in ids) _pendingMutations.Remove(id);
            Notify();
        }
    }

    public async Task SaveDraftAsync(Guid turnId, string text)
    {
        try { await Task.Run(() => _store.SaveDraft(turnId, text)); await RefreshHistoryAsync(); }
        catch (Exception error) { ErrorMessage = MeetingChatEngine.FailureMessage(error); }
    }

    public async Task RefreshChoicesAsync()
    {
        try { SourceChoices = await Task.Run(_store.SourceChoices); Notify(); }
        catch (Exception error) { ErrorMessage = MeetingChatEngine.FailureMessage(error); }
    }

    public async Task<MeetingChatSourceSnapshot?> SourceAsync(string meetingId)
    {
        try { return await Task.Run(() => _store.SourceSnapshots(new MeetingChatScope(MeetingChatSelection.Meetings([meetingId]))).FirstOrDefault()); }
        catch { return null; }
    }

    public async Task WaitForIdleAsync()
    {
        await _initialization;
        while (_tasks.Values.FirstOrDefault().Task is { } task) await task;
        await _stopSave;
        for (Task? load = null; load != _historyLoad;) await (load = _historyLoad);
    }

    /// <summary>Called after meetings, dictations or chats change; stops an answer whose sources are gone.</summary>
    public void RefreshForSourceChanges()
    {
        long version;
        try { version = _store.SourceMutationVersion(); } catch { return; }
        if (version == SourceMutationVersion) return;
        SourceMutationVersion = version;
        TurnControl?.ClearPreview();
        // Setup may have started before there is a turn or session ID to check.
        _selectionVersion = Guid.NewGuid();
        if (ActiveRequestId is not null && ActiveTurnId is null) Stop();
        foreach (var sessionId in _titles.Keys.ToList()) CancelTitle(sessionId);
        ActivityTurnId = null;
        ReasoningSummaries = [];
        if (ActiveTurnId is { } turnId && Safe(() => _store.CurrentTurn(turnId), null) is null or { State: MeetingChatTurnState.SourceDeleted }) Stop();
        Reload();
        _ = RefreshChoicesAsync();
    }

    private void TrySetState(Guid turnId, MeetingChatTurnState state, string? error, Guid? attemptId)
    {
        try { _store.SetTurnState(turnId, state, error, attemptId); } catch { }
    }

    public static string ProviderLabel(string provider) => SummaryProviderDisclosure.For(provider).DisplayName;

    private void Notify() => Changed?.Invoke();

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); } catch { return fallback; }
    }
}
