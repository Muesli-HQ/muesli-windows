using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Muesli.Windows.ComputerUse;

/// <summary>What the planner sees each step: the command, the latest window state and every
/// earlier tool call with its result (the conversation so far).</summary>
public sealed record CuaPlannerRequest(string Command, int Step, int MaxSteps, CuaWindowState State, IReadOnlyList<CuaToolOutcome> History)
{
    /// <summary>The last state seen of another app, so text read there (a title to copy) survives
    /// switching to the app it goes into.</summary>
    public CuaWindowState? OtherApp { get; init; }
}

/// <summary>The planner's answer: one or more tool calls, run in order.</summary>
public sealed record CuaPlan(IReadOnlyList<CuaToolCall> Calls, string? Text = null);

public sealed record CuaToolOutcome(int Step, CuaToolCall Call, CuaResultStatus Status, string Message);

public interface ICuaPlanner
{
    /// <summary>Plans the next tool calls. Throws <see cref="CuaInvalidToolCallException"/> for
    /// a malformed call, which the runtime turns into a repair hint.</summary>
    Task<CuaPlan> PlanAsync(CuaPlannerRequest request, CancellationToken cancellationToken);
}

public enum CuaRunStatus { Done, Failed, NeedsConfirmation, Cancelled, TimedOut }

public sealed record CuaRunResult(CuaRunStatus Status, string Message, IReadOnlyList<CuaTraceEvent> Trace);

public sealed record CuaTraceEvent(string Kind, string Title, string Body, int? Step);

public sealed record CuaRuntimeOptions
{
    public int MaxSteps { get; init; } = 50;
    /// <summary>Time spent observing and acting; planning time does not count.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(3);
    /// <summary>Pause after actions before observing, so the UI can react.</summary>
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromMilliseconds(400);
    /// <summary>Asks the user to approve a risky action. Without it, the run stops instead.</summary>
    public Func<string, CancellationToken, Task<bool>>? Confirm { get; init; }
    /// <summary>Asks the user a question with optional suggested answers; null means they did not answer.</summary>
    public Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? Ask { get; init; }
    /// <summary>Muesli's own settings, for "change my dictation model" commands.</summary>
    public CuaMuesliSettings? Settings { get; init; }
    public Action<string>? OnStatus { get; init; }
    public Action<CuaTraceEvent>? OnEvent { get; init; }
}

/// <summary>
/// The Computer Use step loop: observe, plan, run the planned calls, verify the UI changed, repeat
/// until finish/fail. Ported from macOS <c>ComputerUsePlannerRuntime</c>, plus multi-call steps,
/// in-run confirmation, <c>wait_for</c>, and recovery from failed tools instead of stopping.
/// Desktop calls block, so run this off the UI thread.
/// </summary>
public sealed class CuaRuntime(ICuaDesktop desktop, ICuaPlanner planner, CuaRuntimeOptions? options = null)
{
    private const int MaxRepairs = 2;
    private const int MaxConsecutiveFailures = 3;
    private const int MaxUnchangedObservations = 4;

    private static readonly HashSet<string> RiskyWords =
    [
        // macOS list, plus OpenAI's Windows confirmation categories (installing, publishing, money).
        "archive", "buy", "cancel", "checkout", "confirm", "delete", "discard", "pay", "purchase", "remove", "send", "submit", "unsubscribe",
        "install", "uninstall", "erase", "reset", "post", "publish", "transfer", "order",
        // A window's Close button does what Alt+F4 does, and can drop unsaved work.
        "close", "quit",
    ];

    private readonly CuaRuntimeOptions _options = options ?? new CuaRuntimeOptions();
    private readonly List<CuaTraceEvent> _trace = [];

    public async Task<CuaRunResult> RunAsync(string command, CancellationToken cancellationToken)
    {
        _trace.Clear();
        Trace("command", "Command", command, null);
        var history = new List<CuaToolOutcome>();
        var seen = new List<CuaWindowState>(); // Latest state per app, oldest first.
        var unchangedActions = new Dictionary<string, int>();
        var unchangedObservations = 0;
        var repairs = 0;
        var failures = 0;
        var actionTime = Stopwatch.StartNew();

        Status("Looking at the screen");
        var state = Observe(null, null, true);
        TraceState(state, null);

        for (var step = 1; ; step++)
        {
            if (cancellationToken.IsCancellationRequested) return End(CuaRunStatus.Cancelled, "Cancelled.", step);
            if (actionTime.Elapsed > _options.Timeout) return End(CuaRunStatus.TimedOut, "Computer Use ran out of time.", step);
            if (step > _options.MaxSteps) return End(CuaRunStatus.Failed, "Computer Use reached its step limit.", step);

            CuaPlan plan;
            Status("Thinking…");
            actionTime.Stop();
            try
            {
                seen.RemoveAll(other => other.AppId == state.AppId);
                var otherApp = seen.LastOrDefault();
                if (state.Elements.Count > 0) seen.Add(state);
                plan = await planner.PlanAsync(new CuaPlannerRequest(command, step, _options.MaxSteps, state, history.ToArray()) { OtherApp = otherApp }, cancellationToken);
                if (plan.Calls.Count == 0) throw new CuaInvalidToolCallException("", "", "The planner returned no tool call.");
            }
            catch (CuaInvalidToolCallException exception)
            {
                if (++repairs > MaxRepairs) return End(CuaRunStatus.Failed, $"The planner kept returning invalid tool calls: {exception.Message}", step);
                var call = new CuaToolCall(exception.ToolName.Length > 0 ? exception.ToolName : "fail", []);
                history.Add(new CuaToolOutcome(step, call, CuaResultStatus.Failed,
                    $"Invalid tool call: {exception.Message} Call exactly one catalog tool with arguments that match its schema."));
                Trace("repair", "Invalid tool call", exception.Message, step);
                continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return End(CuaRunStatus.Cancelled, "Cancelled.", step);
            }
            catch (Exception exception)
            {
                // Planner errors are already worded for the user; anything else is unexpected.
                return End(CuaRunStatus.Failed, exception is CuaPlannerException ? exception.Message : $"The planner failed: {exception.Message}", step);
            }
            finally { actionTime.Start(); }

            if (!string.IsNullOrWhiteSpace(plan.Text)) Trace("model_output", "Model", plan.Text!, step);
            var before = state;
            var acted = false;
            var ranEarlierCall = false;
            var observed = false;
            var stepFailed = false;
            foreach (var call in plan.Calls)
            {
                if (cancellationToken.IsCancellationRequested) return End(CuaRunStatus.Cancelled, "Cancelled.", step);
                Trace("tool_call", "Tool call", call.ToString(), step);
                if (CuaCatalog.Validate(call) is { } invalid)
                {
                    history.Add(new CuaToolOutcome(step, call, CuaResultStatus.Failed, $"Invalid tool call: {invalid}"));
                    if (++repairs > MaxRepairs) return End(CuaRunStatus.Failed, $"The planner kept returning invalid tool calls: {invalid}", step);
                    stepFailed = true;
                    break;
                }
                repairs = 0;
                var tool = CuaCatalog.Find(call.Name)!;

                if (tool.Name == "finish")
                {
                    var reason = call.String("reason") ?? "Done.";
                    return FinishLooksFailed(reason)
                        ? End(CuaRunStatus.Failed, reason, step)
                        : End(CuaRunStatus.Done, reason, step);
                }
                if (tool.Name == "fail") return End(CuaRunStatus.Failed, call.String("reason") ?? "Failed.", step);

                if (tool.Name == "get_app_state")
                {
                    Status("Looking at the screen");
                    state = Observe(call.App, call.Integer("window_id"), true);
                    TraceState(state, step);
                    history.Add(new CuaToolOutcome(step, call, CuaResultStatus.Executed, $"Captured state of {state.AppName} - {state.WindowTitle}."));
                    observed = true;
                    break; // Element numbers changed; later calls in this step would point at the old state.
                }
                if (tool.Name == "ask_user")
                {
                    var question = call.String("question") ?? "";
                    Trace("question", "Question", question, step);
                    if (_options.Ask is null) return End(CuaRunStatus.NeedsConfirmation, question, step);
                    Status("Waiting for your answer");
                    actionTime.Stop();
                    string? answer;
                    try { answer = await _options.Ask(question, call.Strings("options").Take(4).ToArray(), cancellationToken); }
                    catch (OperationCanceledException) { return End(CuaRunStatus.Cancelled, "Cancelled.", step); }
                    finally { actionTime.Start(); }
                    if (string.IsNullOrWhiteSpace(answer)) return End(CuaRunStatus.Cancelled, "You did not answer, so nothing more was done.", step);
                    Trace("answer", "Answer", answer, step);
                    history.Add(new CuaToolOutcome(step, call, CuaResultStatus.Executed, $"The user answered: {answer.Trim()}"));
                    ranEarlierCall = true;
                    continue;
                }
                if (tool.Name == "wait_for")
                {
                    if (WaitFor(call, cancellationToken) is not { } found) return End(CuaRunStatus.Cancelled, "Cancelled.", step);
                    history.Add(new CuaToolOutcome(step, call, found.Status, found.Message));
                    acted = true; // Forces a fresh observation with a screenshot.
                    if (!found.Succeeded) stepFailed = true;
                    break;
                }

                var target = ranEarlierCall && NeedsKeyboardFocus(call) ? WithKeyboardTarget(before) : before;
                if (RiskReason(call, target) is { } risk)
                {
                    var question = $"Allow muesli to {Summary(call, target)}? ({risk})";
                    Trace("confirm", "Confirmation", question, step);
                    if (_options.Confirm is null) return End(CuaRunStatus.NeedsConfirmation, question, step);
                    Status("Waiting for your OK");
                    actionTime.Stop();
                    bool approved;
                    try { approved = await _options.Confirm(question, cancellationToken); }
                    catch (OperationCanceledException) { return End(CuaRunStatus.Cancelled, "Cancelled.", step); }
                    finally { actionTime.Start(); }
                    if (!approved) return End(CuaRunStatus.Cancelled, $"You declined: {Summary(call, target)}.", step);
                }

                Status(StatusFor(call, before));
                CuaResult result;
                try
                {
                    result = tool.Name is "get_muesli_settings" or "set_muesli_setting"
                        ? _options.Settings?.Execute(call) ?? new CuaResult(CuaResultStatus.Unsupported, "muesli settings are not available here.")
                        : desktop.Execute(call, cancellationToken);
                }
                catch (OperationCanceledException) { return End(CuaRunStatus.Cancelled, "Cancelled.", step); }
                Trace("tool_result", result.Status.ToString(), result.Message, step);
                history.Add(new CuaToolOutcome(step, call, result.Status, result.Message));
                if (result.Status == CuaResultStatus.Cancelled) return End(CuaRunStatus.Cancelled, "Cancelled.", step);
                if (result.Status == CuaResultStatus.WindowLost) return End(CuaRunStatus.Failed, result.Message, step);
                acted |= tool.Mutating;
                ranEarlierCall = true;
                if (!result.Succeeded)
                {
                    stepFailed = true;
                    break;
                }
            }

            failures = stepFailed ? failures + 1 : 0;
            if (failures >= MaxConsecutiveFailures)
                return End(CuaRunStatus.Failed, history[^1].Message, step);

            if (acted)
            {
                unchangedObservations = 0;
                Thread.Sleep(_options.SettleDelay);
                Status("Looking at the screen");
                state = Observe(null, null, true);
                TraceState(state, step);
                if (stepFailed) continue;
                var changed = Signature(before) != Signature(state);
                var key = string.Join(";", plan.Calls.Select(call => call.ToString()));
                Annotate(history, changed
                    ? $"Verification: the window changed (now {state.AppName} - {state.WindowTitle})."
                    : "Verification: nothing visible changed. Check the target, or try a different approach.");
                if (changed) unchangedActions.Clear();
                else if ((unchangedActions[key] = unchangedActions.GetValueOrDefault(key) + 1) >= 2)
                    return End(CuaRunStatus.Failed, "Stopped repeating an action that changed nothing.", step);
            }
            else if (observed)
            {
                if (Signature(before) != Signature(state)) unchangedObservations = 0;
                else if (++unchangedObservations >= MaxUnchangedObservations)
                    return End(CuaRunStatus.Failed, "Stopped observing the same unchanged window repeatedly.", step);
            }
        }
    }

    /// <summary>A window that UI Automation cannot read becomes an empty state the planner can
    /// work around (switch apps, use coordinates) instead of ending the run.</summary>
    private CuaWindowState Observe(string? app, long? windowId, bool includeScreenshot)
    {
        try { return desktop.Observe(app, windowId, includeScreenshot); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace("observation_failed", "Could not read the window", exception.Message, null);
            return CuaWindowState.Empty($"Could not read {app ?? "the window"} ({exception.GetType().Name})");
        }
    }

    private CuaWindowState WithKeyboardTarget(CuaWindowState state)
    {
        Thread.Sleep(_options.SettleDelay);
        var target = desktop.KeyboardTarget();
        return state with { AppName = target.AppName, FocusedElement = target.Focus, Elements = target.Focus is null ? [] : state.Elements };
    }

    private static bool NeedsKeyboardFocus(CuaToolCall call) => CuaCatalog.Find(call.Name)?.Name switch
    {
        "press_key" => true,
        "type_text" or "paste_text" => call.ElementIndex is null && ReachesTheNextControl(call.String("text")),
        _ => false,
    };

    private static bool ReachesTheNextControl(string? text) => text?.AsSpan().IndexOfAny('\n', '\t') >= 0;

    private CuaResult? WaitFor(CuaToolCall call, CancellationToken cancellationToken)
    {
        var text = call.String("text") ?? "";
        var timeout = TimeSpan.FromSeconds(Math.Clamp(call.Number("timeout_seconds") ?? 5, 0.5, 15));
        Status($"Waiting for \"{text}\"");
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (cancellationToken.IsCancellationRequested) return null;
            var state = Observe(call.App, null, false);
            if (Contains(state, text)) return CuaResult.Ok($"\"{text}\" appeared after {clock.Elapsed.TotalSeconds:0.0}s.");
            if (clock.Elapsed > timeout) return CuaResult.Fail($"\"{text}\" did not appear within {timeout.TotalSeconds:0}s.");
            Thread.Sleep(400);
        }
    }

    private static bool Contains(CuaWindowState state, string text) =>
        new[] { state.WindowTitle, state.VisibleText, state.DocumentText, state.FocusedElement?.Value }
            .Concat(state.Elements.SelectMany(element => new[] { element.Title, element.Value }))
            .Any(value => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Why this call needs the user's OK, or null. Clicks are judged by the element's
    /// real name, not just the label the model chose.</summary>
    internal static string? RiskReason(CuaToolCall call, CuaWindowState state)
    {
        var tool = CuaCatalog.Find(call.Name)?.Name;
        switch (tool)
        {
            case "click_element" or "click_point" or "perform_secondary_action" or "drag" or "set_value":
                var element = ElementActedOn(call, state);
                var name = $"{(element is { Title.Length: > 0 } ? element.Title : element?.Help)} {call.String("label")}";
                if (Regex.IsMatch(name, @"\bdo(n['’]t| not) save\b", RegexOptions.IgnoreCase)) return "it throws away unsaved work";
                return RiskyWord(name) is { } word ? $"it looks like \"{word}\"" : null;
            case "press_key":
                try { return KeyRisk(CuaKeys.Parse(call), InNamedApp(call, state)); }
                catch (ArgumentException) { return null; }
            case "type_text" or "paste_text":
                var field = ElementActedOn(call, state);
                if (field is not null && PressRisk(field.Role, field.Title) is { } pressed) return pressed;
                if (!ReachesTheNextControl(call.String("text"))) return null;
                var typedInto = InNamedApp(call, state);
                return InMessageBox(field, typedInto) ? "a new line may send the message" : FocusedButtonRisk(typedInto);
            default:
                return null;
        }
    }

    private static string? RiskyWord(string text) => Words(text).FirstOrDefault(RiskyWords.Contains);

    private static string? KeyRisk(IReadOnlyList<ushort> keys, CuaWindowState state)
    {
        bool control = keys.Contains(CuaKeys.Control), alt = keys.Contains(CuaKeys.Alt), shift = keys.Contains(CuaKeys.Shift);
        if (alt && keys.Contains(CuaKeys.F4) || control && !alt && (keys.Contains('W') || keys.Contains('Q') || keys.Contains(CuaKeys.F4)))
            return "it closes a window or app";
        if (alt && !control && keys.Contains(CuaKeys.Space)) return "it opens the menu that closes the window";
        if (keys.Contains(CuaKeys.Delete) || control && !alt && !shift && keys.Contains('D')) return "it may delete something";
        if (alt && !control && keys.Contains('S')) return "it may send the message";
        if (control && keys.Contains(CuaKeys.Enter)) return "Ctrl+Enter may send the message";
        if (alt || shift) return null;
        if (keys.Contains(CuaKeys.Enter)) return InMessageBox(null, state) ? "Enter may send the message" : FocusedButtonRisk(state);
        return keys.Contains(CuaKeys.Space) ? FocusedButtonRisk(state) : null;
    }

    private static string? FocusedButtonRisk(CuaWindowState state) =>
        state.FocusedElement is { } focus ? PressRisk(focus.Role, focus.Title) : null;

    private static string? PressRisk(string role, string title) =>
        role is not ("Edit" or "Document" or "ComboBox") && RiskyWord(title) is { } word ? $"it presses \"{word}\"" : null;

    private static CuaWindowState InNamedApp(CuaToolCall call, CuaWindowState state)
    {
        var sameWindow = call.Number("window_id") is not { } id || id <= 0 || id == state.WindowId;
        var sameApp = call.App is not { } app || app.Equals(state.AppName, StringComparison.OrdinalIgnoreCase) || app.Equals(state.AppId, StringComparison.OrdinalIgnoreCase);
        return sameWindow && sameApp ? state : state with { AppName = call.App ?? "another window", FocusedElement = null, Elements = [] };
    }

    private static CuaElement? ElementActedOn(CuaToolCall call, CuaWindowState state)
    {
        if (call.Name is not ("click_point" or "drag") && call.ElementIndex is { } index)
            return state.Elements.FirstOrDefault(element => element.ElementIndex == index);
        if (state.Screenshot is not { } shot || call.Number("x") is not { } x || call.Number("y") is not { } y) return null;
        var (left, top) = (shot.WindowFrame.X + x / shot.ScaleX, shot.WindowFrame.Y + y / shot.ScaleY);
        return state.Elements
            .Where(element => element.Frame is { } frame && left >= frame.X && left < frame.X + frame.Width && top >= frame.Y && top < frame.Y + frame.Height)
            .MinBy(element => element.Frame!.Width * element.Frame.Height);
    }

    /// <summary>Chat composers ("Type a message", "Message #general", "Reply…") send on Enter.
    /// macOS does not gate this; Windows does.</summary>
    private static bool InMessageBox(CuaElement? element, CuaWindowState state)
    {
        static bool IsMessageBox(string text)
        {
            var words = Words(text).ToHashSet();
            return !words.Contains("search") && words.Overlaps(["message", "reply", "comment", "chat"]);
        }
        if (element is not null) return IsMessageBox($"{element.Title} {element.Label}");
        if (state.FocusedElement is { } focus) return IsMessageBox($"{focus.Title} {focus.Label}");
        // A window read in the background reports no focus, so any composer in it may be the one Enter reaches.
        return state.Elements.Count == 0 || state.Elements.Any(candidate => candidate.ActionNames.Contains("set_value") && IsMessageBox($"{candidate.Title} {candidate.Label}"));
    }

    private static IEnumerable<string> Words(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(word => word.Length > 0);

    internal static bool FinishLooksFailed(string reason)
    {
        var lowered = reason.ToLowerInvariant();
        string[] patterns =
        [
            @"^\s*(blocked|failed|unsupported|incomplete|not completed?)\s*[.!]?\s*$",
            @"\b(requires|needs)\s+confirmation\b",
            @"\b(task|request|command|workflow)\s+(is\s+)?(blocked|incomplete|not completed?|failed|unsupported)\b",
            @"\b(cannot|can't|could not|unable to|was not able to)\s+(complete|finish|perform|do|continue|proceed|access|open|click|type|paste|navigate|find)\b",
            @"\b(did not|didn't)\s+(complete|finish|perform|send|post|open|click|type|paste|navigate|find)\b",
            @"\b(permission|permissions)\s+(required|needed|denied|missing|not granted)\b",
            @"\b(not authorized|not allowed|access denied)\b",
            @"\bfailed to\s+(complete|finish|perform|open|click|type|paste|navigate|send|post)\b",
        ];
        return patterns.Any(pattern => Regex.IsMatch(lowered, pattern));
    }

    private static string Summary(CuaToolCall call, CuaWindowState state)
    {
        var element = ElementActedOn(call, state);
        var target = element is { Title.Length: > 0 } ? $"\"{element.Title}\"" : call.String("label") is { } label ? $"\"{label}\"" : "the screen";
        var app = InNamedApp(call, state).AppName;
        return CuaCatalog.Find(call.Name)?.Name switch
        {
            "press_key" => $"press {string.Join("+", call.Strings("modifiers").Append(call.String("key") ?? ""))} in {app}",
            "type_text" => $"type \"{Shortened(call.String("text"))}\" in {app}",
            "paste_text" => $"paste \"{Shortened(call.String("text"))}\" in {app}",
            "set_value" => $"set {target} to \"{call.String("value")}\"",
            "drag" => $"drag {target}",
            _ => $"click {target} in {state.AppName}",
        };
    }

    private static string Shortened(string? text)
    {
        var line = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 80 ? line : line[..79].TrimEnd() + "…";
    }

    /// <summary>The step as the pill shows it: "Clicking Liked Songs", "Opening Spotify".</summary>
    internal static string StatusFor(CuaToolCall call, CuaWindowState state)
    {
        var element = call.ElementIndex is { } index ? state.Elements.FirstOrDefault(e => e.ElementIndex == index) : null;
        var target = element is { Title.Length: > 0 } ? element.Title : call.String("label") ?? "";
        if (target.Length > 40) target = target[..39].TrimEnd() + "…";
        var on = target.Length > 0 ? $" {target}" : "";
        return CuaCatalog.Find(call.Name)?.Name switch
        {
            "launch_app" => $"Opening {call.App ?? "the app"}",
            "activate_window" => $"Switching to {call.App ?? "the window"}",
            "click_element" or "click_point" => $"Clicking{on}",
            "type_text" => target.Length > 0 ? $"Typing in{on}" : "Typing",
            "paste_text" => target.Length > 0 ? $"Pasting into{on}" : "Pasting",
            "press_key" => $"Pressing {string.Join("+", call.Strings("modifiers").Append(call.String("key") ?? ""))}",
            "scroll" => "Scrolling",
            "drag" => $"Dragging{on}",
            "set_value" => $"Setting{on}",
            "perform_secondary_action" => $"Opening menu on{on}",
            "move_cursor" => "Moving the pointer",
            "open_url" => "Opening the page",
            "page_get_text" => "Reading the page",
            "list_browser_tabs" => "Looking at your tabs",
            "activate_browser_tab" => "Switching tabs",
            "get_muesli_settings" => "Reading muesli settings",
            "set_muesli_setting" => "Changing a muesli setting",
            _ => "Working",
        };
    }

    /// <summary>Cheap fingerprint of what the user would see change.</summary>
    internal static string Signature(CuaWindowState state) => string.Join("|",
        state.AppId, state.WindowId, state.WindowTitle, state.Elements.Count,
        state.FocusedElement?.Role, state.FocusedElement?.Value, state.SelectedText, state.DocumentText?.Length, state.DocumentText?.GetHashCode(),
        state.WindowFrame, string.Join(";", state.Elements.Take(24).Select(e => $"{e.Role}:{e.Title}:{e.Value}:{e.Label}:{e.Frame}")));

    private static void Annotate(List<CuaToolOutcome> history, string note)
    {
        if (history.Count > 0) history[^1] = history[^1] with { Message = $"{history[^1].Message} {note}" };
    }

    private void TraceState(CuaWindowState state, int? step) =>
        Trace("observation", "Observed", $"{state.AppName} - {state.WindowTitle} - {state.Elements.Count} elements" +
            (state.Screenshot is { } shot ? $" - screenshot {shot.ScreenshotId} {shot.Width}x{shot.Height}" : ""), step);

    private CuaRunResult End(CuaRunStatus status, string message, int step)
    {
        Trace(status.ToString().ToLowerInvariant(), status.ToString(), message, step);
        Status(status switch { CuaRunStatus.Done => "Done", CuaRunStatus.Cancelled => "Cancelled", _ => "Stopped" });
        return new CuaRunResult(status, message, _trace.ToArray());
    }

    private void Trace(string kind, string title, string body, int? step)
    {
        var item = new CuaTraceEvent(kind, title, body, step);
        _trace.Add(item);
        _options.OnEvent?.Invoke(item);
    }

    private void Status(string status) => _options.OnStatus?.Invoke(status);
}
