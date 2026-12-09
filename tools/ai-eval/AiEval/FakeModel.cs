using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// A scripted model in OpenAI's format (--fake), to run the whole eval without a provider or its cost: it looks things up
/// the way a coach would (the overview and his own tool), Jack plans his worst corner, and the answer uses only numbers
/// from the tool results. Carlo's first answer carries a made-up tyre pressure, so every fake run goes once through the
/// number guard's check. English only: it tests the harness, not a coach.
/// </summary>
sealed class FakeModel : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string requestText = await request.Content!.ReadAsStringAsync(ct);
        var body = JsonNode.Parse(requestText)!.AsObject();
        var messages = body["messages"]!.AsArray();
        var tools = (body["tools"] as JsonArray)?.Select(t => t!["function"]!["name"]!.GetValue<string>()).ToHashSet() ?? new HashSet<string>();
        bool mayCall = body["tool_choice"]?.GetValue<string>() != "none" && tools.Count > 0;

        // What was looked up so far: each tool call's name with its result
        var names = new Dictionary<string, string>();
        foreach (var m in messages.OfType<JsonObject>())
            if (m["tool_calls"] is JsonArray calls)
                foreach (var c in calls.OfType<JsonObject>()) names[c["id"]!.GetValue<string>()] = c["function"]!["name"]!.GetValue<string>();
        var results = messages.OfType<JsonObject>()
            .Where(m => m["role"]?.GetValue<string>() == "tool")
            .Select(m => (Name: names.GetValueOrDefault(m["tool_call_id"]!.GetValue<string>(), ""), Json: m["content"]!.GetValue<string>()))
            .ToList();
        bool check = messages.OfType<JsonObject>().LastOrDefault(m => m["role"]?.GetValue<string>() == "user")?["content"]?.GetValue<string>()
                         ?.Contains("NUMBER CHECK") == true;

        string coach = tools.Contains("corner_stats") ? "Jack" : tools.Contains("tyres_brakes") ? "Carlo" : "Fred";
        string own = coach switch { "Jack" => "corner_stats", "Carlo" => "tyres_brakes", _ => "race_state" };

        if (mayCall && !results.Any(r => r.Name == own))
            return Calls(requestText, ("session_overview", "{}"), (own, "{}"));
        var worst = Worst(results);
        if (mayCall && coach == "Jack" && tools.Contains("plan_next_session") && worst != null && !results.Any(r => r.Name == "plan_next_session"))
            return Calls(requestText, ("plan_next_session", $$"""{"corner":{{worst.Value.Corner}},"aspect":"minimum_speed","why":"Most time lost there."}"""));

        var text = new StringBuilder();
        if (Find(results, "session_overview") is { } overview && overview.TryGetProperty("best_lap", out var best))
            text.Append($"Your best lap was {best.GetString()}. ");
        if (coach == "Jack" && worst != null)
            text.Append($"Turn {worst.Value.Corner} costs you {worst.Value.Lost} s against your best pass. Next time we start at turn {worst.Value.Corner}.");
        if (coach == "Carlo")
        {
            if (Find(results, "tyres_brakes") is { } tyres && tyres.TryGetProperty("wear_this_session_pct", out var wear) && wear.ValueKind == JsonValueKind.Array)
                text.Append($"The front left wore {wear[0].GetRawText()} percent this session. ");
            if (!check) text.Append("Aim for 1.23 bar in every tyre.");
        }
        if (coach == "Fred" && Find(results, "race_state") is { } race)
            text.Append(race.TryGetProperty("finish_position", out var finish) ? $"P{finish.GetRawText()} at the flag." : "A session to build on.");
        return Answer(requestText, text.Length > 0 ? text.ToString().Trim() : "Nothing to add today.");
    }

    private static JsonElement? Find(List<(string Name, string Json)> results, string name) =>
        results.LastOrDefault(r => r.Name == name) is { Json: not null } r && r.Json.StartsWith("{") ? JsonDocument.Parse(r.Json).RootElement : null;

    /// <summary>The corner with the most time lost in corner_stats, with that number as the tool wrote it.</summary>
    private static (int Corner, string Lost)? Worst(List<(string Name, string Json)> results)
    {
        if (Find(results, "corner_stats") is not { } stats || !stats.TryGetProperty("corners", out var corners)) return null;
        foreach (var c in corners.EnumerateArray())
            if (c.TryGetProperty("time_lost_s", out var lost)) return (c.GetProperty("corner").GetInt32(), lost.GetRawText());
        return null;
    }

    private static int calls;

    private static HttpResponseMessage Calls(string request, params (string Name, string Arguments)[] tools) => Reply(request, new JsonObject
    {
        ["role"] = "assistant",
        ["content"] = null,
        ["tool_calls"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
        {
            ["id"] = $"fake{Interlocked.Increment(ref calls)}",
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = t.Name, ["arguments"] = t.Arguments },
        }).ToArray()),
    }, "tool_calls", 20 * tools.Length);

    private static HttpResponseMessage Answer(string request, string text) =>
        Reply(request, new JsonObject { ["role"] = "assistant", ["content"] = text }, "stop", text.Length / 4);

    private static HttpResponseMessage Reply(string request, JsonObject message, string finish, int outTokens)
    {
        var json = new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["message"] = message, ["finish_reason"] = finish }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = request.Length / 4, ["completion_tokens"] = outTokens },
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
