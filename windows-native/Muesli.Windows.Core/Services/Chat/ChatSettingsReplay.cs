using System.Text.Json.Nodes;

namespace Muesli.Windows.Services.Chat;

/// <summary>
/// The app's own copy of what a provider's model asked of the settings tool. A native request repeats earlier calls,
/// and a search, an unknown setting or a value can hold a key or a name, so they are taken out before the call is
/// stored for the next request. The call that runs is the original one. One instance serves one answer.
/// </summary>
/// <param name="known">What every request of this answer says anyway. Those words are not worth taking out of a sentence.</param>
internal sealed class ChatSettingsReplay(string known)
{
    internal const string Withheld = "[not repeated]";

    /// <summary>Never prose: identifiers, kinds, what only the provider can read, and arguments, which were just rewritten.</summary>
    private static readonly HashSet<string> Opaque = ["type", "id", "call_id", "call_ids", "status", "role", "phase", "name", "arguments", "wire", "tool_calls", "encrypted_content", "signature"];

    private static readonly char[] Separators = [.. " \t\r\n\"'`{}[]()<>,:;\\"];

    /// <summary>What was taken out so far, longest first. A later step may still talk about it.</summary>
    private readonly SortedSet<string> _words = new(Comparer<string>.Create((a, b) => a.Length != b.Length ? b.Length.CompareTo(a.Length) : StringComparer.OrdinalIgnoreCase.Compare(a, b)));

    /// <summary>
    /// The items without what was asked, in the same order and with everything else as the provider sent it. Null when
    /// they cannot be sent again: something only the provider may change repeats it in plain words.
    /// </summary>
    public List<JsonObject>? Redact(IEnumerable<JsonObject> items)
    {
        var copies = items.Select(item => (JsonObject)item.DeepClone()).ToList();
        foreach (var item in copies)
        {
            if (Kind(item) == "function_call") Redact(item);
            else if (Kind(item) == "local_chat_assistant" && item["message"]?["tool_calls"] is JsonArray calls)
                foreach (var call in calls)
                    if (call?["function"] is JsonObject function) Redact(function);
        }
        if (_words.Count == 0) return copies;
        foreach (var item in copies)
        {
            switch (Kind(item))
            {
                // Another tool's call is not a settings search, whatever it says.
                case "function_call" when !IsSettings(item): continue;
                // Plain text the model wrote around its calls. Nobody signs it.
                case "message":
                    foreach (var part in (item["content"] as JsonArray ?? []).OfType<JsonObject>()) Mask(part, "text");
                    break;
                case "local_chat_assistant" when item["message"] is JsonObject message:
                    foreach (var field in new[] { "content", "thinking", "reasoning_content" }) Mask(message, field);
                    break;
            }
            if (Mentions(item)) return null;
        }
        return copies;
    }

    private static string? Kind(JsonObject item) => MeetingNativeToolTransport.Str(item["type"]);
    private static bool IsSettings(JsonObject call) => MeetingNativeToolTransport.Str(call["name"]) == ChatSettingsCall.Name;

    /// <summary>Keeps what the app itself would say about the call: the action, and a setting's own id.</summary>
    private void Redact(JsonObject call)
    {
        if (!IsSettings(call)) return;
        var asObject = call["arguments"] as JsonObject;
        var raw = asObject?.ToJsonString(MeetingNativeToolTransport.Wire) ?? MeetingNativeToolTransport.Str(call["arguments"]) ?? "";
        var fields = MeetingNativeToolTransport.ParseObject(raw);
        // Written out again, so that an escaped letter does not hide a word.
        foreach (var word in (fields?.ToJsonString(MeetingNativeToolTransport.Wire) ?? raw).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
            if (word.Length > 2 && !known.Contains(word, StringComparison.OrdinalIgnoreCase) && !Withheld.Contains(word, StringComparison.OrdinalIgnoreCase)
                && !word.Equals(Own(word), StringComparison.OrdinalIgnoreCase)) _words.Add(word);

        var safe = new JsonObject
        {
            ["action"] = MeetingNativeToolTransport.Str(fields?["action"]) is "list" or "get" or "set" ? fields!["action"]!.DeepClone() : "list",
            ["key"] = MeetingNativeToolTransport.Str(fields?["key"]) is { } key ? Own(key) ?? Withheld : Withheld,
            ["value"] = fields?["value"] is null ? null : Withheld
        };
        call["arguments"] = asObject is null ? safe.ToJsonString(MeetingNativeToolTransport.Wire) : safe;
    }

    /// <summary>The id of a setting, or the word that lists them all. Nothing else a model writes is the app's own.</summary>
    private static string? Own(string key) => key.Trim() == "all" ? "all" : ChatSettingsCatalog.Id(key);

    private void Mask(JsonObject owner, string field)
    {
        if (MeetingNativeToolTransport.Str(owner[field]) is not { } text) return;
        foreach (var word in _words) text = text.Replace(word, Withheld, StringComparison.OrdinalIgnoreCase);
        owner[field] = text;
    }

    private bool Mentions(JsonNode? node) => node switch
    {
        JsonObject fields => fields.Any(field => !Opaque.Contains(field.Key) && Mentions(field.Value)),
        JsonArray entries => entries.Any(Mentions),
        _ => MeetingNativeToolTransport.Str(node) is { } text && _words.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase))
    };
}
