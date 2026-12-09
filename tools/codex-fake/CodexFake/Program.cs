// A stand-in for the Codex CLI (AiChatService.CodexPath), for tests without Codex or a ChatGPT login.
//
//   codex login status      exit 0 ("logged in"), or 1 with CODEX_FAKE_LOGGED_OUT=1
//   codex exec ... -        checks PitCrew's safety flags (exit 2 when one is missing), starts the MCP server from the
//                           -c mcp_servers.pitcrew settings as Codex would, calls PitCrew's tools over MCP, and answers
//                           with numbers from their results (to -o and stdout)
//
// For the tests: CODEX_FAKE_INVENT=1 adds a made-up tyre pressure to the first answer (the number guard asks again with
// "NUMBER CHECK" in the question), CODEX_FAKE_FAIL=1 fails like a lost login, CODEX_FAKE_SLEEP=<s> waits first,
// CODEX_FAKE_ARGS=<file> writes the arguments it got, one per line.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

Console.OutputEncoding = new UTF8Encoding(false);
if (Environment.GetEnvironmentVariable("CODEX_FAKE_ARGS") is { Length: > 0 } argsFile) File.WriteAllLines(argsFile, args);
if (args.Length >= 2 && args[0] == "login" && args[1] == "status")
{
    bool loggedOut = Environment.GetEnvironmentVariable("CODEX_FAKE_LOGGED_OUT") == "1";
    Console.WriteLine(loggedOut ? "Not logged in" : "Logged in using ChatGPT");
    return loggedOut ? 1 : 0;
}
if (args.Length == 0 || args[0] != "exec") { Console.Error.WriteLine("fake codex: only 'exec' and 'login status'"); return 2; }
if (int.TryParse(Environment.GetEnvironmentVariable("CODEX_FAKE_SLEEP"), out int sleep)) Thread.Sleep(sleep * 1000);
if (Environment.GetEnvironmentVariable("CODEX_FAKE_FAIL") == "1") { Console.Error.WriteLine("error: Not logged in. Run codex login."); return 1; }

// ── PitCrew's safety flags, all of them ──
var config = new Dictionary<string, string>();
for (int i = 0; i < args.Length - 1; i++)
    if (args[i] == "-c" && args[i + 1].IndexOf('=') is int eq and > 0) config[args[i + 1][..eq]] = args[i + 1][(eq + 1)..];
string? Flag(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
var missing = new List<string>();
foreach (var flag in new[] { "--ephemeral", "--skip-git-repo-check", "--ignore-user-config" })
    if (!args.Contains(flag)) missing.Add(flag);
if (Flag("--sandbox") != "read-only") missing.Add("--sandbox read-only");
if (config.GetValueOrDefault("approval_policy") != "\"never\"") missing.Add("approval_policy=never");
if (config.GetValueOrDefault("features.shell_tool") != "false") missing.Add("features.shell_tool=false");
if (config.GetValueOrDefault("web_search") != "\"disabled\"") missing.Add("web_search=disabled");
if (config.GetValueOrDefault("tools.view_image") != "false") missing.Add("tools.view_image=false");
if (args[^1] != "-") missing.Add("prompt on stdin (-)");
string? work = Flag("-C"), answerFile = Flag("-o");
if (work == null || !Directory.Exists(work) || Directory.EnumerateFileSystemEntries(work).Any()) missing.Add("-C an empty folder");
if (answerFile == null) missing.Add("-o");
string instructions = config.TryGetValue("model_instructions_file", out var ip) && File.Exists(TomlString(ip)) ? File.ReadAllText(TomlString(ip)) : "";
if (instructions.Length == 0) missing.Add("model_instructions_file");
if (missing.Count > 0) { Console.Error.WriteLine("fake codex: missing " + string.Join(", ", missing)); return 2; }

string prompt = Console.In.ReadToEnd();
bool check = prompt.Contains("NUMBER CHECK");
var results = new Dictionary<string, JsonElement>();

// ── PitCrew's MCP server, as Codex starts it ──
if (config.TryGetValue("mcp_servers.pitcrew.command", out var command))
{
    var start = new ProcessStartInfo(TomlString(command))
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true,
    };
    foreach (var a in TomlArray(config.GetValueOrDefault("mcp_servers.pitcrew.args") ?? "[]")) start.ArgumentList.Add(a);
    using var server = Process.Start(start)!;
    int id = 0;
    JsonObject Ask(string method, JsonObject? parameters)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++id, ["method"] = method };
        if (parameters != null) request["params"] = parameters;
        server.StandardInput.WriteLine(request.ToJsonString());
        server.StandardInput.Flush();
        var line = server.StandardOutput.ReadLine() ?? throw new InvalidOperationException("server closed: " + server.StandardError.ReadToEnd());
        var reply = JsonNode.Parse(line)!.AsObject();
        if (reply["id"]?.GetValue<int>() != id) throw new InvalidOperationException("answer to another request: " + line);
        return reply;
    }
    var init = Ask("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "codex-fake", ["version"] = "1" } });
    if (init["result"]?["capabilities"]?["tools"] == null) { Console.Error.WriteLine("fake codex: server has no tools capability"); return 3; }
    server.StandardInput.WriteLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    var names = Ask("tools/list", null)["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet();

    JsonElement Call(string name, JsonObject arguments)
    {
        var reply = Ask("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });
        var text = reply["result"]!["content"]![0]!["text"]!.GetValue<string>();
        return results[name] = JsonDocument.Parse(text).RootElement.Clone();
    }
    Call("session_overview", new JsonObject());
    if (names.Contains("corner_stats"))
    {
        var stats = Call("corner_stats", new JsonObject());
        if (names.Contains("plan_next_session") && Worst(stats) is { } worst)
            Call("plan_next_session", new JsonObject { ["corner"] = worst.Corner, ["aspect"] = "minimum_speed", ["why"] = "Most time lost there." });
    }
    server.StandardInput.Close();
    server.WaitForExit(5000);
}

// ── The answer: numbers from the tool results only (except the invented one, on request) ──
var answer = new StringBuilder();
if (results.TryGetValue("session_overview", out var overview) && overview.TryGetProperty("best_lap", out var best))
    answer.Append($"Your best lap was {best.GetString()}. ");
if (results.TryGetValue("corner_stats", out var corners) && Worst(corners) is { } w)
    answer.Append($"Turn {w.Corner} costs you {w.Lost} s against your best pass. ");
if (!check && Environment.GetEnvironmentVariable("CODEX_FAKE_INVENT") == "1") answer.Append("Aim for 1.23 bar in every tyre.");
if (answer.Length == 0) answer.Append("Keep working on smooth inputs.");
File.WriteAllText(answerFile!, answer.ToString().Trim());
Console.WriteLine(answer.ToString().Trim());
return 0;

static (int Corner, string Lost)? Worst(JsonElement stats)
{
    if (!stats.TryGetProperty("corners", out var list)) return null;
    foreach (var c in list.EnumerateArray())
        if (c.TryGetProperty("time_lost_s", out var lost)) return (c.GetProperty("corner").GetInt32(), lost.GetRawText());
    return null;
}

// TOML as PitCrew writes it: 'literal' or "basic" strings, and arrays of them
static string TomlString(string value) => TomlArray("[" + value + "]").Single();

static List<string> TomlArray(string value)
{
    var items = new List<string>();
    int i = value.IndexOf('[') + 1;
    while (i < value.Length && value[i] != ']')
    {
        char quote = value[i];
        if (quote is ',' or ' ') { i++; continue; }
        var sb = new StringBuilder();
        for (i++; value[i] != quote; i++)
        {
            if (quote == '"' && value[i] == '\\')
            {
                i++;
                sb.Append(value[i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => value[i] });
            }
            else sb.Append(value[i]);
        }
        items.Add(sb.ToString());
        i++;
    }
    return items;
}
