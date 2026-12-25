using System.Text.Json;
using System.Text.Json.Nodes;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.Services;

public static class FinishedAnswer
{
    public static JsonObject Parse(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject ?? throw new SummaryProviderException("malformed-response"); }
        catch (JsonException) { throw new SummaryProviderException("malformed-response"); }
    }

    public static string FromResponses(JsonObject response, JsonArray? streamedItems = null, string streamedText = "")
    {
        if (UnfinishedReason(response) is { } reason) throw new SummaryProviderException(reason);
        foreach (var items in new[] { response["output"] as JsonArray, streamedItems })
        {
            var messages = (items ?? []).OfType<JsonObject>().Where(item => Str(item["type"]) is null or "message").ToList();
            if (messages.SelectMany(Parts).Any(part => Str(part["type"]) == "refusal")) throw new SummaryProviderException("refused");
            var answers = messages.Select(message => (Phase: Str(message["phase"]), Text: string.Concat(Parts(message).Select(part => Str(part["text"])))))
                .Where(answer => answer.Text.Trim().Length > 0).ToList();
            if (answers.Count > 0) return (answers.LastOrDefault(answer => answer.Phase == "final_answer").Text ?? answers[^1].Text).Trim();
        }
        return NotEmpty(streamedText);
    }

    public static string? UnfinishedReason(JsonObject response)
    {
        if (response["error"] is not null) return "provider-error";
        return Str(response["status"]) switch
        {
            null or "completed" => null,
            "incomplete" => Str((response["incomplete_details"] as JsonObject)?["reason"]) switch
            {
                "max_output_tokens" => "output-limit-reached",
                "content_filter" => "refused",
                _ => "incomplete-response"
            },
            _ => "provider-error"
        };
    }

    public static string FromChatCompletion(JsonObject reply)
    {
        if (reply["error"] is JsonObject error)
            throw new SummaryProviderException(error["code"] is JsonValue code && code.TryGetValue<int>(out var status) ? $"http-{status}" : "provider-error");
        var choice = (reply["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
        switch (Str(choice?["finish_reason"]))
        {
            case "length": throw new SummaryProviderException("output-limit-reached");
            case "content_filter": throw new SummaryProviderException("refused");
            case "error": throw new SummaryProviderException("provider-error");
        }
        var message = choice?["message"] as JsonObject;
        if (Str(message?["refusal"]) is { Length: > 0 }) throw new SummaryProviderException("refused");
        return NotEmpty(message?["content"] is JsonArray parts
            ? string.Concat(parts.OfType<JsonObject>().Select(part => Str(part["text"])))
            : Str(message?["content"]));
    }

    public static string FromOllama(JsonObject reply)
    {
        if (reply["error"] is not null) throw new SummaryProviderException("provider-error");
        if (Str(reply["done_reason"]) == "length") throw new SummaryProviderException("output-limit-reached");
        if (reply["done"] is JsonValue done && done.TryGetValue<bool>(out var finished) && !finished) throw new SummaryProviderException("incomplete-response");
        return NotEmpty(Str((reply["message"] as JsonObject)?["content"]));
    }

    private static string NotEmpty(string? text) =>
        string.IsNullOrWhiteSpace(text) ? throw new SummaryProviderException("empty-response") : text.Trim();

    private static IEnumerable<JsonObject> Parts(JsonObject message) => (message["content"] as JsonArray ?? []).OfType<JsonObject>();

    private static string? Str(JsonNode? node) => MeetingNativeToolTransport.Str(node);
}
