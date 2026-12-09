// PitCrew's AI coach tools as an MCP server over stdio (newline-delimited JSON-RPC 2.0), for the command-line AI
// providers (the Codex CLI, AiChatService.Codex). One conversation: one coach, one session, read-only.
//
//   PitCrew.Mcp --db <telemetry.db> --session <id> --persona <Jack|Carlo|Fred|Ed|Max> [--lang en] [--log <calls.jsonl>]
//
// --log: every tool call with its result, one JSON line each, for the app's number guard and Jack's plan (the CLI's own
// output doesn't carry them). stdout is the protocol; anything for people goes to stderr.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

string? db = Arg("--db");
string persona = Arg("--persona") ?? "Jack";
int session = int.TryParse(Arg("--session"), out int s) ? s : 0;
string? logPath = Arg("--log");
if (db == null || !File.Exists(db))
{
    Console.Error.WriteLine($"PitCrew.Mcp: no database at '{db}'");
    return 2;
}

LocalizationService.Instance.SetLanguage(Arg("--lang") ?? "en");
var coachTools = new CoachTools(LocalTelemetryStore.OpenForReading(db));
var tools = coachTools.For(persona, session);

var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

while (await input.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    JsonObject? message;
    try { message = JsonNode.Parse(line) as JsonObject; }
    catch (JsonException)
    {
        Send(Error(null, -32700, "Parse error"));
        continue;
    }
    if (message == null) continue;
    var id = message["id"]?.DeepClone();
    string method = message["method"]?.GetValue<string>() ?? "";
    if (id == null) continue;   // a notification (notifications/initialized, cancelled): nothing to answer

    var parameters = message["params"] as JsonObject;
    Send(method switch
    {
        "initialize" => Result(id, new JsonObject
        {
            // The client's version when it sends one: this server uses nothing beyond tools
            ["protocolVersion"] = parameters?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18",
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "pitcrew", ["version"] = "1.0" },
            ["instructions"] = "PitCrew's data about the driver's sessions, read-only. Every number you say must come from these tools.",
        }),
        "ping" => Result(id, new JsonObject()),
        "tools/list" => Result(id, new JsonObject
        {
            ["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = t.Parameters.DeepClone(),
                // Nothing here writes: plan_next_session only checks a point, the app saves it
                ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["openWorldHint"] = false },
            }).ToArray()),
        }),
        "tools/call" => Call(id, parameters),
        _ => Error(id, -32601, $"Method not found: {method}"),
    });
}
return 0;

JsonObject Call(JsonNode id, JsonObject? parameters)
{
    string name = parameters?["name"]?.GetValue<string>() ?? "";
    string arguments = parameters?["arguments"]?.ToJsonString() ?? "{}";
    var watch = Stopwatch.StartNew();
    string result;
    bool failed = false;
    var tool = tools.FirstOrDefault(t => t.Name == name);
    if (tool == null)
    {
        result = ToolJson.Error($"no tool '{name}'");
        failed = true;
    }
    else
    {
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            result = ToolJson.Serialize(tool.Run(doc.RootElement.Clone()));
        }
        catch (Exception ex)
        {
            result = ToolJson.Error(ex.Message);
            failed = true;
        }
    }
    if (logPath != null)
    {
        var entry = new JsonObject { ["name"] = name, ["arguments"] = arguments, ["result"] = result, ["ms"] = watch.ElapsedMilliseconds, ["failed"] = failed };
        File.AppendAllText(logPath, entry.ToJsonString() + "\n", new UTF8Encoding(false));
    }
    return Result(id, new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result }),
        ["isError"] = failed,
    });
}

static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

static JsonObject Error(JsonNode? id, int code, string text) =>
    new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = text } };

void Send(JsonObject message) => output.WriteLine(message.ToJsonString());
