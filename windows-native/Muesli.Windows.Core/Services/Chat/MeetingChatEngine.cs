using System.Net.Http;
using System.Text;
using Muesli.Windows.Services.Mcp;

namespace Muesli.Windows.Services.Chat;

/// <summary>Live progress for one answer; callbacks may arrive off the UI thread.</summary>
public sealed class MeetingChatProgress
{
    public Action<string>? Phase { get; init; }

    /// <summary>A tool started: its title, its detail, and whether it continues the previous one (a further page).</summary>
    public Action<string, string, bool>? ToolStarted { get; init; }
    public Action? ToolFinished { get; init; }
    public Action<string>? ToolOutput { get; init; }

    /// <summary>macOS reasoningSummary(iteration, text): transient display text, never saved.</summary>
    public Func<int, string, Task>? ReasoningSummary { get; init; }
}

/// <summary>What the app supplies to answers: reading images and PDFs, preferences chat may use, and custom skills.</summary>
public sealed class MeetingChatServices
{
    public IChatMediaReader? Media { get; init; }

    /// <summary>Runs one settings request. The app decides the thread, since saving notifies its screens.</summary>
    public Func<ChatSettingsCall, CancellationToken, Task<string>>? Settings { get; init; }

    /// <summary>MCP connections the user may pick for a message. Null where the app offers none.</summary>
    public McpConnections? Mcp { get; init; }
    public Func<IReadOnlyList<ChatSkill>> Skills { get; init; } = () => ChatSkill.Catalog([]);

    /// <summary>Receives a line about a failed answer: provider and reason code, never any text.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// Port of the macOS MeetingChatWorker and the answer body of MeetingChatCoordinator.launch (e4a58e1).
/// UI state (selection, composer drafts) stays with the coordinator.
/// </summary>
public sealed class MeetingChatEngine(MeetingChatStore store, MeetingChatServices? services = null)
{
    private readonly MeetingChatServices _services = services ?? new();
    private readonly Dictionary<string, (DateTime, long)> _validatedFiles = [];
    private (Guid TurnId, long SourceVersion)? _summaryValidation;

    public MeetingChatStore Store => store;

    /// <summary>
    /// Scrubs answers whose attached original changed or disappeared. A file already checked is hashed
    /// again only when its size or time changed, or when <paramref name="force"/> asks for it.
    /// </summary>
    public async Task ValidateFileSourcesAsync(Guid sessionId, bool force = false, CancellationToken cancellationToken = default)
    {
        var files = store.Turns(sessionId).Where(turn => turn.State != MeetingChatTurnState.SourceDeleted)
            .SelectMany(turn => turn.FileDependencies ?? turn.FileAttachments ?? []).DistinctBy(file => file.Id).ToList();
        var invalid = new HashSet<string>();
        foreach (var file in files)
        {
            var info = new FileInfo(file.Path);
            var stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
            lock (_validatedFiles)
                if (!force && stamp != default && _validatedFiles.GetValueOrDefault(file.Id) == stamp) continue;
            try
            {
                await ChatFileReader.ValidateAsync([file], cancellationToken);
                lock (_validatedFiles) _validatedFiles[file.Id] = stamp;
            }
            catch (ChatFileException) { invalid.Add(file.Id); }
        }
        if (invalid.Count > 0) store.InvalidateFileSources(sessionId, invalid);
    }

    public Task<PreparedChatFiles> PrepareFilesAsync(IReadOnlyList<ChatFileReference> files, IMeetingTextGenerator generator, CancellationToken cancellationToken) =>
        ChatFileReader.PrepareAsync(files, generator.SupportsImages, _services.Media, cancellationToken);

    public (MeetingChatEvidence Evidence, IReadOnlyList<MeetingChatTurn> History) Evidence(MeetingChatTurn turn, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (turn.FileDependencies is { Count: > 0 } && (store.CurrentTurn(turn.Id) is not { IsPending: true } current || current.AttemptId != turn.AttemptId))
            throw ChatFileException.Unavailable();
        var (history, dependencies) = store.HistoryContext(turn, cancellationToken: cancellationToken);
        var selection = turn.Scope.Selection;
        var explicitlyEmpty = selection is { Kind: MeetingChatSelectionKind.Meetings, Ids.Count: 0 };
        var attached = selection is { Kind: MeetingChatSelectionKind.Meetings, Ids.Count: > 0 };
        // Only meetings the user attached to a fresh question are read up front. Everything else starts
        // empty and the model looks up what it needs, so an ordinary question sends no saved history.
        if (!attached || turn.SkillTitle is not null || history.Count > 0 || turn.FileAttachments is { Count: > 0 })
        {
            var eligible = explicitlyEmpty ? 0 : store.SourceChoices().Count(source => InScope(source, turn.Scope));
            store.AttachEvidence(turn.Id, dependencies, turn.AttemptId);
            return (new MeetingChatEvidence(turn.Scope, [], dependencies, new MeetingChatCoverage(eligible, 0, false), new MeetingChatRetrievalMetrics()), history);
        }
        var evidence = store.Retrieve(turn.Question, turn.Scope, history.Select(item => item.Question).ToList(), includeScopeContext: true, cancellationToken: cancellationToken);
        store.AttachEvidence(turn.Id, evidence.Dependencies, turn.AttemptId);
        return (evidence, history);
    }

    /// <summary>Runs one meeting tool inside the scope this turn was sent with.</summary>
    public (MeetingChatEvidence Evidence, int NextSourceKey, int IncomingCount, int? NextPage, bool Exhausted) Execute(
        MeetingChatToolCall call, MeetingChatTurn turn, MeetingChatEvidence evidence, int nextSourceKey, bool native = false,
        int? pageTokens = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!store.DependenciesAreCurrent(evidence.Dependencies)) throw MeetingChatException.SourceChanged();
        var searchScope = turn.SkillRecentMeetingScope ?? turn.Scope;
        IReadOnlyList<MeetingChatPassage> incoming;
        var eligibleCount = evidence.Coverage.EligibleMeetingCount;
        var incomingIsPartialRecap = false;
        int? nextPage = null;
        switch (call)
        {
            case MeetingChatToolCall.FindMeetings find:
            {
                if (find.Query.Intersecting(searchScope) is not { } range) return (evidence, nextSourceKey, 0, null, false);
                (incoming, incomingIsPartialRecap) = store.DiscoverMeetings(range, find.Query.Title, find.Query.Limit, DateTimeOffset.UtcNow);
                eligibleCount = Math.Max(eligibleCount, incoming.Count);
                break;
            }
            case MeetingChatToolCall.Search search:
            {
                var permitted = searchScope;
                List<MeetingChatDependency> filtered = [];
                if (search.Filter is { } filter)
                {
                    if (filter.Intersecting(permitted) is not { } range) return (evidence, nextSourceKey, 0, null, false);
                    permitted = range;
                    if (filter.RestrictToLatest || filter.Title.Length > 0)
                    {
                        var (matches, hasMore) = store.DiscoverMeetings(range, filter.Title, filter.Limit, DateTimeOffset.UtcNow);
                        permitted = range with { Selection = MeetingChatSelection.Meetings(matches.Select(match => match.MeetingId)) };
                        filtered = matches.Select(match => new MeetingChatDependency(match.MeetingId, match.Revision)).ToList();
                        incomingIsPartialRecap = hasMore;
                    }
                }
                var searched = store.Retrieve(search.Query, permitted, cancellationToken: cancellationToken);
                if (!store.DependenciesAreCurrent(filtered)) throw MeetingChatException.SourceChanged();
                eligibleCount = searched.Coverage.EligibleMeetingCount;
                incoming = searched.Passages;
                incomingIsPartialRecap |= searched.Coverage.IsPartialRecap;
                break;
            }
            case MeetingChatToolCall.Browse:
            {
                var browsed = store.Retrieve(turn.Question, store.PermitsLibrary(turn.SessionId) ? searchScope : turn.Scope, broadRecap: true, cancellationToken: cancellationToken);
                eligibleCount = browsed.Coverage.EligibleMeetingCount;
                incoming = browsed.Passages;
                incomingIsPartialRecap = browsed.Coverage.IsPartialRecap;
                break;
            }
            case MeetingChatToolCall.Read read:
            {
                // The capability is an issued source marker, never a model-supplied meeting ID.
                var passage = evidence.Passages.FirstOrDefault(p => p.SourceKey == read.Source);
                if (passage is null || ScopedSource(passage.MeetingId, searchScope) is not { } snapshot || snapshot.Revision != passage.Revision)
                    throw MeetingChatException.SourceChanged();
                if (passage.Kind == MeetingChatSourceKind.Title)
                {
                    incoming = MeetingChatPassages.Extract(snapshot).Take(4).ToList();
                    break;
                }
                var sameKind = MeetingChatPassages.Extract(snapshot).Where(p => p.Kind == passage.Kind).ToList();
                var index = sameKind.FindIndex(p => p.Id == passage.Id);
                if (index < 0) throw MeetingChatException.SourceChanged();
                var from = Math.Max(0, index - 2);
                incoming = sameKind.GetRange(from, Math.Min(sameKind.Count - 1, index + 2) - from + 1);
                break;
            }
            case MeetingChatToolCall.ReadMeeting meeting:
            {
                var issued = evidence.Passages.Any(p => p.MeetingId == meeting.Id);
                var source = ScopedSource(meeting.Id, issued || store.PermitsLibrary(turn.SessionId) ? searchScope : turn.Scope) ?? throw MeetingChatException.SourceChanged();
                (incoming, nextPage) = MeetingPage(source, meeting.Page, native ? 40_000 : 6_000, native ? null : pageTokens, cancellationToken);
                incomingIsPartialRecap = nextPage is not null || meeting.Page > 0;
                break;
            }
            // Settings, history, skills and documents have their own readers.
            default: throw MeetingChatException.InvalidResponse();
        }
        var selected = new List<MeetingChatPassage>();
        var seen = new HashSet<string>();
        var bytes = 0;
        var nextKey = nextSourceKey;
        var omittedForBudget = false;
        // An empty refinement does not erase evidence already gathered.
        foreach (var candidate in incoming.Concat(evidence.Passages))
        {
            if (!seen.Add(candidate.Id)) continue;
            var existing = evidence.Passages.FirstOrDefault(p => p.Id == candidate.Id);
            var keyed = candidate with { SourceKey = existing?.SourceKey ?? $"S{nextKey}" };
            var size = MeetingChatPassages.PromptByteCount(keyed);
            if (bytes + size > (native ? 200_000 : 10_000))
            {
                // A native tool result must never quietly discard earlier pages or claim to have read
                // a full page that the model cannot see. Differs from macOS, which fails the whole answer.
                if (native) return (evidence, nextSourceKey, 0, null, true);
                omittedForBudget = true;
                continue;
            }
            if (existing is null) nextKey++;
            bytes += size;
            selected.Add(keyed);
        }
        var result = evidence with
        {
            Passages = selected,
            Dependencies = evidence.Dependencies.Concat(selected.Select(p => new MeetingChatDependency(p.MeetingId, p.Revision))).Distinct().ToList(),
            // A focused search need not match every eligible meeting. Preserve the retriever's
            // completeness assessment and record actual packet eviction.
            Coverage = new MeetingChatCoverage(eligibleCount, selected.Select(p => p.MeetingId).Distinct().Count(),
                evidence.Coverage.IsPartialRecap || incomingIsPartialRecap || omittedForBudget)
        };
        // Attach before the next network call so deletion invalidates every source already disclosed.
        store.AttachEvidence(turn.Id, result.Dependencies, turn.AttemptId);
        return (result, nextKey, incoming.Count, nextPage, false);
    }

    private MeetingChatSourceSnapshot? ScopedSource(string id, MeetingChatScope scope)
    {
        if (scope.Selection.Kind == MeetingChatSelectionKind.Meetings && !scope.Selection.Ids.Contains(id)) return null;
        var single = new MeetingChatScope(MeetingChatSelection.Meetings([id]), scope.StartDate, scope.EndDateExclusive);
        var snapshot = store.SourceSnapshots(single).FirstOrDefault();
        if (snapshot is null) return null;
        if (scope.Selection.Kind == MeetingChatSelectionKind.Folder && snapshot.FolderId != scope.Selection.FolderId) return null;
        return snapshot;
    }

    /// <summary>Stable pages cover every source kind in original order with exact ranges. Page boundaries
    /// reserve room for issued source markers before serialization. A model with a small context gets smaller pages,
    /// by <paramref name="tokenLimit"/>, but never less than one passage.</summary>
    public static (IReadOnlyList<MeetingChatPassage> Passages, int? NextPage) MeetingPage(MeetingChatSourceSnapshot source, int page,
        int byteLimit = 40_000, int? tokenLimit = null, CancellationToken cancellationToken = default)
    {
        if (page is < 0 or >= 10_000) throw MeetingChatException.InvalidResponse();
        var currentPage = 0;
        var selected = new List<MeetingChatPassage>();
        var bytes = 0;
        var tokens = 0;
        foreach (var passage in MeetingChatPassages.Extract(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var size = MeetingChatPassages.PromptByteCount(passage) + 16;
            if (size > byteLimit) throw MeetingChatException.PromptTooLarge();
            var cost = tokenLimit is null ? 0 : MeetingChatPassages.PromptTokens(passage);
            if (bytes + size > byteLimit || bytes > 0 && tokens + cost > tokenLimit)
            {
                if (currentPage == page) return (selected, page + 1);
                currentPage++;
                bytes = tokens = 0;
            }
            if (currentPage == page) selected.Add(passage);
            bytes += size;
            tokens += cost;
        }
        if (currentPage != page) throw MeetingChatException.InvalidResponse();
        return (selected, null);
    }

    /// <summary>Whether this attempt still owns its turn and everything it has read still exists unchanged.</summary>
    public async Task<bool> CanPublishAsync(MeetingChatTurn turn, CancellationToken cancellationToken = default)
    {
        if (turn.FileDependencies is { Count: > 0 }) await ValidateFileSourcesAsync(turn.SessionId, cancellationToken: cancellationToken);
        if (store.CurrentTurn(turn.Id) is not { IsPending: true } current || current.AttemptId != turn.AttemptId) return false;
        var version = store.SourceMutationVersion();
        if (_summaryValidation == (turn.Id, version)) return true;
        if (!store.DependenciesAreCurrent(store.Dependencies(turn.Id))) return false;
        _summaryValidation = (turn.Id, version);
        return true;
    }

    /// <summary>The body of macOS MeetingChatCoordinator.launch: files, memory, tool loop, atomic finish.</summary>
    public async Task<MeetingChatAnswer> AnswerAsync(MeetingChatTurn turn, IMeetingTextGenerator generator, bool isDraft,
        MeetingChatProgress? progress = null, ChatTurnControl? control = null, PreparedChatFiles? prepared = null,
        int? contextWindowTokens = null, MeetingChatMcp? mcp = null, CancellationToken cancellationToken = default)
    {
        // One connection per attempt: a local server ends with the answer that used it.
        await using var connection = mcp;

        async Task ValidateAsync(CancellationToken token)
        {
            if (!await CanPublishAsync(turn, token)) throw MeetingChatException.SourceChanged();
        }

        progress?.Phase?.Invoke("Checking model capabilities");
        generator = await generator.PrepareForChatAsync(cancellationToken);
        var native = generator.SupportsNativeTools;
        var budget = new MeetingChatContextBudget(generator.Provider, native, generator.ChatContextTokens ?? contextWindowTokens);
        if (prepared is null && turn.FileAttachments is { Count: > 0 } files)
        {
            progress?.Phase?.Invoke("Preparing attachments");
            prepared = await PrepareFilesAsync(files, generator, cancellationToken);
        }
        await ValidateFileSourcesAsync(turn.SessionId, cancellationToken: cancellationToken);
        // Files from earlier turns this answer builds on stay readable without attaching them again. This turn's
        // own images are supplied with the question; earlier ones only when the model asks, so a provider that
        // cannot see images still answers.
        var own = (turn.FileAttachments ?? []).Select(file => file.Id).ToHashSet();
        var canView = generator.SupportsImages && _services.Media is not null;
        var attachments = (prepared ?? PreparedChatFiles.Empty) with
        {
            Documents = (turn.FileDependencies ?? turn.FileAttachments ?? []).Where(file => file.Kind != ChatFileKind.Image || canView && !own.Contains(file.Id)).ToList()
        };
        var documentTools = new ChatDocumentTools(attachments.Documents, generator.SupportsImages, _services.Media, budget.MaximumInputTokens * 3 / 4);

        progress?.Phase?.Invoke("Finding meeting context");
        var (evidence, history) = Evidence(turn, cancellationToken);
        var saved = store.RollingSummary(turn);
        var plan = budget.PlanHistory(history, saved?.ThroughOrdinal);
        var rollingSummary = saved?.Text;
        if (plan.OlderTurns.Count > 0 || (rollingSummary is not null && MeetingChatContextBudget.EstimateTokens(rollingSummary) > budget.SummaryTokens))
        {
            progress?.Phase?.Invoke("Updating conversation memory");
            rollingSummary = await budget.SummarizeAsync(plan.OlderTurns, rollingSummary, generator, ValidateAsync, cancellationToken);
            var through = plan.OlderTurns.Count > 0 ? plan.OlderTurns[^1].Ordinal : saved?.ThroughOrdinal ?? -1;
            if (!store.SaveRollingSummary(rollingSummary, history.Where(item => item.Ordinal <= through).ToList(), turn))
                throw MeetingChatException.SourceChanged();
        }
        cancellationToken.ThrowIfCancellationRequested();

        var catalog = _services.Skills();
        var skill = turn.SkillTitle is null ? null : ChatSkillInvocation.Parse(turn.Question, catalog)?.Skill ?? throw new ChatSkillException();
        var recentScope = turn.SkillRecentMeetingScope ?? turn.Scope;
        // Checked again here: the stored conversation decides whether saved history may be read, not the request.
        var general = turn.Scope.Equals(MeetingChatScopePolicy.Empty) && turn.SkillRecentMeetingScope?.Selection.Kind == MeetingChatSelectionKind.All
            && store.PermitsLibrary(turn.SessionId);
        var library = general ? new ChatLibraryTools(turn, store) : null;
        var nextSourceKey = evidence.Passages.Select(p => int.TryParse(p.SourceKey.AsSpan(1), out var key) ? key : 0).DefaultIfEmpty(0).Max() + 1;
        string? lastHistoryCursor = null;
        var historyPages = 0;
        // Settings the user said no to during this answer. The model cannot make Muesli ask about them again.
        var declined = new HashSet<string>();

        async Task<MeetingChatToolResult> RunToolAsync(MeetingChatToolCall call, MeetingChatEvidence current, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            switch (call)
            {
                case MeetingChatToolCall.Settings settings when _services.Settings is { } run:
                {
                    await ValidateAsync(token);
                    var id = ChatSettingsCatalog.Id(settings.Call.Key);
                    var output = await run(settings.Call with { MayAsk = id is null || !declined.Contains(id) }, token);
                    if (id is not null && MeetingNativeToolTransport.Str(MeetingNativeToolTransport.ParseObject(output)?["outcome"]) == "denied") declined.Add(id);
                    return new MeetingChatToolResult(current) { DocumentOutput = output, HasSettingsContext = true };
                }
                case MeetingChatToolCall.Library read when library is not null:
                {
                    var result = await Task.Run(() => library.Execute(read.Call, current, token), token);
                    lastHistoryCursor = result.NextHistoryCursor;
                    if (result.ActivitySummary is { } summary) progress?.ToolOutput?.Invoke((historyPages > 1 ? $"Page {historyPages} · " : "") + summary);
                    return result;
                }
                case MeetingChatToolCall.ReadSkill read:
                    return new MeetingChatToolResult(current) { DocumentOutput = catalog.FirstOrDefault(item => item.Id == read.Id)?.Instructions ?? throw new ChatSkillException() };
                case MeetingChatToolCall.Document document:
                {
                    var (output, images) = await documentTools.ExecuteAsync(document.Request, token);
                    progress?.ToolOutput?.Invoke("Attachment content returned");
                    return new MeetingChatToolResult(current) { DocumentOutput = output, Images = images };
                }
                case MeetingChatToolCall.Mcp request when mcp is not null:
                {
                    // Deleting a source or stopping the answer must end what it may still send.
                    await ValidateAsync(token);
                    var result = await mcp.ExecuteAsync(request, current, token);
                    await ValidateAsync(token);
                    if (request.Arguments is not null) progress?.ToolOutput?.Invoke(result.ToolError ?? $"{Encoding.UTF8.GetByteCount(result.DocumentOutput!):N0} bytes returned");
                    return result;
                }
                case MeetingChatToolCall.Settings or MeetingChatToolCall.Library or MeetingChatToolCall.Mcp: throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
                default:
                {
                    var (result, next, count, nextPage, exhausted) = await Task.Run(() => Execute(call, turn, current, nextSourceKey, native, budget.MaximumInputTokens / 4, token), token);
                    nextSourceKey = next;
                    if (exhausted)
                    {
                        progress?.ToolOutput?.Invoke("Not read. This answer already holds as much meeting text as it can.");
                        return new MeetingChatToolResult(result) { Exhausted = true };
                    }
                    progress?.ToolOutput?.Invoke($"{count} passages returned · {result.Coverage.EvidenceMeetingCount} meetings in the current source packet");
                    return new MeetingChatToolResult(result, count, nextPage);
                }
            }
        }

        progress?.Phase?.Invoke("Writing answer");
        var (answer, finalEvidence) = await MeetingChatClient.RunAsync(new MeetingChatRun
        {
            Question = turn.Question,
            Evidence = evidence,
            Generator = generator,
            Execute = RunToolAsync,
            History = plan.RecentTurns,
            RollingSummary = rollingSummary,
            Budget = budget,
            Attachments = attachments,
            Skill = skill,
            SkillCatalog = catalog,
            Discovery = !recentScope.Equals(MeetingChatScopePolicy.Empty),
            Library = general,
            Settings = _services.Settings is not null,
            Mcp = mcp,
            ValidateContext = ValidateAsync,
            Control = control,
            Progress = progress?.Phase,
            ReasoningSummary = progress?.ReasoningSummary,
            Activity = (call, completed) =>
            {
                if (completed)
                {
                    progress?.ToolFinished?.Invoke();
                    progress?.Phase?.Invoke("Writing answer");
                    return;
                }
                var detail = call is MeetingChatToolCall.Document document
                    ? (attachments.Documents.FirstOrDefault(file => file.Id == document.Request.FileId)?.Name ?? "Attachment") + " · " + document.Request.Detail : call.Detail;
                // Further pages of one search are one activity.
                var continues = call is MeetingChatToolCall.Library { Call: ChatLibraryCall.More more } && more.Cursor == lastHistoryCursor;
                historyPages = continues ? historyPages + 1 : 1;
                lastHistoryCursor = null;
                var title = call.ActivityTitle;
                if (call is MeetingChatToolCall.Mcp request && mcp is not null) (title, detail) = mcp.Activity(request);
                progress?.ToolStarted?.Invoke(title, detail, continues);
                progress?.Phase?.Invoke(title);
            }
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await ValidateFileSourcesAsync(turn.SessionId, force: true, cancellationToken);
        if (!store.FinishTurn(turn.Id, answer.Markdown, answer.Citations, finalEvidence.Dependencies, answer.Coverage, isDraft, turn.AttemptId, control?.Updates))
            throw MeetingChatException.SourceChanged();
        return answer;
    }

    public (string Question, string Answer)? TitleContext(MeetingChatTurn turn)
    {
        var session = store.Sessions().FirstOrDefault(item => item.Id == turn.SessionId);
        if (session is not { TitleIsAutomatic: true, GeneratedTitleTurnId: null } || !session.Scope.Equals(turn.ComposerScopeAtSend ?? turn.Scope)
            || turn.Ordinal < session.ContextStartOrdinal) return null;
        var latest = store.Turns(turn.SessionId).LastOrDefault();
        if (latest is null || latest.Id != turn.Id || latest.AttemptId != turn.AttemptId || latest.State != MeetingChatTurnState.Completed
            || latest.OriginalAnswer is not { } answer || !store.DependenciesAreCurrent(store.Dependencies(turn.Id))) return null;
        return (latest.Question, answer);
    }

    /// <summary>A title is optional metadata: any failure keeps the provisional title.</summary>
    public async Task<bool> GenerateTitleAsync(MeetingChatTurn turn, IMeetingTextGenerator generator, CancellationToken cancellationToken = default)
    {
        try
        {
            await ValidateFileSourcesAsync(turn.SessionId, cancellationToken: cancellationToken);
            if (TitleContext(turn) is not { } exchange || turn.AttemptId is not { } attemptId) return false;
            var raw = await generator.GenerateTitleAsync(MeetingChatClient.ConversationTitleRequest(exchange.Question, exchange.Answer), cancellationToken);
            return raw is not null && MeetingChatClient.ValidatedConversationTitle(raw) is { } title && store.UpdateTitleIfAutomatic(turn.Id, attemptId, title);
        }
        catch (Exception error) when (error is not OperationCanceledException) { return false; }
    }

    /// <summary>Why an answer failed, for the log. Exception messages are left out: a provider may quote the request.</summary>
    public static string FailureCode(Exception error) => error switch
    {
        MeetingChatHarnessException harness => harness.Issue.ToString(),
        SummaryProviderException provider => provider.SafeReason,
        _ => error.GetType().Name
    };

    public static string FailureMessage(Exception error, string provider = "Meeting AI") => error switch
    {
        MeetingChatException or MeetingChatHarnessException or MeetingNativeToolTransportException or ChatFileException or ChatSkillException or McpConnectionException => error.Message,
        MeetingChatContextBudget.SummaryException => "Could not fit conversation memory into this model’s context budget. Try again or choose a model with a larger context window. Your conversation is still saved.",
        SummaryProviderException { SafeReason: "missing-connection" or "missing-key" or "unsupported-provider" } => "Configure your meeting AI connection and model in Settings.",
        SummaryProviderException { SafeReason: "not-signed-in" } => "Your ChatGPT connection needs attention. Sign in again in AI Settings, then retry.",
        SummaryProviderException { SafeReason: "empty-response" } => $"{provider} returned an empty or incomplete response. Please retry.",
        SummaryProviderException { SafeReason: var reason } when reason.StartsWith("http-", StringComparison.Ordinal) && int.TryParse(reason[5..], out var status) => status switch
        {
            401 or 403 => $"{provider} could not authorize this request. Check your connection in AI Settings, then retry.",
            429 => $"{provider} has reached a usage or rate limit. Wait and retry, or choose another provider in AI Settings.",
            400 or 404 or 422 => $"{provider} rejected this request. Check the selected model and reasoning level in AI Settings, then retry.",
            >= 500 and <= 599 => $"{provider} is temporarily unavailable. Please retry shortly.",
            _ => $"{provider} could not complete this request (HTTP {status}). Please retry or check AI Settings."
        },
        HttpRequestException => $"Could not connect to {provider}. Check your connection and retry.",
        TimeoutException => $"The {provider} connection timed out. Please retry.",
        _ => $"{provider} request failed. Please retry or check your connection settings."
    };

    private static bool InScope(MeetingChatSourceChoice source, MeetingChatScope scope)
    {
        var selection = scope.Selection;
        if (selection.Kind == MeetingChatSelectionKind.Folder && source.FolderId != selection.FolderId) return false;
        if (selection.Kind == MeetingChatSelectionKind.Meetings && !selection.Ids.Contains(source.Id)) return false;
        return (scope.StartDate is not { } start || source.StartDate >= start) && (scope.EndDateExclusive is not { } end || source.StartDate < end);
    }
}
