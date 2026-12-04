using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>One question and its answer as the chat page draws it.</summary>
public sealed record MeetingChatTurnItem(
    string Id,
    string Question,
    ChatTurnState State,
    IReadOnlyList<MeetingNoteLine> AnswerLines,
    IReadOnlyList<MeetingChatCitation> Citations,
    string PlainText,
    string StatusText,
    string ProviderLabel)
{
    public bool IsPending => State == ChatTurnState.Pending;
    public bool HasAnswer => State == ChatTurnState.Completed;
    public bool CanRetry => State is ChatTurnState.Failed or ChatTurnState.Stopped;
}

/// <summary>A saved chat in the list on the Chat page.</summary>
public sealed record MeetingChatSessionItem(string Id, string Title, string When);

/// <summary>A meeting a chat reads, or one offered by the meeting picker.</summary>
public sealed record MeetingChatContextItem(string Id, string Title, string When);

/// <summary>A model a provider offers.</summary>
public sealed record MeetingChatModelChoice(string Id, string Label);

/// <summary>
/// A provider in the composer's model menu. <see cref="Models"/> is empty for a provider whose
/// model is typed in Settings.
/// </summary>
public sealed record MeetingChatProviderChoice(
    string Id,
    string Name,
    string Disclosure,
    bool IsCurrent,
    string CurrentModelId,
    IReadOnlyList<MeetingChatModelChoice> Models);

/// <summary>What the Chat page should show when it opens. With neither set it lists the recent chats.</summary>
public sealed record ChatPageRequest(string? MeetingId = null, string? SessionId = null);

/// <summary>
/// The Chat page: saved chats, the meetings the current chat reads, and its conversation. A chat
/// reads only meetings the user put in it by name. It asks the provider chosen for meeting notes;
/// when that is the built-in local notes, which are not a language model, it says so and sends
/// nothing.
/// </summary>
public partial class MeetingChatViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Answers being written, by turn id. It outlives any one page so that leaving Chat while an
    /// answer is on its way neither cancels it nor, on return, mistakes it for one abandoned by an
    /// earlier run of the app.
    /// </summary>
    private static readonly ConcurrentDictionary<string, RunningTurn> Running = new(StringComparer.Ordinal);

    /// <summary>The chat that was showing when the page was last left, so coming back returns to it.</summary>
    private static string? _lastSessionId;

    private readonly WinUiLibraryContext _library;
    private readonly WinUiSettingsContext _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly Dictionary<string, string> _titles = new(StringComparer.Ordinal);
    private string? _sessionId;
    private bool _disposed;

    public MeetingChatViewModel(WinUiLibraryContext library, WinUiSettingsContext settings, IUiDispatcher dispatcher)
    {
        _library = library;
        _settings = settings;
        _dispatcher = dispatcher;
        _settings.Changed += OnSettingsChanged;
        RefreshProvider();
    }

    public ObservableCollection<MeetingChatTurnItem> Turns { get; } = [];

    /// <summary>The meetings the current chat reads. Nothing else in the library is sent.</summary>
    public ObservableCollection<MeetingChatContextItem> ContextMeetings { get; } = [];

    [ObservableProperty] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string PhaseLabel { get; private set; } = "";
    [ObservableProperty] public partial bool CanChat { get; private set; }
    [ObservableProperty] public partial string ProviderLine { get; private set; } = "";
    [ObservableProperty] public partial bool HasTurns { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<MeetingChatSessionItem> Chats { get; private set; } = [];
    [ObservableProperty] public partial string Title { get; private set; } = "New chat";
    [ObservableProperty] public partial string Notice { get; private set; } = "";

    /// <summary>Raised after the turns change, so the page can keep the newest one in view.</summary>
    public event EventHandler? TurnsChanged;

    /// <summary>Raised after the meetings in context change.</summary>
    public event EventHandler? ContextChanged;

    public string? CurrentChatId => _sessionId;
    public bool HasSavedChat => _sessionId is not null;
    public bool ShowsAllChats => _sessionId is null;
    public bool HasChats => Chats.Count > 0;
    public bool HasContext => ContextMeetings.Count > 0;
    public bool HasNotice => Notice.Length > 0;
    public bool ShowProviderNeeded => !CanChat;
    public bool CanSend => CanChat && !IsBusy && HasContext && !string.IsNullOrWhiteSpace(Draft);
    public bool CanAddMeeting => !IsBusy && ContextMeetings.Count < MeetingChatService.MaxMeetings;

    public string EmptyText => HasContext
        ? "Ask a question about the meetings above. Answers cite the transcript and notes, and each citation opens the passage it came from."
        : "Add one or more meetings, then ask a question. Only the meetings you add are read.";

    public void Load(ChatPageRequest? request)
    {
        Notice = "";
        if (request?.MeetingId is { Length: > 0 } meetingId)
        {
            StartDraft([meetingId]);
            return;
        }

        if (request?.SessionId is { } wanted && _library.Chat.Session(wanted) is not null) OpenChat(wanted);
        else StartDraft([]);
    }

    /// <summary>Reopens the chat that was showing when the page was last left, or the list of chats.</summary>
    public void Restore()
    {
        Notice = "";
        if (_lastSessionId is { } last && _library.Chat.Session(last) is not null) OpenChat(last);
        else StartDraft([]);
    }

    /// <summary>Leaves the open chat for the list of recent chats.</summary>
    public void ShowAllChats() => StartDraft([]);

    [RelayCommand]
    private void Send()
    {
        if (!CanSend) return;
        var generator = new SummaryProviderChatGenerator(_settings.Load());
        var turn = _library.Chat.Begin(ContextMeetings.Select(item => item.Id).ToList(), _sessionId, Draft, generator);
        if (turn is null)
        {
            // A meeting went away while the question was being typed. The draft stays.
            DropMissingMeetings();
            Notice = "A meeting in this chat is no longer available, so the question was not sent.";
            return;
        }

        Notice = "";
        _sessionId = turn.SessionId;
        Draft = "";
        Start(turn, generator);
    }

    [RelayCommand]
    private void Retry(string? turnId)
    {
        if (turnId is null || IsBusy || !CanChat) return;
        if (Running.ContainsKey(turnId))
        {
            // The stopped request has not unwound yet; restarting now would let its reply land on the retry.
            Notice = "Still stopping the previous request. Try again in a moment.";
            return;
        }

        Notice = "";
        var generator = new SummaryProviderChatGenerator(_settings.Load());
        if (_library.Chat.Restart(turnId, generator) is { } turn) Start(turn, generator);
        else Reload();
    }

    [RelayCommand]
    private void Stop()
    {
        var pending = Turns.FirstOrDefault(turn => turn.IsPending);
        if (pending is null) return;
        // Saved as stopped first, so the reply cannot be stored even if it lands before the
        // cancellation is seen.
        _library.Chat.Stop(pending.Id);
        if (Running.TryGetValue(pending.Id, out var run)) run.Cancel();
        Reload();
    }

    /// <summary>A blank chat. It is saved when its first question is sent.</summary>
    [RelayCommand]
    private void NewChat() => StartDraft([]);

    public void OpenChat(string sessionId)
    {
        Notice = "";
        _sessionId = sessionId;
        Reload();
        AttachToRunningTurn();
    }

    public void RenameCurrentChat(string title)
    {
        if (_sessionId is null) return;
        _library.Chat.Rename(_sessionId, title);
        Reload();
    }

    /// <summary>Deletes the chat that is showing. The caller confirms first.</summary>
    public void DeleteCurrentChat()
    {
        if (_sessionId is null) return;
        // An answer still being written for it has nowhere to go; the delete also makes its save a no-op.
        foreach (var run in Running.Values.Where(run => run.SessionId == _sessionId)) run.Cancel();
        _library.Chat.DeleteSession(_sessionId);
        StartDraft([]);
    }

    /// <summary>
    /// Every provider that can answer questions. The built-in local notes are left out: they are
    /// not a language model.
    /// </summary>
    public IReadOnlyList<MeetingChatProviderChoice> ProviderChoices()
    {
        var settings = _settings.Load();
        var current = SummaryProviderDisclosure.For(settings.MeetingSummaryProvider).Id;
        return SummaryProviderDisclosure.Available
            .Where(provider => MeetingSummaryService.IsModelProvider(provider.Id))
            .Select(provider =>
            {
                var (models, selected) = provider.Id switch
                {
                    SummaryProviderDisclosure.ChatGpt => (
                        ChatGptResponsesClient.Models.Select(model => new MeetingChatModelChoice(model.Id, model.Label)).ToList(),
                        ChatGptResponsesClient.NormalizeModel(settings.ChatGptModel)),
                    SummaryProviderDisclosure.ClaudeCode => (
                        ClaudeCodeSummarizer.Models.Select(model => new MeetingChatModelChoice(model.Id, model.Label)).ToList(),
                        settings.ClaudeCodeModel ?? ""),
                    SummaryProviderDisclosure.Anthropic => (
                        AnthropicMessagesClient.Models.Select(model => new MeetingChatModelChoice(model.Id, model.Label)).ToList(),
                        AnthropicMessagesClient.NormalizeModel(settings.AnthropicModel)),
                    _ => (new List<MeetingChatModelChoice>(), "")
                };
                // A saved model this build does not list still shows something as selected.
                if (models.Count > 0 && models.All(model => !string.Equals(model.Id, selected, StringComparison.OrdinalIgnoreCase)))
                {
                    selected = models[0].Id;
                }

                return new MeetingChatProviderChoice(
                    provider.Id,
                    provider.DisplayName,
                    SummaryProviderDisclosure.DisclosureFor(
                        provider.Id, settings.OllamaEndpoint, settings.LmStudioEndpoint, settings.CustomLlmEndpoint),
                    provider.Id == current,
                    models.FirstOrDefault(model => string.Equals(model.Id, selected, StringComparison.OrdinalIgnoreCase))?.Id ?? "",
                    models);
            })
            .ToList();
    }

    /// <summary>
    /// Saves the provider, and its model when one was picked, as the choice meeting notes use too.
    /// It applies from the next question; an answer already being written keeps its provider.
    /// </summary>
    public void ChooseProvider(string providerId, string? modelId)
    {
        if (!MeetingSummaryService.IsModelProvider(providerId)) return;
        var settings = _settings.Load() with { MeetingSummaryProvider = providerId };
        if (modelId is not null)
        {
            settings = providerId switch
            {
                SummaryProviderDisclosure.ChatGpt => settings with { ChatGptModel = modelId },
                SummaryProviderDisclosure.ClaudeCode => settings with { ClaudeCodeModel = modelId },
                SummaryProviderDisclosure.Anthropic => settings with { AnthropicModel = modelId },
                _ => settings
            };
        }

        Notice = "";
        _settings.Save(settings);
        RefreshProvider();
    }

    /// <summary>Meetings that can be added, newest first, narrowed by what the user typed.</summary>
    public IReadOnlyList<MeetingChatContextItem> MeetingChoices(string query, int limit = 40)
    {
        query = query.Trim();
        var inContext = ContextMeetings.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        return _library.History.LoadMeetings()
            .Where(meeting => !inContext.Contains(meeting.Id))
            .Where(meeting => query.Length == 0 || DisplayTitle(meeting.Title).Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(meeting => meeting.CreatedAt)
            .Take(limit)
            .Select(ToContextItem)
            .ToList();
    }

    public void AddMeeting(string meetingId)
    {
        if (!CanAddMeeting || ContextMeetings.Any(item => item.Id == meetingId)) return;
        if (_library.FindMeeting(meetingId) is not { } meeting) return;
        var ids = ContextMeetings.Select(item => item.Id).Append(meetingId).ToList();
        if (_sessionId is not null && !_library.Chat.SetMeetings(_sessionId, ids))
        {
            Reload();
            return;
        }

        Notice = "";
        ContextMeetings.Add(ToContextItem(meeting));
        NotifyContext();
    }

    public void RemoveMeeting(string meetingId)
    {
        if (IsBusy || ContextMeetings.FirstOrDefault(item => item.Id == meetingId) is not { } item) return;
        if (_sessionId is not null)
        {
            if (ContextMeetings.Count == 1)
            {
                Notice = "A chat needs at least one meeting. Add another first, or start a new chat.";
                return;
            }

            var ids = ContextMeetings.Where(other => other.Id != meetingId).Select(other => other.Id).ToList();
            if (!_library.Chat.SetMeetings(_sessionId, ids))
            {
                Reload();
                return;
            }
        }

        Notice = "";
        ContextMeetings.Remove(item);
        NotifyContext();
    }

    /// <summary>The title of a meeting an answer cites, or empty when it no longer exists.</summary>
    public string MeetingTitle(string meetingId)
    {
        if (_titles.TryGetValue(meetingId, out var title)) return title;
        title = _library.FindMeeting(meetingId) is { } meeting ? DisplayTitle(meeting.Title) : "";
        _titles[meetingId] = title;
        return title;
    }

    public bool MeetingExists(string meetingId) => _library.FindMeeting(meetingId) is not null;

    public void ReportMeetingGone() => Notice = "That meeting is no longer in the library.";

    private void StartDraft(IReadOnlyList<string> meetingIds)
    {
        _sessionId = null;
        ContextMeetings.Clear();
        foreach (var id in meetingIds)
        {
            if (_library.FindMeeting(id) is { } meeting) ContextMeetings.Add(ToContextItem(meeting));
        }

        Reload();
    }

    private void Start(ChatTurnRecord turn, IChatTextGenerator generator)
    {
        var run = new RunningTurn(turn.SessionId, new CancellationTokenSource());
        Running[turn.Id] = run;
        var chat = _library.Chat;
        run.Task = Task.Run(async () =>
        {
            try
            {
                var progress = new InlineProgress(phase => run.Report(phase));
                await chat.RunAsync(turn, generator, progress, run.Cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // RunAsync saves provider and validation failures itself. Anything else is ours:
                // end the turn so it does not look as if an answer is still coming. The message is
                // the exception type only; it never carries a question, an answer or a transcript.
                chat.Stop(turn.Id);
                new AppLogService().Error($"Meeting chat turn ended unexpectedly: {exception.GetType().Name}");
            }
            finally
            {
                Running.TryRemove(new KeyValuePair<string, RunningTurn>(turn.Id, run));
                run.Cancellation.Dispose();
            }
        });
        Reload();
        AttachToRunningTurn();
    }

    /// <summary>Follows an answer that is being written, whether this page started it or an earlier one did.</summary>
    private void AttachToRunningTurn()
    {
        var pending = Turns.FirstOrDefault(turn => turn.IsPending);
        if (pending is null || !Running.TryGetValue(pending.Id, out var run))
        {
            IsBusy = false;
            PhaseLabel = "";
            return;
        }

        IsBusy = true;
        PhaseLabel = Describe(run.Phase);
        var sessionId = _sessionId;
        // Another chat may be showing by the time this one reports; its label is not ours to change.
        run.PhaseChanged = phase => _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed && IsBusy && sessionId == _sessionId) PhaseLabel = Describe(phase);
        });
        _ = run.Task.ContinueWith(
            _ => _dispatcher.TryEnqueue(() =>
            {
                if (_disposed) return;
                if (sessionId != _sessionId)
                {
                    // The list still moves the answered chat to the top.
                    RefreshChats();
                    return;
                }

                Reload();
                AttachToRunningTurn();
            }),
            TaskScheduler.Default);
    }

    private void Reload()
    {
        if (_disposed) return;
        var chat = _library.Chat;
        var session = _sessionId is null ? null : chat.Session(_sessionId);
        // A chat whose meetings were all deleted is gone; fall back to a blank one instead of showing it.
        if (_sessionId is not null && session is null)
        {
            _sessionId = null;
            ContextMeetings.Clear();
        }

        Turns.Clear();
        if (session is not null)
        {
            SyncContext(session);
            var records = chat.Turns(session.Id);
            var running = records.FirstOrDefault(turn => turn.State == ChatTurnState.Pending && Running.ContainsKey(turn.Id));
            // A pending turn nothing is running belongs to an earlier run of the app.
            if (records.Any(turn => turn.State == ChatTurnState.Pending && turn.Id != running?.Id))
            {
                chat.StopAbandoned(session.Id, running?.Id);
                records = chat.Turns(session.Id);
            }

            foreach (var record in records) Turns.Add(ToItem(record));
        }

        _lastSessionId = _sessionId;
        Title = session is null ? "New chat" : session.Title.Length > 0 ? session.Title : "Chat";
        HasTurns = Turns.Count > 0;
        RefreshChats();
        if (!Turns.Any(turn => turn.IsPending && Running.ContainsKey(turn.Id)))
        {
            IsBusy = false;
            PhaseLabel = "";
        }

        NotifyContext();
        TurnsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshChats()
    {
        Chats = _library.Chat.AllSessions()
            .Select(session => new MeetingChatSessionItem(
                session.Id,
                session.Title.Length > 0 ? session.Title : "Chat",
                session.UpdatedAtUtc.ToLocalTime().ToString("d MMM, h:mm tt")))
            .ToList();
        OnPropertyChanged(nameof(HasChats));
        OnPropertyChanged(nameof(CurrentChatId));
        OnPropertyChanged(nameof(HasSavedChat));
        OnPropertyChanged(nameof(ShowsAllChats));
    }

    /// <summary>The saved chat's meetings are the truth: one deleted elsewhere has already left it.</summary>
    private void SyncContext(ChatSessionRecord session)
    {
        if (ContextMeetings.Select(item => item.Id).Order(StringComparer.Ordinal)
            .SequenceEqual(session.MeetingIds.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            return;
        }

        var kept = ContextMeetings.Where(item => session.MeetingIds.Contains(item.Id)).ToList();
        var added = session.MeetingIds.Where(id => kept.All(item => item.Id != id))
            .Select(id => _library.FindMeeting(id))
            .OfType<PersistedMeeting>()
            .OrderBy(meeting => meeting.CreatedAt)
            .Select(ToContextItem);
        ContextMeetings.Clear();
        foreach (var item in kept.Concat(added)) ContextMeetings.Add(item);
    }

    private void DropMissingMeetings()
    {
        foreach (var item in ContextMeetings.Where(item => _library.FindMeeting(item.Id) is null).ToList())
        {
            ContextMeetings.Remove(item);
        }

        Reload();
    }

    private MeetingChatContextItem ToContextItem(PersistedMeeting meeting)
    {
        var title = DisplayTitle(meeting.Title);
        _titles[meeting.Id] = title;
        return new MeetingChatContextItem(meeting.Id, title, meeting.CreatedAt.ToString("d MMM yyyy"));
    }

    private static string DisplayTitle(string? title) => string.IsNullOrWhiteSpace(title) ? "Untitled meeting" : title.Trim();

    private static MeetingChatTurnItem ToItem(ChatTurnRecord record)
    {
        var citations = MeetingChatAnswerFormatter.DeserializeCitations(record.CitationsJson);
        var status = record.State switch
        {
            ChatTurnState.Failed => MeetingChatService.DescribeFailure(record.ErrorCode),
            ChatTurnState.Stopped => record.ErrorCode == "interrupted"
                ? MeetingChatService.DescribeFailure(record.ErrorCode)
                : "Stopped.",
            ChatTurnState.SourceDeleted => "Answer removed because a source meeting was deleted.",
            _ => ""
        };
        var provider = SummaryProviderDisclosure.For(record.Provider).DisplayName;
        return new MeetingChatTurnItem(
            record.Id,
            record.Question,
            record.State,
            record.State == ChatTurnState.Completed ? MeetingChatAnswerFormatter.ToLines(record.Answer, citations) : [],
            citations,
            record.State == ChatTurnState.Completed ? MeetingChatAnswerFormatter.ToPlainText(record.Answer, citations) : "",
            status,
            record.Model.Length > 0 ? $"{provider} · {record.Model}" : provider);
    }

    private void OnSettingsChanged(object? sender, MuesliSettings settings) =>
        _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed) RefreshProvider();
        });

    private void RefreshProvider()
    {
        var settings = _settings.Load();
        CanChat = SummaryProviderChatGenerator.CanChat(settings);
        if (CanChat)
        {
            var generator = new SummaryProviderChatGenerator(settings);
            var name = SummaryProviderDisclosure.For(generator.ProviderId).DisplayName;
            var model = ProviderChoices().FirstOrDefault(choice => choice.IsCurrent) is { Models.Count: > 0 } choice
                ? choice.Models.First(item => item.Id == choice.CurrentModelId).Label
                : generator.Model;
            ProviderLine = model.Length > 0 ? $"{name} · {model}" : name;
        }
        else
        {
            ProviderLine = "Choose a model";
        }

        NotifyState();
    }

    partial void OnDraftChanged(string value) => NotifyState();
    partial void OnIsBusyChanged(bool value) => NotifyState();
    partial void OnNoticeChanged(string value) => OnPropertyChanged(nameof(HasNotice));

    private void NotifyContext()
    {
        OnPropertyChanged(nameof(HasContext));
        OnPropertyChanged(nameof(EmptyText));
        NotifyState();
        ContextChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanAddMeeting));
        OnPropertyChanged(nameof(ShowProviderNeeded));
        SendCommand.NotifyCanExecuteChanged();
    }

    private static string Describe(MeetingChatPhase phase) => phase switch
    {
        MeetingChatPhase.FindingContext => "Reading the meetings…",
        MeetingChatPhase.WritingAnswer => "Writing answer…",
        MeetingChatPhase.CheckingReferences => "Checking source references…",
        _ => "Correcting the answer…"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        // An answer in flight is left to finish; it is saved by the chat service, not by this page.
    }

    private sealed class RunningTurn(string sessionId, CancellationTokenSource cancellation)
    {
        public string SessionId { get; } = sessionId;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
        public MeetingChatPhase Phase { get; private set; } = MeetingChatPhase.FindingContext;
        public Action<MeetingChatPhase>? PhaseChanged { get; set; }

        public void Report(MeetingChatPhase phase)
        {
            Phase = phase;
            PhaseChanged?.Invoke(phase);
        }

        /// <summary>The run disposes its own token source when it ends, which can race a late cancel.</summary>
        public void Cancel()
        {
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Reports on the calling thread; <see cref="Progress{T}"/> would need a UI context here.</summary>
    private sealed class InlineProgress(Action<MeetingChatPhase> report) : IProgress<MeetingChatPhase>
    {
        public void Report(MeetingChatPhase value) => report(value);
    }
}
