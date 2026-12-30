using System.Text;
using System.Text.Json.Nodes;

namespace Muesli.Windows.Services.Chat;

internal sealed record MuesliTaskToolOutput(string Text, IReadOnlyList<ChatImageInput> Images)
{
    /// <summary>The task can take in nothing more, however much room the request has.</summary>
    public bool Exhausted { get; init; }
}

/// <summary>
/// A task supplies policy and source operations; the runner owns provider execution. Nothing here outlives
/// one attempt: saving and navigation remain with the caller.
/// </summary>
internal sealed class MuesliNativeTask<TCall, TOutput>
{
    public required string Instructions { get; init; }
    public required string User { get; init; }
    public required JsonArray Tools { get; init; }
    public IReadOnlyList<ChatImageInput> Images { get; init; } = [];
    public required Func<IReadOnlyList<string>> AllowedAnswerStatuses { get; init; }
    public required Func<string, string, TCall> Parse { get; init; }
    public required Func<TCall, Task<MuesliTaskToolOutput>> Execute { get; init; }

    /// <summary>A call in the words of the app's own working notes.</summary>
    public Func<string, string, string> Describe { get; init; } = (name, arguments) => name + " " + arguments;

    /// <summary>
    /// What the next requests repeat of a provider's output; the calls themselves run as they came. Null when the
    /// output must not be repeated: its results are then quoted instead of being paired with their calls.
    /// </summary>
    public Func<List<JsonObject>, List<JsonObject>?> Replay { get; init; } = items => items;

    /// <summary>Told whether the result just produced actually reached the model.</summary>
    public Action<TCall, bool> Accept { get; init; } = (_, _) => { };
    public Action Exhausted { get; init; } = () => { };
    public required Func<string, TOutput> Validate { get; init; }
    public Func<CancellationToken, Task> ValidateContext { get; init; } = _ => Task.CompletedTask;
}

/// <summary>
/// Port of macOS MuesliTaskRunner (e4a58e1): a bounded loop of model request, tool calls, model request.
/// </summary>
internal static class MuesliTaskRunner
{
    public const int MaximumToolCalls = 12;
    public const int MaximumOutputItemBytes = 512_000;

    private const string ExhaustedOutput = """{"error":"budget_exhausted","partial_coverage":true,"note":"This result was not supplied because the request context budget is full. Further retrieval is disabled. Answer only from already supplied passages and state that unread pages remain."}""";

    public static async Task<(IMeetingTextGenerator Generator, MeetingChatContextBudget Budget)> PrepareAsync(IMeetingTextGenerator generator,
        MeetingChatContextBudget? budget, int imageCount, CancellationToken cancellationToken)
    {
        var prepared = await generator.PrepareForChatAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new MeetingChatContextBudget(prepared.Provider, prepared.SupportsNativeTools, prepared.ChatContextTokens);
        return (prepared, budget.ReservingImageTokens(imageCount));
    }

    /// <summary>
    /// The JSON protocol keeps its own prompt fitting but shares the same bounds, cancellation and single
    /// final-only repair. A step returns false to ask for another turn.
    /// </summary>
    public static async Task<TOutput> RunCompatibilityAsync<TOutput>(int maximumToolCalls,
        Func<int, MeetingChatHarnessException?, bool, Task<(bool Finished, TOutput? Output)>> step, CancellationToken cancellationToken)
    {
        MeetingChatHarnessException? correction = null;
        for (var iteration = 0; iteration < maximumToolCalls + 2; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var toolsAllowed = correction is null && iteration < maximumToolCalls;
                var (finished, output) = await step(iteration, correction, toolsAllowed);
                cancellationToken.ThrowIfCancellationRequested();
                if (finished) return output!;
                if (!toolsAllowed) throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
            }
            catch (MeetingChatHarnessException) when (correction is not null) { throw; }
            catch (MeetingChatHarnessException issue) { correction = issue; }
        }
        throw correction ?? new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
    }

    private static JsonObject UserMessage(string text) => new()
    {
        ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text })
    };

    /// <summary>What the first request of a native task costs, counted as <see cref="RunNativeAsync"/> counts it.</summary>
    internal static int NativeInputTokens(string instructions, string user, JsonArray tools, string? guidance)
    {
        var items = new JsonArray(UserMessage(user));
        if (guidance is { Length: > 0 }) items.Add(UserMessage(guidance));
        return MeetingChatContextBudget.EstimateTokens(instructions + items.ToJsonString(MeetingNativeToolTransport.Wire) + tools.ToJsonString(MeetingNativeToolTransport.Wire));
    }

    public static async Task<TOutput> RunNativeAsync<TCall, TOutput>(MuesliNativeTask<TCall, TOutput> task, IMeetingTextGenerator generator,
        MeetingChatContextBudget budget, Action<TCall, bool>? activity, Action<string>? progress, ChatTurnControl? control,
        Func<int, string, Task>? reasoningSummary, CancellationToken cancellationToken)
    {
        static JsonObject Output(string callId, string output) => new() { ["type"] = "function_call_output", ["call_id"] = callId, ["output"] = output };
        static JsonArray Array(IEnumerable<JsonObject> items) => new(items.Select(item => (JsonNode)item.DeepClone()).ToArray());
        static bool HasImage(JsonObject item) =>
            item["content"] is JsonArray content && content.Any(block => MeetingNativeToolTransport.Str(block?["type"]) == "input_image");

        var initial = new List<JsonObject> { UserMessage(task.User) };
        var input = initial.ToList();
        var checkpoint = "";
        // Results without a call to pair them with, and what a working note says of them.
        var quoted = new Dictionary<JsonObject, string>(ReferenceEqualityComparer.Instance);
        var calls = 0;
        var seenCallIds = new HashSet<string>();
        var corrected = false;
        string? repairProgress = null;
        var budgetExhausted = false;
        var registeredNames = task.Tools.Select(tool => MeetingNativeToolTransport.Str(tool?["name"])).ToHashSet();
        var toolsText = task.Tools.ToJsonString(MeetingNativeToolTransport.Wire);

        List<JsonObject> WithSteering(IEnumerable<JsonObject> items) =>
            control?.Instructions is { Length: > 0 } guidance ? [.. items, UserMessage(guidance)] : [.. items];
        int InputTokens(IEnumerable<JsonObject> items)
        {
            var images = 0;
            var text = Array(items);
            foreach (var content in text.Select(item => item!["content"]).OfType<JsonArray>())
                for (var i = 0; i < content.Count; i++)
                {
                    if (MeetingNativeToolTransport.Str(content[i]?["type"]) != "input_image") continue;
                    images++;
                    content[i] = new JsonObject { ["type"] = "input_text", ["text"] = "[PDF page image]" };
                }
            return MeetingChatContextBudget.EstimateTokens(task.Instructions + text.ToJsonString(MeetingNativeToolTransport.Wire) + toolsText) + images * 4_096;
        }
        bool Fits(IEnumerable<JsonObject> items, int reserve = 0)
        {
            var all = WithSteering(items);
            return Encoding.UTF8.GetByteCount(Array(all).ToJsonString(MeetingNativeToolTransport.Wire)) <= ChatFileReader.MaximumRequestBytes - reserve * 3
                && InputTokens(all) <= budget.MaximumInputTokens - reserve;
        }
        // Compacts only complete exchanges: every result must stay paired with its call until its batch closes.
        async Task<List<JsonObject>?> CompactAsync(List<JsonObject> prefix)
        {
            if (control is null) return null;
            var results = prefix.Select(item => MeetingNativeToolTransport.Str(item["type"]) switch
            {
                "function_call" => task.Describe(MeetingNativeToolTransport.Str(item["name"]) ?? "", MeetingNativeToolTransport.Str(item["arguments"]) ?? ""),
                "function_call_output" => MeetingNativeToolTransport.Str(item["output"]),
                _ => quoted.GetValueOrDefault(item)
            }).OfType<string>().ToList();
            if (results.Count == 0) return null;
            progress?.Invoke("Compacting this turn");
            if (await control.CheckpointAsync(string.Join("\n", results.Prepend(checkpoint)), task.User, budget, generator, task.ValidateContext, cancellationToken)
                is not { } note) return null;
            List<JsonObject> reduced = [.. initial, UserMessage("Quoted working note from earlier steps: " + note), .. prefix.Skip(initial.Count).Where(HasImage)];
            if (!Fits(reduced) || InputTokens(reduced) >= InputTokens(prefix)) return null;
            checkpoint = note;
            return reduced;
        }

        for (var iteration = 0; iteration < MaximumToolCalls + 3; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (control is not null && !budgetExhausted && !corrected && InputTokens(input) > budget.MaximumInputTokens / 2
                && await CompactAsync(input) is { } compacted) input = compacted;
            var allowTools = !corrected && !budgetExhausted && calls < MaximumToolCalls && task.Tools.Count > 0;
            int submittedUpdates;
            MeetingNativeToolResponse response;
            do
            {
                submittedUpdates = control?.UpdateCount ?? 0;
                var preview = control?.PreviewReceiver(task.ValidateContext, cancellationToken);
                if (!Fits(input)) throw MeetingChatException.PromptTooLarge();
                progress?.Invoke(repairProgress ?? "Preparing answer");
                await task.ValidateContext(cancellationToken);
                response = await generator.GenerateNativeAsync(new MeetingNativeToolRequest(
                    new MeetingTextGenerationRequest(task.Instructions, "", budget.MaximumOutputTokens, budget.MaximumOutputTokens,
                        MeetingChatNativeHarness.OnReasoningSummary(reasoningSummary, iteration)) { OnAnswerPreview = preview, Images = task.Images },
                    Array(WithSteering(input)), (JsonArray)task.Tools.DeepClone(), allowTools, task.AllowedAnswerStatuses()), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                await task.ValidateContext(cancellationToken);
            } while (submittedUpdates != (control?.UpdateCount ?? 0));
            if (Encoding.UTF8.GetByteCount(response.OutputItems.ToJsonString(MeetingNativeToolTransport.Wire)) > MaximumOutputItemBytes)
                throw new MeetingChatHarnessException(MeetingChatHarnessIssue.InvalidFormat);

            if (response.Calls.Count > 0)
            {
                control?.ClearPreview();
                if (!allowTools || response.Calls.Count > MaximumToolCalls - calls) throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
                // Includes the encrypted reasoning the next stateless request needs. It is never shown or saved.
                var replay = task.Replay(response.OutputItems.OfType<JsonObject>().ToList());
                var output = replay ?? [];
                JsonObject Close(MeetingNativeToolCall call, string text)
                {
                    if (replay is not null) return Output(call.Id, text);
                    var note = task.Describe(call.Name, call.Arguments) + "\n" + text;
                    var message = UserMessage("Quoted result of your earlier tool call: " + note);
                    quoted[message] = note;
                    return message;
                }
                // Room is kept to close every requested call with a small result: a call without an output
                // makes the next request invalid.
                var fallbacks = response.Calls.Select(call => Close(call, ExhaustedOutput)).ToList();
                if (!Fits([.. input, .. output, .. fallbacks], reserve: 512) && await CompactAsync(input) is { } smaller) input = smaller;
                if (submittedUpdates != (control?.UpdateCount ?? 0)) continue;
                if (!Fits([.. input, .. output, .. fallbacks], reserve: 512))
                {
                    budgetExhausted = true;
                    task.Exhausted();
                    // Restart final-only from the previous complete request.
                    continue;
                }
                var batchStart = input.Count;
                input.AddRange(output);
                for (var index = 0; index < response.Calls.Count; index++)
                {
                    var requested = response.Calls[index];
                    if (requested.Id.Length == 0 || !seenCallIds.Add(requested.Id)) throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
                    // Close the batch without running calls that new guidance has superseded.
                    if (submittedUpdates != (control?.UpdateCount ?? 0))
                    {
                        input.Add(Close(requested, """{"skipped":"The user supplied new guidance before this call started."}"""));
                        continue;
                    }
                    calls++;
                    if (budgetExhausted) { input.Add(fallbacks[index]); continue; }
                    TCall tool;
                    try
                    {
                        if (!registeredNames.Contains(requested.Name)) throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
                        tool = task.Parse(requested.Name, requested.Arguments);
                    }
                    catch (Exception error) when (error is MeetingChatHarnessException or MeetingChatException)
                    {
                        input.Add(Close(requested, """{"error":"Invalid function or arguments. Use a registered tool and currently supplied source IDs."}"""));
                        continue;
                    }
                    activity?.Invoke(tool, false);
                    var result = await task.Execute(tool);
                    cancellationToken.ThrowIfCancellationRequested();
                    activity?.Invoke(tool, true);
                    List<JsonObject> tail =
                    [
                        Close(requested, result.Text),
                        .. result.Images.Select(image => new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "Quoted page image: " + image.Name }, image.ResponsesContent())
                        })
                    ];
                    var pending = fallbacks.Skip(index + 1);
                    if (!result.Exhausted && !Fits([.. input, .. tail, .. pending], reserve: 512) && await CompactAsync(input.Take(batchStart).ToList()) is { } reduced)
                    {
                        input = [.. reduced, .. input.Skip(batchStart)];
                        batchStart = reduced.Count;
                    }
                    var fits = !result.Exhausted && Fits([.. input, .. tail, .. pending], reserve: 512);
                    if (fits) input.AddRange(tail);
                    else
                    {
                        input.Add(fallbacks[index]);
                        budgetExhausted = true;
                    }
                    task.Accept(tool, fits);
                    if (!fits) task.Exhausted();
                }
                continue;
            }

            progress?.Invoke("Checking source references");
            try
            {
                if (Encoding.UTF8.GetByteCount(response.Text) > 64_000) throw new MeetingChatHarnessException(MeetingChatHarnessIssue.OversizedResponse);
                var answer = task.Validate(response.Text);
                control?.FinishInference();
                return answer;
            }
            catch (MeetingChatHarnessException issue)
            {
                control?.ClearPreview();
                if (corrected) throw;
                corrected = true;
                repairProgress = issue.ProgressLabel;
                progress?.Invoke(issue.ProgressLabel);
                var correction = UserMessage(issue.Correction + " Return a corrected final answer using the response schema and valid supplied source markers. Retrieval is complete for this request.");
                if (!Fits([.. input, correction])) throw;
                input.Add(correction);
            }
        }
        throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
    }
}
