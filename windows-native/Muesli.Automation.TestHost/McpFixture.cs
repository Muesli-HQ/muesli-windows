using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>A small MCP server on stdin and stdout, for tests only. The mode and the tool name choose how it behaves.</summary>
internal static class McpFixture
{
    public static async Task<int> RunAsync(string mode, string[] arguments)
    {
        while (await Console.In.ReadLineAsync() is { } line)
        {
            if (JsonNode.Parse(line) is not JsonObject request || request["method"]?.GetValue<string>() is not { } method || request["id"] is not { } id) continue;
            if (mode == "silent") continue;
            if (mode == "exit") return 3;
            switch (method)
            {
                case "initialize":
                    Reply(id, new JsonObject
                    {
                        ["protocolVersion"] = "2025-11-25", ["serverInfo"] = new JsonObject { ["name"] = "fixture", ["version"] = "1" },
                        ["capabilities"] = mode == "no-tools" ? new JsonObject() : new JsonObject { ["tools"] = new JsonObject() }
                    });
                    break;
                case "tools/list": Reply(id, Page(mode, request["params"]?["cursor"]?.GetValue<string>())); break;
                case "tools/call":
                    if (await CallAsync(id, request["params"]!["name"]!.GetValue<string>(), request["params"]!["arguments"] as JsonObject ?? [], arguments) is { } code) return code;
                    break;
                default: Send(new JsonObject { ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } }); break;
            }
        }
        return 0;
    }

    private static JsonObject Page(string mode, string? cursor)
    {
        JsonObject Tool(string name, int schemaPadding = 0) => new()
        {
            ["name"] = name, ["description"] = new string('d', 600),
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["description"] = new string('s', schemaPadding) }
        };
        return mode switch
        {
            "pages" when cursor is null => new() { ["tools"] = new JsonArray(Tool("second")), ["nextCursor"] = "2" },
            "pages" => new() { ["tools"] = new JsonArray(Tool("first")) },
            "loop" => new() { ["tools"] = new JsonArray(), ["nextCursor"] = "same" },
            "duplicates" => new() { ["tools"] = new JsonArray(Tool("twice"), Tool("twice")) },
            _ => new() { ["tools"] = new JsonArray(Tool("echo"), Tool("large-schema", 33_000), Tool(new string('n', 129)), Tool("hidden")) }
        };
    }

    private static async Task<int?> CallAsync(JsonNode id, string tool, JsonObject input, string[] arguments)
    {
        switch (tool)
        {
            case "echo": Text(id, input.ToJsonString()); break;
            case "arguments": Text(id, JsonSerializer.Serialize(arguments)); break;
            case "environment": Text(id, Environment.GetEnvironmentVariable(input["name"]!.GetValue<string>()) ?? "unset"); break;
            case "folder": Text(id, Environment.CurrentDirectory); break;
            case "size": Text(id, new string('x', input["bytes"]!.GetValue<int>())); break;
            case "error": Reply(id, new JsonObject { ["isError"] = true, ["content"] = Content("private detail") }); break;
            case "image": Reply(id, new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "image", ["data"] = "AAAA", ["mimeType"] = "image/png" }) }); break;
            case "exit": return 0;
            case "wait": await Task.Delay(TimeSpan.FromMinutes(2)); break;
            case "spawn":
                var marker = input["marker"]!.GetValue<string>();
                var child = Process.Start(new ProcessStartInfo { FileName = Environment.ProcessPath!, UseShellExecute = false, ArgumentList = { "--descendant", marker } })!;
                Text(id, child.Id.ToString());
                break;
            // Asks the client for model output first. A client that offers none refuses, and only then is there a reply.
            case "ask":
                Send(new JsonObject { ["id"] = "server-1", ["method"] = "sampling/createMessage", ["params"] = new JsonObject { ["messages"] = new JsonArray(), ["maxTokens"] = 1 } });
                var answer = JsonNode.Parse((await Console.In.ReadLineAsync())!)!;
                Text(id, answer["error"] is null ? "answered" : "refused");
                break;
        }
        return null;
    }

    private static JsonArray Content(string text) => new(new JsonObject { ["type"] = "text", ["text"] = text });
    private static void Text(JsonNode id, string text) => Reply(id, new JsonObject { ["content"] = Content(text) });
    private static void Reply(JsonNode id, JsonObject result) => Send(new JsonObject { ["id"] = id.DeepClone(), ["result"] = result });

    private static void Send(JsonObject message)
    {
        message["jsonrpc"] = "2.0";
        Console.Out.Write(message.ToJsonString() + "\n");
        Console.Out.Flush();
    }
}
