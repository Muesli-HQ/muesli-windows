using Muesli.Windows.Services.Library;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Services.Chat;

/// <summary>
/// The model behind a chat. Text in, text out, with no fallback of its own: a failure is an
/// exception, never a quieter answer from somewhere else.
/// </summary>
public interface IChatTextGenerator
{
    /// <summary>The provider id from <see cref="SummaryProviderDisclosure"/>.</summary>
    string ProviderId { get; }

    string Model { get; }

    /// <summary>How many characters of meeting text one request may carry for this model.</summary>
    int EvidenceBudgetChars { get; }

    Task<string> GenerateAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken);
}

/// <summary>
/// Chat uses the provider chosen for meeting notes, with its model, credentials and sign-in. It
/// adds none of its own.
/// </summary>
public sealed class SummaryProviderChatGenerator(MuesliSettings settings, HttpClient? httpClient = null) : IChatTextGenerator
{
    public const int MaxOutputTokens = 4000;

    private static readonly TimeSpan ClaudeCodeTimeout = TimeSpan.FromSeconds(300);

    public string ProviderId { get; } = SummaryProviderDisclosure.For(settings.MeetingSummaryProvider).Id;

    /// <summary>True when the notes provider is a language model. The built-in local notes are not.</summary>
    public static bool CanChat(MuesliSettings settings) =>
        MeetingSummaryService.IsModelProvider(settings.MeetingSummaryProvider);

    public string Model => ProviderId switch
    {
        SummaryProviderDisclosure.ChatGpt => ChatGptResponsesClient.NormalizeModel(settings.ChatGptModel),
        SummaryProviderDisclosure.ClaudeCode => string.IsNullOrWhiteSpace(settings.ClaudeCodeModel)
            ? "Claude Code default"
            : settings.ClaudeCodeModel.Trim(),
        SummaryProviderDisclosure.OpenAI => string.IsNullOrWhiteSpace(settings.OpenAIModel) ? "gpt-5.4-mini" : settings.OpenAIModel.Trim(),
        SummaryProviderDisclosure.Anthropic => settings.AnthropicModel?.Trim() ?? "",
        SummaryProviderDisclosure.OpenRouter => string.IsNullOrWhiteSpace(settings.OpenRouterModel)
            ? "stepfun/step-3.5-flash:free"
            : settings.OpenRouterModel.Trim(),
        SummaryProviderDisclosure.Ollama => string.IsNullOrWhiteSpace(settings.OllamaModel) ? "llama3.1:8b" : settings.OllamaModel.Trim(),
        SummaryProviderDisclosure.LmStudio => settings.LmStudioModel?.Trim() ?? "",
        SummaryProviderDisclosure.CustomLlm => settings.CustomLlmModel?.Trim() ?? "",
        _ => ""
    };

    // Working limits, not the models' advertised context sizes. The hosted first-party models take
    // an hour-long meeting whole; a model reached through a router or a local server may be small,
    // and a request it cannot hold fails outright, so those get the passages that match instead.
    public int EvidenceBudgetChars => ProviderId switch
    {
        SummaryProviderDisclosure.ChatGpt or SummaryProviderDisclosure.ClaudeCode or
            SummaryProviderDisclosure.OpenAI or SummaryProviderDisclosure.Anthropic => 240_000,
        SummaryProviderDisclosure.OpenRouter => 60_000,
        _ => 16_000
    };

    public Task<string> GenerateAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken) =>
        MeetingSummaryService.GenerateTextAsync(
            systemPrompt, userPrompt, settings, MaxOutputTokens, ClaudeCodeTimeout, cancellationToken, httpClient);
}

public enum MeetingChatPhase
{
    FindingContext,
    WritingAnswer,
    CheckingReferences,
    CorrectingAnswer
}

/// <summary>
/// Asks one question about the meetings a chat has in context and saves the outcome. It owns no UI state: a caller starts a
/// turn, runs it, and reads the saved turns back.
/// </summary>
public sealed class MeetingChatService(IChatRepository chats, ILibraryReader library)
{
    public const int MaxTitleLength = 60;

    /// <summary>How many meetings one chat may have in context at a time.</summary>
    public const int MaxMeetings = 20;

    /// <summary>The most recent chat about a meeting, or null when there is none yet.</summary>
    public ChatSessionRecord? LatestSession(string meetingId) =>
        chats.ListSessionsForMeeting(meetingId, 1).FirstOrDefault();

    public IReadOnlyList<ChatSessionRecord> Sessions(string meetingId) => chats.ListSessionsForMeeting(meetingId);

    /// <summary>Every chat, most recently used first.</summary>
    public IReadOnlyList<ChatSessionRecord> AllSessions(int limit = 200) => chats.ListSessions(limit);

    public ChatSessionRecord? Session(string sessionId) => chats.FindSession(sessionId);

    public bool Rename(string sessionId, string title)
    {
        title = Clip(title.ReplaceLineEndings(" ").Trim(), 120);
        return title.Length > 0 && chats.RenameSession(sessionId, title);
    }

    /// <summary>
    /// Changes which meetings a chat may read from its next question on. Earlier answers keep the
    /// sources they were written from. Returns false when the chat or one of the meetings is gone,
    /// or the list is empty: a chat always reads at least one named meeting.
    /// </summary>
    public bool SetMeetings(string sessionId, IReadOnlyList<string> meetingIds) =>
        meetingIds.Count > 0 && chats.SetSessionMeetings(sessionId, meetingIds);

    public IReadOnlyList<ChatTurnRecord> Turns(string sessionId) => chats.ListTurns(sessionId);

    public bool DeleteSession(string sessionId) => chats.DeleteSession(sessionId);

    /// <summary>
    /// Saves the question as a pending turn, creating the chat on its first question. Returns null
    /// when the meeting is gone. Nothing has been sent anywhere when this returns.
    /// </summary>
    public ChatTurnRecord? Begin(string meetingId, string? sessionId, string question, IChatTextGenerator generator) =>
        Begin([meetingId], sessionId, question, generator);

    /// <summary>
    /// As above for a chat over several meetings. For an existing chat the meetings in context
    /// become <paramref name="meetingIds"/> before the question is saved.
    /// </summary>
    public ChatTurnRecord? Begin(
        IReadOnlyList<string> meetingIds, string? sessionId, string question, IChatTextGenerator generator)
    {
        meetingIds = meetingIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (meetingIds.Count is 0 or > MaxMeetings)
        {
            return null;
        }

        question = Clip(question.Trim(), MeetingChatPrompt.MaxQuestionLength);
        if (question.Length == 0)
        {
            return null;
        }

        if (sessionId is null)
        {
            sessionId = chats.CreateSession(TitleFrom(question), meetingIds[0], meetingIds)?.Id;
        }
        else if (!chats.SetSessionMeetings(sessionId, meetingIds))
        {
            return null;
        }

        return sessionId is null ? null : chats.BeginTurn(sessionId, question, generator.ProviderId, generator.Model);
    }

    /// <summary>Puts a failed or stopped turn back to pending so it can be run again.</summary>
    public ChatTurnRecord? Restart(string turnId, IChatTextGenerator generator) =>
        chats.RestartTurn(turnId, generator.ProviderId, generator.Model);

    /// <summary>
    /// Runs a pending turn to an end state and returns the saved turn, or null when the chat was
    /// removed meanwhile (its meeting was deleted). Never throws for a provider or validation
    /// failure: those are saved on the turn as a short reason code.
    /// </summary>
    public async Task<ChatTurnRecord?> RunAsync(
        ChatTurnRecord turn,
        IChatTextGenerator generator,
        IProgress<MeetingChatPhase>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            progress?.Report(MeetingChatPhase.FindingContext);
            var session = chats.FindSession(turn.SessionId);
            // A meeting that is being recorded again, or was deleted this instant, is left out; the
            // others still answer.
            var readable = (session?.MeetingIds ?? [])
                .Select(id => MeetingChatDocument.From(library.FindMeeting(id)))
                .OfType<MeetingChatDocument>()
                .ToList();
            if (session is null || readable.Count == 0)
            {
                return End(turn, ChatTurnState.Failed, "meeting-unavailable");
            }

            var meetings = readable.Where(meeting => meeting.HasContent).ToList();
            if (meetings.Count == 0)
            {
                return End(turn, ChatTurnState.Failed, "meeting-empty");
            }

            var earlier = chats.ListTurns(session.Id)
                .Where(other => other.Ordinal < turn.Ordinal && other.State == ChatTurnState.Completed)
                .ToList();
            var history = earlier.Select(other => new MeetingChatExchange(other.Question, other.Answer)).ToList();
            var passages = MeetingChatPrompt.Combine(meetings);
            var revisions = meetings.ToDictionary(meeting => meeting.MeetingId, meeting => meeting.Revision, StringComparer.Ordinal);
            var evidence = MeetingChatPrompt.SelectEvidence(
                passages, turn.Question, earlier.Select(other => other.Question).ToList(), generator.EvidenceBudgetChars);
            var userPrompt = MeetingChatPrompt.BuildUserPrompt(meetings, evidence, history, turn.Question, DateTimeOffset.Now);

            progress?.Report(MeetingChatPhase.WritingAnswer);
            var reply = await generator.GenerateAsync(MeetingChatPrompt.SystemPrompt, userPrompt, cancellationToken)
                .ConfigureAwait(false);
            progress?.Report(MeetingChatPhase.CheckingReferences);
            MeetingChatAnswer answer;
            try
            {
                answer = MeetingChatAnswerParser.Parse(reply, evidence.Passages, id => revisions[id], history.Count > 0);
            }
            catch (MeetingChatAnswerException rejected)
            {
                // One correction, as on macOS. A second rejection is the turn's failure.
                progress?.Report(MeetingChatPhase.CorrectingAnswer);
                reply = await generator.GenerateAsync(
                        MeetingChatPrompt.SystemPrompt,
                        MeetingChatPrompt.RepairPrompt(userPrompt, rejected.Correction),
                        cancellationToken)
                    .ConfigureAwait(false);
                progress?.Report(MeetingChatPhase.CheckingReferences);
                answer = MeetingChatAnswerParser.Parse(reply, evidence.Passages, id => revisions[id], history.Count > 0);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // Every meeting whose text went into the request is a source, cited or not: the answer
            // may paraphrase it. CompleteTurn refuses when the turn was stopped or one of them was
            // deleted while the model was writing, so a late reply cannot bring either back.
            chats.CompleteTurn(
                turn.Id,
                answer.Markdown,
                answer.Status,
                MeetingChatAnswerFormatter.SerializeCitations(answer.Citations),
                evidence.Passages.Select(passage => passage.MeetingId).Distinct(StringComparer.Ordinal)
                    .Select(id => new ChatTurnSource(id, revisions[id])).ToList());
            return Saved(turn);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return End(turn, ChatTurnState.Stopped, "");
        }
        catch (MeetingChatAnswerException rejected)
        {
            return End(turn, ChatTurnState.Failed, rejected.Code);
        }
        catch (SummaryProviderException failed)
        {
            return End(turn, ChatTurnState.Failed, failed.SafeReason);
        }
    }

    /// <summary>Ends a turn the user stopped. Safe to call for a turn that already ended.</summary>
    public void Stop(string turnId) => chats.EndTurn(turnId, ChatTurnState.Stopped, "");

    /// <summary>Turns left pending by an earlier run of the app become stopped, with Retry.</summary>
    public void StopAbandoned(string sessionId, string? activeTurnId) => chats.StopAbandonedTurns(sessionId, activeTurnId);

    /// <summary>A sentence for a failed turn's reason code. Never includes provider output.</summary>
    public static string DescribeFailure(string errorCode) => errorCode switch
    {
        "" => "",
        "interrupted" => "Muesli closed before the answer arrived.",
        "no-model-provider" => "Chat needs an AI provider. Choose one for meeting notes in Settings.",
        "not-signed-in" => "Sign in to ChatGPT in Settings, then try again.",
        "claude-code-not-found" => "Claude Code was not found on this PC. Check its path in Settings.",
        "missing-key" => "Add the API key for this provider in Settings, then try again.",
        "missing-model" => "Choose a model for this provider in Settings, then try again.",
        "model-not-installed" => "The selected model is not available on that server.",
        "invalid-endpoint" => "The server address in Settings is not a valid URL.",
        "timeout" => "The provider took too long to answer. Try again.",
        "input-too-large" => "These meetings are too long to send in one request. Remove one and try again.",
        "http-401" or "http-403" => "The provider rejected the sign-in or API key. Check it in Settings.",
        "http-429" => "The provider is rate limiting requests. Wait a moment and try again.",
        "meeting-unavailable" => "The meetings in this chat are no longer available.",
        "meeting-empty" => "The meetings in this chat have no transcript or notes to answer from.",
        "missing-citations" or "unknown-citation" => "The answer did not cite the meeting correctly, so it was not shown. Try again.",
        "invalid-response" or "invalid-status" or "empty-response" or "oversized-response" or "missing-history"
            or "malformed-response" => "The provider's reply could not be used. Try again.",
        _ when errorCode.StartsWith("http-5", StringComparison.Ordinal) => "The provider had a server error. Try again.",
        _ => "The provider could not answer. Try again."
    };

    private ChatTurnRecord? End(ChatTurnRecord turn, ChatTurnState state, string errorCode)
    {
        chats.EndTurn(turn.Id, state, errorCode);
        return Saved(turn);
    }

    private ChatTurnRecord? Saved(ChatTurnRecord turn) =>
        chats.ListTurns(turn.SessionId).FirstOrDefault(saved => saved.Id == turn.Id);

    private static string TitleFrom(string question)
    {
        var line = question.ReplaceLineEndings(" ").Trim();
        return line.Length <= MaxTitleLength ? line : line[..MaxTitleLength].TrimEnd() + "…";
    }

    private static string Clip(string value, int length) => value.Length <= length ? value : value[..length];
}
