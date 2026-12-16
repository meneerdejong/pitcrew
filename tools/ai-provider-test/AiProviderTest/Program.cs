// Tests the AI provider layer against a fake HTTP handler (no API keys needed).
//
//   AiProviderTest          all offline tests
//   AiProviderTest --live   plus: read OpenRouter's public model catalogue and check our defaults exist in it
using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

// The tool calls are logged; keep a test run out of the real logs (AppLog)
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(Path.GetTempPath(), "pitcrew-ai-provider-test-logs"));

var live = args.Contains("--live");
int passed = 0, failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}" + (!ok && detail != null ? $"\n        {detail}" : ""));
}

void Section(string title) => Console.WriteLine($"\n== {title}");

(AiChatService Svc, FakeHandler Http) NewService(string provider, string? model = null)
{
    var http = new FakeHandler();
    var svc = new AiChatService(http);
    svc.Configure(provider, "test-key", model: model);
    return (svc, http);
}

static string OpenAiReply(string text, string finish = "stop") => JsonSerializer.Serialize(new
{
    choices = new[] { new { message = new { role = "assistant", content = text }, finish_reason = finish } }
});

LocalizationService.Instance.SetLanguage("en");

// ── Defaults and configuration ─────────────────────────────────────────────────────────
Section("Configuration");
{
    var svc = new AiChatService(new FakeHandler());
    svc.Configure("openai", "k");
    Check("OpenAI default model", svc.Model == "gpt-6-luna", svc.Model);
    svc.Configure("anthropic", "k");
    Check("Anthropic default model", svc.Model == "claude-sonnet-5", svc.Model);
    svc.Configure("gemini", "k");
    Check("Gemini default model", svc.Model == "gemini-3.8-flash", svc.Model);
    svc.Configure("openrouter", "k");
    Check("OpenRouter default model", svc.Model == "openai/gpt-6-luna", svc.Model);
    svc.Configure("openai", "k", model: "gpt-6-sol");
    Check("chosen model wins over the default", svc.Model == "gpt-6-sol", svc.Model);
    svc.Configure("gemini", "k", model: "models/gemini-3.8-pro");
    Check("Gemini 'models/' prefix is stripped", svc.Model == "gemini-3.8-pro", svc.Model);
    svc.Configure("ollama", "", "http://localhost:11434", "qwen3");
    Check("Ollama uses its own model", svc.Model == "qwen3", svc.Model);
    svc.Configure("openai", "k", model: "  gpt-6-astra  ");
    Check("model is trimmed", svc.Model == "gpt-6-astra", svc.Model);
}

Section("API key handling");
{
    var svc = new AiChatService(new FakeHandler());
    svc.Configure("openai", "key-1");
    svc.Configure("openai", null, model: "gpt-6-sol");
    Check("null key keeps the saved key for the same provider", svc.HasApiKey && svc.IsConfigured);
    svc.Configure("anthropic", null);
    Check("a key is never carried over to another provider", !svc.HasApiKey && !svc.IsConfigured);
    svc.Configure("openrouter", "k");
    Check("OpenRouter needs a key to be configured", svc.IsConfigured);
    svc.Configure("ollama", "");
    Check("Ollama needs no key", svc.IsConfigured);
}

// ── Request shapes ─────────────────────────────────────────────────────────────────────
Section("OpenAI request");
{
    var (svc, http) = NewService("openai");
    http.ReplyOk(OpenAiReply("Brake later!"));
    var reply = await svc.ChatAsync("Jack", "How do I take turn 1?");
    var call = http.Calls[0];
    var body = call.Json;
    Check("reply text", reply == "Brake later!", reply);
    Check("URL", call.Url == "https://api.openai.com/v1/chat/completions", call.Url);
    Check("bearer header", call.Headers["Authorization"] == "Bearer test-key");
    Check("model from settings", body.GetProperty("model").GetString() == "gpt-6-luna");
    Check("max_completion_tokens = 200", body.GetProperty("max_completion_tokens").GetInt32() == 200);
    Check("no legacy max_tokens", !body.TryGetProperty("max_tokens", out _));
    Check("no temperature (reasoning models reject it)", !body.TryGetProperty("temperature", out _));
    Check("system prompt first, user message last",
        body.GetProperty("messages")[0].GetProperty("role").GetString() == "system"
        && body.GetProperty("messages")[1].GetProperty("content").GetString() == "How do I take turn 1?");
}

Section("OpenAI reasoning model that starves its answer");
{
    var (svc, http) = NewService("openai", "gpt-6-astra");
    http.ReplyOk(OpenAiReply("", "length")).ReplyOk(OpenAiReply("Late apex."));
    var reply = await svc.ChatAsync("Jack", "Tip?");
    Check("retried and answered", reply == "Late apex.", reply);
    Check("two calls", http.Calls.Count == 2, http.Calls.Count.ToString());
    Check("first call used the short budget", http.Calls[0].Json.GetProperty("max_completion_tokens").GetInt32() == 200);
    Check("retry got thinking room", http.Calls[1].Json.GetProperty("max_completion_tokens").GetInt32() == 200 + 4096);

    http.ReplyOk(OpenAiReply("Trail brake."));
    var again = await svc.ChatAsync("Jack", "Another?");
    Check("next question goes straight to the bigger budget (no wasted call)",
        again == "Trail brake." && http.Calls.Count == 3
        && http.Calls[2].Json.GetProperty("max_completion_tokens").GetInt32() == 200 + 4096);
}

Section("Empty answer even after the retry");
{
    var (svc, http) = NewService("openai");
    http.ReplyOk(OpenAiReply("", "length")).ReplyOk(OpenAiReply("", "length"));
    var reply = await svc.ChatAsync("Jack", "Tip?");
    Check("friendly message, no crash", reply.Contains("no answer") && reply.Contains("OpenAI") && reply.Contains("gpt-6-luna"), reply);
    Check("gave up after one retry", http.Calls.Count == 2, http.Calls.Count.ToString());
}

Section("Anthropic request");
{
    var (svc, http) = NewService("anthropic");
    http.ReplyOk("""{"content":[{"type":"text","text":"Smooth inputs."}],"stop_reason":"end_turn"}""");
    var reply = await svc.ChatAsync("Jack", "Tip?");
    var call = http.Calls[0];
    var body = call.Json;
    Check("reply text", reply == "Smooth inputs.", reply);
    Check("URL", call.Url == "https://api.anthropic.com/v1/messages", call.Url);
    Check("x-api-key + version headers", call.Headers["x-api-key"] == "test-key" && call.Headers["anthropic-version"] == "2023-06-01");
    Check("model from settings", body.GetProperty("model").GetString() == "claude-sonnet-5");
    Check("max_tokens = 200", body.GetProperty("max_tokens").GetInt32() == 200);
    Check("no temperature (removed on current Claude models)", !body.TryGetProperty("temperature", out _));
    Check("system prompt sent separately", body.GetProperty("system").GetString()!.Length > 10);
}

Section("Anthropic thinking blocks");
{
    var (svc, http) = NewService("anthropic");
    http.ReplyOk("""{"content":[{"type":"thinking","thinking":""},{"type":"text","text":"Brake earlier."}],"stop_reason":"end_turn"}""");
    var reply = await svc.ChatAsync("Jack", "Tip?");
    Check("answer is found after a leading thinking block", reply == "Brake earlier.", reply);

    var (svc2, http2) = NewService("anthropic", "claude-opus-5-5");
    http2.ReplyOk("""{"content":[{"type":"thinking","thinking":""}],"stop_reason":"max_tokens"}""")
         .ReplyOk("""{"content":[{"type":"thinking","thinking":""},{"type":"text","text":"Carry more speed."}],"stop_reason":"end_turn"}""");
    var reply2 = await svc2.ChatAsync("Jack", "Tip?");
    Check("thinking ate the budget → retried with room", reply2 == "Carry more speed."
        && http2.Calls[1].Json.GetProperty("max_tokens").GetInt32() == 200 + 4096, reply2);
}

Section("Gemini request");
{
    var (svc, http) = NewService("gemini");
    http.ReplyOk("""{"candidates":[{"content":{"parts":[{"text":"Hold the line."}]},"finishReason":"STOP"}]}""");
    var reply = await svc.ChatAsync("Jack", "Tip?");
    var call = http.Calls[0];
    var body = call.Json;
    Check("reply text", reply == "Hold the line.", reply);
    Check("URL has the configured model", call.Url == "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.8-flash:generateContent", call.Url);
    Check("key is in a header, not in the URL", call.Headers["x-goog-api-key"] == "test-key" && !call.Url.Contains("key="));
    Check("maxOutputTokens = 200", body.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32() == 200);
    Check("no temperature", !body.GetProperty("generationConfig").TryGetProperty("temperature", out _));
    Check("system_instruction present", body.TryGetProperty("system_instruction", out _));
}

Section("Gemini thinking");
{
    var (svc, http) = NewService("gemini", "models/gemini-3.8-flash");
    http.ReplyOk("""{"candidates":[{"content":{"parts":[{"text":"Let me think about the line…","thought":true},{"text":"Wide entry."}]},"finishReason":"STOP"}]}""");
    var reply = await svc.ChatAsync("Jack", "Tip?");
    Check("thought parts are not spoken", reply == "Wide entry.", reply);
    Check("'models/' prefix not doubled in the URL", http.Calls[0].Url.Contains("/models/gemini-3.8-flash:generateContent"), http.Calls[0].Url);

    var (svc2, http2) = NewService("gemini");
    http2.ReplyOk("""{"candidates":[{"finishReason":"MAX_TOKENS"}]}""")
         .ReplyOk("""{"candidates":[{"content":{"parts":[{"text":"Patience on throttle."}]},"finishReason":"STOP"}]}""");
    var reply2 = await svc2.ChatAsync("Jack", "Tip?");
    Check("candidate without content/parts no longer throws; retried with room",
        reply2 == "Patience on throttle." && http2.Calls[1].Json.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32() == 200 + 4096, reply2);
}

Section("OpenRouter request");
{
    var (svc, http) = NewService("openrouter");
    http.ReplyOk(OpenAiReply("Rotate the car earlier."));
    var reply = await svc.ChatAsync("Jack", "Tip?");
    var call = http.Calls[0];
    var body = call.Json;
    Check("reply text", reply == "Rotate the car earlier.", reply);
    Check("URL", call.Url == "https://openrouter.ai/api/v1/chat/completions", call.Url);
    Check("bearer header", call.Headers["Authorization"] == "Bearer test-key");
    Check("app attribution headers", call.Headers["HTTP-Referer"].StartsWith("https://") && call.Headers["X-OpenRouter-Title"] == "PitCrew");
    Check("vendor-prefixed model id from settings", body.GetProperty("model").GetString() == "openai/gpt-6-luna");
    Check("uses max_tokens (OpenRouter's parameter)", body.GetProperty("max_tokens").GetInt32() == 200 && !body.TryGetProperty("max_completion_tokens", out _));
    Check("no temperature", !body.TryGetProperty("temperature", out _));

    var (svc2, http2) = NewService("openrouter", "anthropic/claude-sonnet-5");
    http2.ReplyOk("""{"error":{"code":502,"message":"Provider returned error"}}""");
    var errReply = await svc2.ChatAsync("Jack", "Tip?");
    Check("upstream error delivered as HTTP 200 is reported, not swallowed", errReply.Contains("OpenRouter") && errReply.Contains("Provider returned error"), errReply);
}

Section("Errors");
{
    var (svc, http) = NewService("openai", "gpt-does-not-exist");
    http.Reply(HttpStatusCode.NotFound, """{"error":{"message":"The model `gpt-does-not-exist` does not exist"}}""");
    var reply = await svc.ChatAsync("Jack", "Tip?");
    Check("unknown model → readable provider error", reply.Contains("OpenAI") && reply.Contains("NotFound") && reply.Contains("does not exist"), reply);

    var (svc2, http2) = NewService("anthropic");
    http2.Reply(HttpStatusCode.TooManyRequests, "{}").ReplyOk("""{"content":[{"type":"text","text":"Back on it."}],"stop_reason":"end_turn"}""");
    var reply2 = await svc2.ChatAsync("Jack", "Tip?");   // waits out the 2 s back-off
    Check("429 is retried", reply2 == "Back on it." && http2.Calls.Count == 2, reply2);
}

// ── Image (Gemini) — its output is spoken, so error text must keep its English markers ──
Section("Gemini image call");
{
    var (svc, http) = NewService("gemini");
    http.Reply(HttpStatusCode.BadRequest, """{"error":"bad"}""");
    var err = await svc.ChatWithImageAsync("Jack", "look", new byte[] { 1, 2, 3 });
    Check("HTTP error keeps the 'Error…' prefix the caller filters on", err.StartsWith("Error from Gemini"), err);
    Check("image was sent inline", http.Calls[0].Body.Contains("inline_data"));

    var (svc2, http2) = NewService("gemini");
    http2.ReplyOk("""{"candidates":[{"finishReason":"MAX_TOKENS"}]}""")
         .ReplyOk("""{"candidates":[{"content":{"parts":[{"text":"Understeer — lift a little."}]},"finishReason":"STOP"}]}""");
    var ok = await svc2.ChatWithImageAsync("Jack", "look", new byte[] { 1, 2, 3 });
    Check("starved image answer is retried too", ok == "Understeer — lift a little." && http2.Calls.Count == 2
        && http2.Calls[1].Json.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32() == 250 + 4096, ok);

    var (svc3, http3) = NewService("gemini");
    http3.ReplyOk("""{"candidates":[{"finishReason":"MAX_TOKENS"}]}""").ReplyOk("""{"candidates":[{"finishReason":"MAX_TOKENS"}]}""");
    var empty = await svc3.ChatWithImageAsync("Jack", "look", new byte[] { 1 });
    Check("empty answer is an 'Error…' string, never spoken", empty.StartsWith("Error"), empty);
}

// ── Tool calling (Docs/PLAN-AI-COACHING.md, part 3) ────────────────────────────────────
var seenArgs = new List<string>();
AiTool LapTool() => new("lap_list", "Every lap.", ToolSchema.None(), a => { seenArgs.Add(a.GetRawText()); return new { laps = new[] { new { lap = 1, time_s = 90.5 } } }; });
AiTool CornerTool() => new("corner_stats", "Corners.", ToolSchema.Object(("corner", ToolSchema.Integer("The corner."), false)),
    a => new { corner = a.TryGetProperty("corner", out var c) ? c.GetInt32() : 0, time_lost_s = 0.3 });
AiTool[] Tools() => new[] { LapTool(), CornerTool() };

static string OpenAiToolCall(string id, string name, string arguments) => JsonSerializer.Serialize(new
{
    choices = new[] { new { message = new { role = "assistant", content = (string?)null,
        tool_calls = new[] { new { id, type = "function", function = new { name, arguments } } } }, finish_reason = "tool_calls" } }
});

Section("Tools: OpenAI");
{
    var (svc, http) = NewService("openai");
    http.ReplyOk(OpenAiToolCall("call_1", "corner_stats", """{"corner":4}""")).ReplyOk(OpenAiReply("Turn 4 costs you three tenths."));
    var reply = await svc.ChatWithToolsAsync("Jack", "Where do I lose time?", Tools());
    Check("answer after the tool round", reply.Text == "Turn 4 costs you three tenths." && !reply.Failed && reply.Rounds == 2, reply.Text);
    Check("the call is recorded with its result", reply.Calls.Count == 1 && reply.Calls[0].Name == "corner_stats"
        && reply.Calls[0].Result.Contains("\"corner\":4") && !reply.Calls[0].Failed, reply.Calls.FirstOrDefault()?.Result);

    var first = http.Calls[0].Json;
    var tool = first.GetProperty("tools")[1];
    Check("tools sent as functions with a JSON schema", tool.GetProperty("type").GetString() == "function"
        && tool.GetProperty("function").GetProperty("name").GetString() == "corner_stats"
        && tool.GetProperty("function").GetProperty("parameters").GetProperty("properties").TryGetProperty("corner", out _));
    Check("tool_choice auto", first.GetProperty("tool_choice").GetString() == "auto");
    Check("answer budget 600 (max_completion_tokens)", first.GetProperty("max_completion_tokens").GetInt32() == 600);
    Check("the tool rule is in the system prompt", first.GetProperty("messages")[0].GetProperty("content").GetString()!.Contains("TOOLS:"));

    var messages = http.Calls[1].Json.GetProperty("messages");
    int n = messages.GetArrayLength();
    Check("the assistant's tool call goes back", messages[n - 2].GetProperty("tool_calls")[0].GetProperty("id").GetString() == "call_1");
    Check("the result answers that call id", messages[n - 1].GetProperty("role").GetString() == "tool"
        && messages[n - 1].GetProperty("tool_call_id").GetString() == "call_1"
        && messages[n - 1].GetProperty("content").GetString()!.Contains("time_lost_s"));

    http.ReplyOk(OpenAiReply("Same idea."));
    await svc.ChatAsync("Jack", "And turn 5?");
    var later = http.Calls[2].Json.GetProperty("messages");
    Check("history keeps only the question and the answer, not the tool calls", later.GetArrayLength() == 4
        && later[1].GetProperty("content").GetString() == "Where do I lose time?"
        && later[2].GetProperty("content").GetString() == "Turn 4 costs you three tenths.", later.GetRawText());
}

Section("Tools: Anthropic");
{
    var (svc, http) = NewService("anthropic");
    http.ReplyOk("""
        {"content":[{"type":"thinking","thinking":"","signature":"sig-123"},{"type":"text","text":"Let me look."},
                    {"type":"tool_use","id":"toolu_1","name":"corner_stats","input":{"corner":4}}],"stop_reason":"tool_use"}
        """).ReplyOk("""{"content":[{"type":"text","text":"Brake earlier into 4."}],"stop_reason":"end_turn"}""");
    var reply = await svc.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("answer is the last round's text only (no 'Let me look.')", reply.Text == "Brake earlier into 4.", reply.Text);
    var first = http.Calls[0].Json;
    Check("tools with input_schema, tool_choice auto", first.GetProperty("tools")[0].GetProperty("input_schema").GetProperty("type").GetString() == "object"
        && first.GetProperty("tool_choice").GetProperty("type").GetString() == "auto");
    Check("system prompt carries the tool rule", first.GetProperty("system").GetString()!.Contains("TOOLS:"));
    var messages = http.Calls[1].Json.GetProperty("messages");
    var assistant = messages[1];
    Check("assistant content goes back whole, thinking signature included", assistant.GetProperty("role").GetString() == "assistant"
        && assistant.GetProperty("content")[0].GetProperty("signature").GetString() == "sig-123"
        && assistant.GetProperty("content")[2].GetProperty("id").GetString() == "toolu_1");
    var result = messages[2].GetProperty("content")[0];
    Check("tool_result for toolu_1 in a user turn", messages[2].GetProperty("role").GetString() == "user"
        && result.GetProperty("type").GetString() == "tool_result" && result.GetProperty("tool_use_id").GetString() == "toolu_1"
        && result.GetProperty("content").GetString()!.Contains("\"corner\":4") && !result.TryGetProperty("is_error", out _));
}

Section("Tools: Gemini");
{
    var (svc, http) = NewService("gemini");
    http.ReplyOk("""{"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"lap_list","args":{}},"thoughtSignature":"ts-9"}]},"finishReason":"STOP"}]}""")
        .ReplyOk("""{"candidates":[{"content":{"parts":[{"text":"thinking…","thought":true},{"text":"Lap one was your best."}]},"finishReason":"STOP"}]}""");
    var reply = await svc.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("answer without the thought part", reply.Text == "Lap one was your best.", reply.Text);
    var first = http.Calls[0].Json;
    var declarations = first.GetProperty("tools")[0].GetProperty("functionDeclarations");
    Check("a tool without arguments has no 'parameters' (Gemini rejects an empty object)", !declarations[0].TryGetProperty("parameters", out _)
        && declarations[1].GetProperty("parameters").GetProperty("properties").TryGetProperty("corner", out _));
    Check("function calling AUTO", first.GetProperty("toolConfig").GetProperty("functionCallingConfig").GetProperty("mode").GetString() == "AUTO");
    var contents = http.Calls[1].Json.GetProperty("contents");
    Check("model turn goes back with its thought signature", contents[1].GetProperty("role").GetString() == "model"
        && contents[1].GetProperty("parts")[0].GetProperty("thoughtSignature").GetString() == "ts-9");
    var response = contents[2].GetProperty("parts")[0].GetProperty("functionResponse");
    Check("functionResponse with the name and the result as an object", contents[2].GetProperty("role").GetString() == "user"
        && response.GetProperty("name").GetString() == "lap_list" && response.GetProperty("response").TryGetProperty("laps", out _));
    Check("the tool got empty arguments", seenArgs.LastOrDefault() == "{}", seenArgs.LastOrDefault());
}

Section("Tools: OpenRouter");
{
    var (svc, http) = NewService("openrouter");
    http.ReplyOk(OpenAiToolCall("c9", "lap_list", "{}")).ReplyOk(OpenAiReply("Consistent laps."));
    var reply = await svc.ChatWithToolsAsync("Carlo", "How were my laps?", Tools());
    var first = http.Calls[0];
    Check("answer", reply.Text == "Consistent laps.", reply.Text);
    Check("OpenRouter URL, max_tokens, attribution headers", first.Url == "https://openrouter.ai/api/v1/chat/completions"
        && first.Json.GetProperty("max_tokens").GetInt32() == 600 && first.Headers["X-OpenRouter-Title"] == "PitCrew");
}

Section("Tools: Ollama");
{
    var http = new FakeHandler();
    var svc = new AiChatService(http);
    svc.Configure("ollama", "", "http://localhost:11434", "qwen3");
    http.ReplyOk("""{"message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"corner_stats","arguments":{"corner":2}}}]},"done":true,"done_reason":"stop"}""")
        .ReplyOk("""{"message":{"role":"assistant","content":"Corner 2 is fine."},"done":true,"done_reason":"stop"}""");
    var reply = await svc.ChatWithToolsAsync("Jack", "Tip?", Tools());
    var first = http.Calls[0];
    Check("answer", reply.Text == "Corner 2 is fine.", reply.Text);
    Check("/api/chat, not streamed, own model, tools", first.Url == "http://localhost:11434/api/chat"
        && !first.Json.GetProperty("stream").GetBoolean() && first.Json.GetProperty("model").GetString() == "qwen3"
        && first.Json.GetProperty("tools").GetArrayLength() == 2);
    var messages = http.Calls[1].Json.GetProperty("messages");
    var last = messages[messages.GetArrayLength() - 1];
    Check("arguments as an object reach the tool; result as a tool message", last.GetProperty("role").GetString() == "tool"
        && last.GetProperty("tool_name").GetString() == "corner_stats" && last.GetProperty("content").GetString()!.Contains("\"corner\":2"));
}

Section("Tools: limits and errors");
{
    // A model that never stops asking gets one last round without tools
    var (svc, http) = NewService("openai");
    for (int i = 0; i < AiChatService.MaxToolRounds; i++) http.ReplyOk(OpenAiToolCall($"c{i}", "lap_list", "{}"));
    http.ReplyOk(OpenAiReply("Enough data: steady pace."));
    var reply = await svc.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check($"after {AiChatService.MaxToolRounds} rounds it must answer", reply.Text == "Enough data: steady pace."
        && reply.Calls.Count == AiChatService.MaxToolRounds && http.Calls.Count == AiChatService.MaxToolRounds + 1, reply.Text);
    Check("the last round has tool_choice none", http.Calls[^1].Json.GetProperty("tool_choice").GetString() == "none");

    // A tool that doesn't exist or breaks: the model hears why and carries on
    var (svc2, http2) = NewService("anthropic");
    var broken = new AiTool("setup_advice", "Setup.", ToolSchema.None(), _ => throw new InvalidOperationException("no setup recorded"));
    http2.ReplyOk("""{"content":[{"type":"tool_use","id":"t1","name":"fuel_plan","input":{}},{"type":"tool_use","id":"t2","name":"setup_advice","input":{}}],"stop_reason":"tool_use"}""")
         .ReplyOk("""{"content":[{"type":"text","text":"I can't see your setup."}],"stop_reason":"end_turn"}""");
    var reply2 = await svc2.ChatWithToolsAsync("Carlo", "Setup?", new[] { broken });
    var results = http2.Calls[1].Json.GetProperty("messages")[2].GetProperty("content");
    Check("unknown tool and a throwing tool both answered as errors", reply2.Text == "I can't see your setup."
        && reply2.Calls.Count == 2 && reply2.Calls.All(c => c.Failed)
        && results[0].GetProperty("is_error").GetBoolean() && results[0].GetProperty("content").GetString()!.Contains("no tool 'fuel_plan'")
        && results[1].GetProperty("content").GetString()!.Contains("no setup recorded"), reply2.Text);

    // The provider fails in the middle
    var (svc3, http3) = NewService("openai");
    http3.ReplyOk(OpenAiToolCall("c1", "lap_list", "{}")).Reply(HttpStatusCode.InternalServerError, """{"error":{"message":"overloaded"}}""");
    var reply3 = await svc3.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("provider error mid-way: readable, marked failed, calls kept", reply3.Failed && reply3.Text.Contains("OpenAI")
        && reply3.Text.Contains("overloaded") && reply3.Calls.Count == 1, reply3.Text);

    // Thinking ate the budget: retried with room, like the plain chat
    var (svc4, http4) = NewService("anthropic", "claude-opus-5-5");
    http4.ReplyOk("""{"content":[{"type":"thinking","thinking":"","signature":"s"}],"stop_reason":"max_tokens"}""")
         .ReplyOk("""{"content":[{"type":"text","text":"Short shift a gear earlier."}],"stop_reason":"end_turn"}""");
    var reply4 = await svc4.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("starved round retried with thinking room", reply4.Text == "Short shift a gear earlier."
        && http4.Calls[1].Json.GetProperty("max_tokens").GetInt32() == 600 + 4096, reply4.Text);

    var notSet = new AiChatService(new FakeHandler());
    var reply5 = await notSet.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("no provider: failed with the usual message, no call", reply5.Failed && reply5.Calls.Count == 0);

    // OpenRouter's upstream error delivered as a 200
    var (svc6, http6) = NewService("openrouter");
    http6.ReplyOk("""{"error":{"code":502,"message":"Provider returned error"}}""");
    var reply6 = await svc6.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("OpenRouter error as HTTP 200 is reported", reply6.Failed && reply6.Text.Contains("Provider returned error"), reply6.Text);
}

Section("Coach tools: persona sets and an empty database");
{
    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-empty-{Guid.NewGuid():N}.db");
    File.WriteAllBytes(path, Array.Empty<byte>());
    try
    {
        var coachTools = new CoachTools(LocalTelemetryStore.OpenForReading(path));
        string Names(string persona) => string.Join(",", coachTools.For(persona).Select(t => t.Name));
        Check("Jack has the track guide and the corners", Names("Jack").Contains("track_guide") && Names("Jack").Contains("corner_stats"), Names("Jack"));
        Check("only Jack has the track guide", !Names("Carlo").Contains("track_guide") && !Names("Fred").Contains("track_guide")
            && !Names("Unknown").Contains("track_guide"), Names("Carlo"));
        Check("Carlo has fuel, tyres and setup", Names("Carlo").Contains("fuel_plan") && Names("Carlo").Contains("tyres_brakes") && Names("Carlo").Contains("setup_advice"));
        Check("every tool has a description and an object schema", coachTools.All.All(t => t.Description.Length > 20
            && t.Parameters["type"]?.GetValue<string>() == "object"));
        var json = coachTools.Run("session_overview");
        Check("no tables: an error object, not a crash", json.StartsWith("{\"error\":"), json);
        var unknown = coachTools.Run("lap_compare", "{\"lap\":3}");
        Check("lap_compare on no data: an error object", unknown.StartsWith("{\"error\":"), unknown);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}

Section("Coach tools: the live session (as the app gives it)");
{
    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-empty-{Guid.NewGuid():N}.db");
    File.WriteAllBytes(path, Array.Empty<byte>());
    try
    {
        var liveNow = new FakeLive { SessionId = 77 };
        liveNow.FieldList.AddRange(new ParticipantTracker.Driver[]
        {
            new("Anna", 1, 3, 10, 92.1f, null, false, 0, 10, false, false, "GT3", 1),
            new("Bob", 2, 1, 10, 92.5f, null, false, 1, 0, false, false, "GT3", 2),
            new("Me", 3, 2, 10, 92.3f, null, false, 1, 0, true, false, "GT3", 3),
            new("Carl", 4, 4, 10, 93.0f, null, true, 1, 0, false, false, "GT3", 4),
        });
        liveNow.Gaps[("Bob", "Me")] = 1.24f;
        liveNow.Gaps[("Anna", "Me")] = 4.0f;
        liveNow.Gaps[("Me", "Carl")] = 3.5f;
        var tools = new CoachTools(LocalTelemetryStore.OpenForReading(path), liveNow);

        var race = JsonDocument.Parse(tools.Run("race_state")).RootElement;
        var ahead = race.GetProperty("ahead");
        var behind = race.GetProperty("behind");
        Check("race_state: position, cars, the nearest car ahead first with its gap", race.GetProperty("live").GetBoolean()
            && race.GetProperty("position").GetInt32() == 3 && race.GetProperty("cars").GetInt32() == 4
            && ahead[0].GetProperty("position").GetInt32() == 2 && ahead[0].GetProperty("gap_s").GetDouble() == 1.2
            && ahead[1].GetProperty("gap_s").GetDouble() == 4.0, race.GetRawText());
        Check("race_state: the car behind with its gap, in the pits", behind[0].GetProperty("position").GetInt32() == 4
            && behind[0].GetProperty("gap_s").GetDouble() == 3.5 && behind[0].GetProperty("in_pit").GetBoolean());
        Check("race_state: no other drivers' names, no class fields in a one-class race",
            !ahead[0].TryGetProperty("name", out _) && !race.TryGetProperty("car_class", out _) && !race.TryGetProperty("class_position", out _));
        var named = JsonDocument.Parse(tools.Run("race_state", "{}", withNames: true)).RootElement;
        Check("race_state with names (Fred and Ed)", named.GetProperty("ahead")[0].GetProperty("name").GetString() == "Bob");
        string Run(AiTool tool) => ToolJson.Serialize(tool.Run(JsonDocument.Parse("{}").RootElement));
        Check("Fred's race_state names the cars, Carlo's doesn't", Run(tools.For("Fred").First(x => x.Name == "race_state")).Contains("\"Bob\"")
            && !Run(tools.For("Carlo").First(x => x.Name == "race_state")).Contains("\"Bob\""));

        liveNow.FieldList[0] = liveNow.FieldList[0] with { Class = "LMDh", ClassPosition = 1 };
        var multi = JsonDocument.Parse(tools.Run("race_state")).RootElement;
        Check("multiclass: class and place in the class", multi.GetProperty("car_class").GetString() == "GT3"
            && multi.GetProperty("class_position").GetInt32() == 3 && multi.GetProperty("ahead")[1].GetProperty("car_class").GetString() == "LMDh",
            multi.GetRawText());

        liveNow.Lines.Add(new CoachLine(DateTime.Now.AddSeconds(-30), "Carlo", "Box this lap."));
        liveNow.Lines.Add(new CoachLine(DateTime.Now.AddSeconds(-5), "Jack", "Brake earlier into 4."));
        var log = JsonDocument.Parse(tools.Run("coach_log", "{\"count\":1}")).RootElement.GetProperty("lines");
        Check("coach_log: the newest lines, with who and how long ago", log.GetArrayLength() == 1
            && log[0].GetProperty("coach").GetString() == "Jack" && log[0].GetProperty("seconds_ago").GetInt32() is >= 4 and <= 7, log.GetRawText());

        var plan = new PitCrewSharp.Core.Strategy.StrategyResult { LapsToGo = 8.4f, LitresToFinish = 20.2f, LitresPerLap = 2.4f, TotalLaps = 20 };
        plan.Stops.Add(new PitCrewSharp.Core.Strategy.PlannedStop { Lap = 14, FuelToAdd = 12.5f, FuelOnArrival = 3.1f });
        plan.MarginAtFlag = 1.5f;
        liveNow.Strategy = new PitCrewSharp.Core.Strategy.StrategySnapshot
            { Result = plan, LitresPerLap = 2.4f, FuelNow = 30f, NowLap = 12, TotalLaps = 20, FuelSource = "measured", Live = true };
        var fuel = JsonDocument.Parse(tools.Run("fuel_plan")).RootElement;
        Check("fuel_plan live: Carlo's numbers, laps of fuel, the planned stop", fuel.GetProperty("live").GetBoolean()
            && fuel.GetProperty("lap").GetInt32() == 12 && fuel.GetProperty("fuel_now_l").GetDouble() == 30
            && fuel.GetProperty("laps_of_fuel").GetDouble() == 12.5 && fuel.GetProperty("laps_to_go").GetDouble() == 8.4
            && fuel.GetProperty("stops")[0].GetProperty("lap").GetInt32() == 14 && fuel.GetProperty("stops")[0].GetProperty("fuel_to_add_l").GetDouble() == 12.5
            && !fuel.TryGetProperty("race_not_started", out _), fuel.GetRawText());

        liveNow.Strategy = new PitCrewSharp.Core.Strategy.StrategySnapshot
            { Result = new PitCrewSharp.Core.Strategy.StrategyResult { PreRace = true, LapsToGo = 21, TotalLaps = 21 }, LitresPerLap = 3.1f, FuelNow = 0f };
        var pre = JsonDocument.Parse(tools.Run("fuel_plan")).RootElement;
        Check("fuel_plan before the race: marked, no lap, an unread tank left out", pre.GetProperty("race_not_started").GetBoolean()
            && !pre.TryGetProperty("lap", out _) && !pre.TryGetProperty("fuel_now_l", out _), pre.GetRawText());

        tools.SessionId = 5;   // another session than the one being driven
        var old = JsonDocument.Parse(tools.Run("coach_log")).RootElement;
        Check("coach_log of a session that isn't being driven: none", !old.GetProperty("live").GetBoolean() && old.GetProperty("lines").GetArrayLength() == 0);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}

Section("Number guard: reading numbers");
{
    var g = new NumberGuard(new[] { """
        {"best_lap":"1:29.558","best_lap_s":89.558,"time_lost_s":0.3,"brake_m_before_apex":128,"fuel_now_l":61.3,
         "track_length_m":3985,"position":3,"corner":9,"date":"2026-10-05","delta_s":-0.333}
        """ });
    string U(string s) => string.Join("|", g.Unbacked(s));
    Check("lap time as given, rounded or cut short", U("Your best was 1:29.558, call it 1:29.6 or 1:29.") == "", U("Your best was 1:29.558, call it 1:29.6 or 1:29."));
    Check("lap time with a decimal comma, and in seconds", U("Je beste ronde was 1:29,6, dat is 89,6 seconden.") == "");
    Check("decimal comma", U("Je verliest 0,3 seconde in bocht 9.") == "");
    Check("rounded to tens", U("You brake about 130 metres before the apex.") == "");
    Check("a sign doesn't count", U("You were 0.33 s slower there.") == "");
    Check("numbers inside words: P3, T9", U("You're P3, and T9 costs you time.") == "");
    Check("thousands separator, comma or point", U("The lap is 3,985 m long (3.985 m).") == "");
    Check("a German date", U("Am 05.10.2026 warst du schneller.") == "");
    Check("numbered list markers are not numbers", U("1. Brake earlier\n2) Carry more speed") == "");
    Check("made-up numbers are caught", U("Aim for 1.8 bar and 92 degrees.") == "1.8|92", U("Aim for 1.8 bar and 92 degrees."));
    Check("a number the model worked out is caught", U("You brake 12 m too early.") == "12");
    Check("a lap time a second off is caught", U("Your best was 1:31.") == "1:31");
    Check("rounding to tens doesn't stretch further", U("about 150 metres") == "150");
    Check("KeepBacked leaves out only the sentences with them",
        g.KeepBacked("Your best was 1:29.6. Aim for 1.8 bar. T9 costs you 0.3 s.") == "Your best was 1:29.6. T9 costs you 0.3 s.",
        g.KeepBacked("Your best was 1:29.6. Aim for 1.8 bar. T9 costs you 0.3 s."));
    Check("KeepBacked keeps the lines of a list", g.KeepBacked("- T9: 0.3 s\n- Aim for 92 degrees\n- P3 now") == "- T9: 0.3 s\n- P3 now");
    Check("nothing backed: empty", g.KeepBacked("Aim for 1.8 bar.") == "");
}

Section("Number guard in the tool loop");
{
    // Unbacked: the model hears which numbers and answers again
    var (svc, http) = NewService("openai");
    http.ReplyOk(OpenAiToolCall("c1", "corner_stats", """{"corner":4}"""))
        .ReplyOk(OpenAiReply("Turn 4 costs you 0.3 s; aim for 85 degrees on the tyres."))
        .ReplyOk(OpenAiReply("Turn 4 costs you 0.3 s."));
    var reply = await svc.ChatWithToolsAsync("Jack", "Where do I lose time?", Tools());
    Check("unbacked: asked once more, the backed answer is given", reply.Text == "Turn 4 costs you 0.3 s." && !reply.Failed
        && reply.Unbacked.Count == 0 && http.Calls.Count == 3, reply.Text);
    var messages = http.Calls[2].Json.GetProperty("messages");
    int n = messages.GetArrayLength();
    Check("the check names the number, after the first answer", messages[n - 1].GetProperty("role").GetString() == "user"
        && messages[n - 1].GetProperty("content").GetString()!.Contains("NUMBER CHECK") && messages[n - 1].GetProperty("content").GetString()!.Contains("85")
        && messages[n - 2].GetProperty("content").GetString()!.Contains("85 degrees"));

    // Still unbacked after the check: those sentences are left out
    var (svc2, http2) = NewService("anthropic");
    const string twice = """{"content":[{"type":"text","text":"Turn 4 costs you 0.3 s. Aim for 85 degrees on the tyres."}],"stop_reason":"end_turn"}""";
    http2.ReplyOk("""{"content":[{"type":"tool_use","id":"t1","name":"corner_stats","input":{"corner":4}}],"stop_reason":"tool_use"}""")
         .ReplyOk(twice).ReplyOk(twice);
    var reply2 = await svc2.ChatWithToolsAsync("Jack", "Where do I lose time?", Tools());
    Check("still unbacked: the sentence is left out, the number reported", reply2.Text == "Turn 4 costs you 0.3 s." && !reply2.Failed
        && string.Join(",", reply2.Unbacked) == "85", reply2.Text);
    var turns = http2.Calls[2].Json.GetProperty("messages");
    Check("Anthropic: the check as a user turn after the assistant's", turns[turns.GetArrayLength() - 1].GetProperty("content").GetString()!.Contains("NUMBER CHECK")
        && turns[turns.GetArrayLength() - 2].GetProperty("role").GetString() == "assistant");

    // Nothing backed at all: failed, with the message, never the made-up numbers
    var (svc3, http3) = NewService("gemini");
    const string made = """{"candidates":[{"content":{"role":"model","parts":[{"text":"Aim for 92 degrees."}]},"finishReason":"STOP"}]}""";
    http3.ReplyOk("""{"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"lap_list","args":{}}}]},"finishReason":"STOP"}]}""")
         .ReplyOk(made).ReplyOk(made);
    var reply3 = await svc3.ChatWithToolsAsync("Carlo", "Tyres?", Tools());
    Check("nothing backed: failed with the message, not shown", reply3.Failed && reply3.Text.Contains("Gemini") && !reply3.Text.Contains("92 degrees")
        && string.Join(",", reply3.Unbacked) == "92", reply3.Text);
    var contents = http3.Calls[2].Json.GetProperty("contents");
    Check("Gemini: the check as a user turn", contents[contents.GetArrayLength() - 1].GetProperty("parts")[0].GetProperty("text").GetString()!.Contains("NUMBER CHECK"));

    // Numbers from the question (it carries the data) are PitCrew's
    var (svc4, http4) = NewService("openai");
    http4.ReplyOk(OpenAiReply("Lap 7 was 1:31.2 because of traffic."));
    var reply4 = await svc4.ChatWithToolsAsync("Jack", "Why was lap 7 (1:31.2) slow?", Tools());
    Check("numbers from the question are backed: one call", reply4.Text.StartsWith("Lap 7") && http4.Calls.Count == 1 && reply4.Unbacked.Count == 0);

    var (svc5, http5) = NewService("openai");
    http5.ReplyOk(OpenAiReply("Aim for 85 degrees."));
    var reply5 = await svc5.ChatWithToolsAsync("Jack", "Tip?", Tools(), guardNumbers: false);
    Check("guard off: the answer as it came", reply5.Text == "Aim for 85 degrees." && http5.Calls.Count == 1);

    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var text = L.Get("chat.numbers_unbacked", "Gemini");
        Check($"{lang}: the guard's message, provider filled in", text != "chat.numbers_unbacked" && text.Contains("Gemini") && !text.Contains("{0}"), text);
    }
    LocalizationService.Instance.SetLanguage("en");
}

Section("Focus points: Jack's plan for the next session");
{
    var dir = Path.Combine(Path.GetTempPath(), $"pitcrew-focus-{Guid.NewGuid():N}");
    var store = new LocalTelemetryStore();
    try
    {
        Check("a test database", store.Initialize(dir));
        const string game = "Automobilista 2", track = "TestRing", variation = "GP", car = "Test GT3";
        int s1 = store.StartSession(track, car, "Practice", variation, "GT3", 4000, game);
        store.SaveLapTime(1, 100f, null, null, null, true);
        store.SaveLapTime(2, 99f, null, null, null, true);
        store.EndSession();
        var map = new PitCrewSharp.Core.Coaching.TrackCornerMap { TrackLength = 4000 };
        for (int i = 1; i <= 5; i++)
            map.Turns.Add(new PitCrewSharp.Core.Coaching.TrackTurn { Number = i, Start = i * 600, End = i * 600 + 150, Apex = i * 600 + 75, SegmentStart = i * 600 - 100 });
        store.SaveCoachTrackMap(game, track, variation, map);

        var tools = new CoachTools(store) { SessionId = s1 };
        Check("Jack plans, Carlo and Fred don't", tools.For("Jack").Any(x => x.Name == "plan_next_session")
            && !tools.For("Carlo").Any(x => x.Name == "plan_next_session") && !tools.For("Fred").Any(x => x.Name == "plan_next_session"));
        string Plan(int corner, string aspect) => tools.Run("plan_next_session", $$"""{"corner":{{corner}},"aspect":"{{aspect}}","why":"Reason {{corner}}."}""");
        var first = Plan(3, "minimum_speed");
        Check("a corner on the map is planned", first.Contains("\"planned\"") && first.Contains("\"corner\":3") && first.Contains("minimum_speed"), first);
        Check("a corner not on the map is refused", Plan(9, "line").Contains("no corner 9"));
        Check("an aspect Jack doesn't coach is refused", Plan(2, "go faster").Contains("'aspect' must be one of"));
        var driving = new CoachTools(store, new FakeLive { SessionId = s1 });
        Check("while the session is driven: plan afterwards", driving.Run("plan_next_session", """{"corner":3,"aspect":"line"}""").Contains("after this one has ended"));

        AiToolCall Call(string result, bool failed = false) => new("plan_next_session", "{}", result, 1, failed);
        var plan = CoachTools.PlannedFocus(new[]
        {
            Call(first), Call(Plan(3, "line")), Call(ToolJson.Error("no corner 9"), true), Call(Plan(1, "consistency")),
            new AiToolCall("corner_stats", "{}", "{}", 1, false), Call(Plan(2, "trail_braking")), Call(Plan(4, "brake_point")),
        });
        Check("the plan: in order, one point per corner, failed calls out, at most three",
            string.Join(",", plan.Select(x => $"{x.Corner}:{x.Aspect}")) == "3:minimum_speed,1:consistency,2:trail_braking"
            && plan[0].SessionId == s1 && plan[0].Why == "Reason 3.", string.Join(",", plan.Select(x => $"{x.Corner}:{x.Aspect}")));
        Check("aspects map to Jack's skill ladder", plan[0].Rung == PitCrewSharp.Core.Coaching.SkillRung.Rotation
            && plan[1].Finding == PitCrewSharp.Core.Coaching.FindingKind.BrakePointVaries);

        Check("saved", store.SaveCoachFocusPlan(plan) == null);
        int s2 = store.StartSession(track, car, "Practice", variation, "GT3", 4000, game);
        Check("the next session here: Jack's focus corner is the plan's first", store.GetCoachFocusTurn(game, track, variation, car, s2) == 3);
        var memory = JsonDocument.Parse(new CoachTools(store) { SessionId = s2 }.Run("coach_memory")).RootElement.GetProperty("last_debrief_plan");
        Check("the next debrief sees the plan (coach_memory)", memory.GetProperty("after_session").GetInt32() == s1
            && memory.GetProperty("points")[0].GetProperty("corner").GetInt32() == 3
            && memory.GetProperty("points")[0].GetProperty("aspect").GetString() == "minimum_speed", memory.GetRawText());
        store.SaveLapTime(1, 98f, null, null, null, true);
        store.EndSession();
        Check("an old debrief opened again doesn't replace newer work", store.SaveCoachFocusPlan(plan) == "a later session with this car here was driven since");
        Check("another car's session doesn't count as newer", store.GetCoachFocusTurn(game, track, variation, "Other car", 0) == null);

        // A whole conversation: Jack looks, plans two points and says them
        var (svc, http) = NewService("anthropic");
        http.ReplyOk("""{"content":[{"type":"tool_use","id":"p1","name":"plan_next_session","input":{"corner":2,"aspect":"line","why":"Wide at the apex."}},{"type":"tool_use","id":"p2","name":"plan_next_session","input":{"corner":5,"aspect":"consistency"}}],"stop_reason":"tool_use"}""")
            .ReplyOk("""{"content":[{"type":"text","text":"Next time: corner 2 first, then corner 5."}],"stop_reason":"end_turn"}""");
        var reply = await svc.ChatWithToolsAsync("Jack", "Debrief?\n\n" + CoachTools.PlanInstruction, tools.For("Jack", s1));
        var planned = CoachTools.PlannedFocus(reply.Calls);
        Check("a conversation's plan: both points, in order, the answer backed", !reply.Failed && reply.Unbacked.Count == 0
            && string.Join(",", planned.Select(x => x.Corner)) == "2,5", reply.Text);
        Check("the plan instruction reaches the model", http.Calls[0].Json.GetProperty("messages")[0].GetProperty("content").GetString()!.Contains("plan_next_session"));
    }
    finally
    {
        store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        System.Data.SQLite.SQLiteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }
}

Section("Codex CLI provider (through a stand-in for Codex and the real MCP server)");
{
    string bin = AppContext.BaseDirectory;
    string fake = Path.Combine(bin, "CodexFake.exe"), mcp = Path.Combine(bin, "PitCrew.Mcp.exe"), noCodex = Path.Combine(bin, "no-codex.exe");
    Check("the stand-in for Codex and PitCrew.Mcp are built next to the tests", File.Exists(fake) && File.Exists(mcp));

    Check("TOML: a Windows path with spaces and an accent as a literal string",
        CodexCli.Toml(@"C:\Users\André de Jong\Data\telemetry.db") == @"'C:\Users\André de Jong\Data\telemetry.db'");
    Check("TOML: an apostrophe makes it a basic string, escaped", CodexCli.Toml(@"C:\O'Brien\x") == "\"C:\\\\O'Brien\\\\x\"", CodexCli.Toml(@"C:\O'Brien\x"));

    var launch = new McpLaunch(@"C:\a b\telemetry.db", 286, "Jack", "nl");
    var argv = CodexCli.ExecArguments(new CodexCli.Request("i", "p", null, launch, TimeSpan.FromMinutes(1)),
        @"C:\w", @"C:\o.txt", @"C:\i.md", @"C:\log.jsonl", (mcp, Array.Empty<string>()));
    string joined = string.Join(" ", argv);
    Check("locked down: nothing kept, the user's settings left out, read-only, never asks, no shell, web search or images",
        argv[0] == "exec" && new[] { "--ephemeral", "--ignore-user-config", "--skip-git-repo-check" }.All(argv.Contains)
        && joined.Contains("--sandbox read-only") && joined.Contains("approval_policy=\"never\"") && joined.Contains("features.shell_tool=false")
        && joined.Contains("web_search=\"disabled\"") && joined.Contains("tools.view_image=false") && argv[^1] == "-", joined);
    Check("the coach's prompt replaces Codex's instructions", joined.Contains(@"model_instructions_file='C:\i.md'"));
    Check("no model flag without a chosen model", !argv.Contains("-m"));
    Check("PitCrew's server: database (with its space), session, coach, language, call log; required; tools approved",
        joined.Contains(@"'C:\a b\telemetry.db'") && joined.Contains("'286'") && joined.Contains("'Jack'") && joined.Contains("'nl'")
        && joined.Contains(@"'C:\log.jsonl'") && joined.Contains("mcp_servers.pitcrew.required=true")
        && joined.Contains("default_tools_approval_mode=\"approve\""), joined);

    Check("status: not installed", await CodexCli.StatusAsync(noCodex) is { Installed: false });
    Check("status: installed and logged in", await CodexCli.StatusAsync(fake) is { Installed: true, LoggedIn: true });
    Environment.SetEnvironmentVariable("CODEX_FAKE_LOGGED_OUT", "1");
    Check("status: installed, not logged in", await CodexCli.StatusAsync(fake) is { Installed: true, LoggedIn: false });
    Environment.SetEnvironmentVariable("CODEX_FAKE_LOGGED_OUT", null);

    AiChatService Codex()
    {
        var s = new AiChatService(new FakeHandler());
        s.Configure("codex", null);
        s.CodexPath = fake;
        s.McpServerPath = mcp;
        return s;
    }
    Check("Codex needs no key", Codex().IsConfigured);

    var none = new AiChatService(new FakeHandler());
    none.Configure("codex", null);
    none.CodexPath = noCodex;
    var missingCodex = await none.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("Codex not installed: failed, says how to install it", missingCodex.Failed && missingCodex.Text.Contains("npm install"), missingCodex.Text);

    var plain = await Codex().ChatAsync("Jack", "Tip?");
    Check("plain chat through Codex (no tools)", plain == "Keep working on smooth inputs.", plain);

    string ownerDb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users", "André de Jong", "Data", "telemetry.db");
    if (!File.Exists(ownerDb)) Console.WriteLine("  (skipped: the debrief through Codex needs the owner's database)");
    else
    {
        var coachTools = new CoachTools(LocalTelemetryStore.OpenForReading(ownerDb));
        var reply = await Codex().ChatWithToolsAsync("Jack", "Debrief?\n\n" + CoachTools.PlanInstruction, coachTools.For("Jack", 286));
        Check("a debrief through Codex with PitCrew's tools (Donington 286)", !reply.Failed && reply.Text.Contains("Turn 9") && reply.Unbacked.Count == 0, reply.Text);
        Check("its tool calls come back from the server's log", string.Join(",", reply.Calls.Select(c => c.Name)) == "session_overview,corner_stats,plan_next_session"
            && reply.Calls.All(c => !c.Failed && c.Result.StartsWith("{")), string.Join(",", reply.Calls.Select(c => c.Name)));
        Check("Jack's plan comes through Codex too", CoachTools.PlannedFocus(reply.Calls).FirstOrDefault()?.Corner == 9);

        Environment.SetEnvironmentVariable("CODEX_FAKE_INVENT", "1");
        var guarded = await Codex().ChatWithToolsAsync("Jack", "Debrief?", coachTools.For("Jack", 286));
        Environment.SetEnvironmentVariable("CODEX_FAKE_INVENT", null);
        Check("an invented number: Codex is asked once more, the second answer is backed", !guarded.Failed && guarded.Rounds == 2
            && !guarded.Text.Contains("1.23") && guarded.Unbacked.Count == 0, guarded.Text);

        Environment.SetEnvironmentVariable("CODEX_FAKE_FAIL", "1");
        var lostLogin = await Codex().ChatWithToolsAsync("Jack", "Debrief?", coachTools.For("Jack", 286));
        Environment.SetEnvironmentVariable("CODEX_FAKE_FAIL", null);
        Check("a failed run: readable, with Codex's own reason", lostLogin.Failed && lostLogin.Text.Contains("Codex") && lostLogin.Text.Contains("Not logged in"), lostLogin.Text);

        Environment.SetEnvironmentVariable("CODEX_FAKE_SLEEP", "5");
        var slowCodex = Codex();
        slowCodex.CodexTimeLimit = TimeSpan.FromSeconds(1);
        var slow = await slowCodex.ChatWithToolsAsync("Jack", "Debrief?", coachTools.For("Jack", 286));
        Environment.SetEnvironmentVariable("CODEX_FAKE_SLEEP", null);
        Check("too slow: stopped at the time limit", slow.Failed && slow.Text.Contains("no answer within"), slow.Text);
    }

    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var keys = new[] { "ui.ai.provider_codex", "ui.ai.codex_checking", "ui.ai.codex_ready", "ui.ai.codex_not_logged_in", "ui.ai.codex_not_installed" };
        var missing = keys.Where(k => L.Get(k) == k).ToList();
        Check($"{lang}: the Codex texts", missing.Count == 0 && L.Get("ui.ai.codex_not_installed").Contains("npm install -g @openai/codex")
            && L.Get("ui.ai.codex_not_logged_in").Contains("codex login"), string.Join(",", missing));
    }
    LocalizationService.Instance.SetLanguage("en");
}

Section("Antigravity CLI provider (agy): a locked-down run per question");
{
    var request = new CodexCli.Request("i", "p", null, null, TimeSpan.FromMinutes(3));
    var argv = AntigravityCli.RunArguments(request);
    string joined = string.Join(" ", argv);
    Check("the question on stdin as stream-json, the answer as stream-json, no slash commands, agy's own time limit",
        joined.Contains("--input-format stream-json") && joined.Contains("--output-format stream-json")
        && argv.Contains("--disable-slash-commands") && joined.Contains("--print-timeout 180s") && !argv.Contains("-p"), joined);
    Check("never the flag that approves everything", !joined.Contains("dangerously"));
    Check("no model flag without a chosen model; --model with one", !argv.Contains("--model")
        && AntigravityCli.RunArguments(request with { Model = "gemini-4-neon-medium" }).Contains("gemini-4-neon-medium"));
    using (var settings = JsonDocument.Parse(AntigravityCli.LockedSettings()))
    {
        var perm = settings.RootElement.GetProperty("permissions");
        var deny = perm.GetProperty("deny").EnumerateArray().Select(e => e.GetString()).ToList();
        var allow = perm.GetProperty("allow").EnumerateArray().Select(e => e.GetString()).ToList();
        Check("locked down: commands, file reads and writes and the web denied; only PitCrew's tools allowed",
            new[] { "command(*)", "write_file(*)", "read_file(*)", "read_url(*)", "execute_url(*)", "download_url(*)" }.All(deny.Contains)
            && allow.SequenceEqual(new[] { "mcp(pitcrew/*)" }), AntigravityCli.LockedSettings());
    }
    var line = AntigravityCli.InputLine("Wat is \"snel\"?\nRegel twee");
    using (var input = JsonDocument.Parse(line))
        Check("the question as one stream-json line, quotes and line breaks kept", line.EndsWith("\n") && line.Count(c => c == '\n') == 1
            && input.RootElement.GetProperty("event").GetString() == "user"
            && input.RootElement.GetProperty("message").GetProperty("content").GetString() == "Wat is \"snel\"?\nRegel twee", line);
    var mcpJson = AntigravityCli.McpConfig(("C:\\PitCrew.Mcp.exe", Array.Empty<string>()), new McpLaunch(@"C:\a b\telemetry.db", 286, "Jack", "nl"), @"C:\log.jsonl");
    using (var mcpDoc = JsonDocument.Parse(mcpJson))
    {
        var server = mcpDoc.RootElement.GetProperty("mcpServers").GetProperty("pitcrew");
        var sargs = server.GetProperty("args").EnumerateArray().Select(e => e.GetString()).ToList();
        Check("PitCrew's server in the workspace's MCP file: database (with its space), session, coach, language, call log",
            server.GetProperty("command").GetString() == "C:\\PitCrew.Mcp.exe" && sargs.SequenceEqual(new[]
            { "--db", @"C:\a b\telemetry.db", "--session", "286", "--persona", "Jack", "--lang", "nl", "--log", @"C:\log.jsonl" }), mcpJson);
    }
    string stream = "{\"event\":\"init\",\"conversation_id\":\"abc\"}\n{\"event\":\"step_update\",\"step_update\":{\"text_delta\":\"x\"}}\n"
        + "{\"event\":\"result\",\"result\":{\"conversation_id\":\"abc\",\"status\":\"SUCCESS\",\"response\":\"Brake later into Turn 9.\\n\"}}\n";
    Check("the answer and the conversation to delete come from the result event",
        AntigravityCli.ReadResult(stream) is { Status: "SUCCESS", Answer: "Brake later into Turn 9.", ConversationId: "abc" });
    Check("a failed run: its status and error",
        AntigravityCli.ReadResult("{\"event\":\"result\",\"result\":{\"conversation_id\":\"d\",\"status\":\"ERROR\",\"error\":\"authentication required\"}}")
            is { Status: "ERROR", Error: "authentication required", ConversationId: "d" });
    Check("no result event: nothing", AntigravityCli.ReadResult("Fetching...\nnot json") == null);
    var models = AntigravityCli.ParseModels("Fetching available models...\r\ngemini-4-neon-high\tGemini 4 Neon (High)\r\nclaude-opus-5-5-low\tClaude Opus 5.5 (Low)\r\n");
    Check("the model list: the slugs of agy models", models.SequenceEqual(new[] { "gemini-4-neon-high", "claude-opus-5-5-low" }), string.Join(",", models));

    string bin = AppContext.BaseDirectory;
    Check("status: not installed", await AntigravityCli.StatusAsync(Path.Combine(bin, "no-agy.exe")) is { Installed: false });
    var none = new AiChatService(new FakeHandler());
    none.Configure("antigravity", null);
    none.AntigravityPath = Path.Combine(bin, "no-agy.exe");
    Check("Antigravity needs no key", none.IsConfigured);
    var missing = await none.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("Antigravity not installed: failed, says how to install it", missing.Failed && missing.Text.Contains("antigravity.google/cli/install.ps1"), missing.Text);

    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var keys = new[] { "ui.ai.provider_antigravity", "ui.ai.antigravity_checking", "ui.ai.antigravity_ready", "ui.ai.antigravity_not_logged_in", "ui.ai.antigravity_not_installed" };
        var missingKeys = keys.Where(k => L.Get(k) == k).ToList();
        Check($"{lang}: the Antigravity texts", missingKeys.Count == 0 && L.Get("ui.ai.antigravity_not_installed").Contains("install.ps1")
            && L.Get("ui.ai.antigravity_not_logged_in").Contains("agy login"), string.Join(",", missingKeys));
    }
    LocalizationService.Instance.SetLanguage("en");

    // With --agy: the real agy, signed in, against the owner's database (asks Google: costs a little of the account's quota)
    string ownerDb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users", "André de Jong", "Data", "telemetry.db");
    if (!args.Contains("--agy")) Console.WriteLine("  (skipped: the real agy runs only with --agy)");
    else if (AntigravityCli.Find() == null || !File.Exists(ownerDb)) Console.WriteLine("  (skipped: --agy needs agy and the owner's database)");
    else
    {
        Check("status: the real agy is installed and signed in", await AntigravityCli.StatusAsync() is { Installed: true, LoggedIn: true });
        var before = await RunAgy("conversations", "list");
        var real = new AiChatService(new FakeHandler());
        real.Configure("antigravity", null);
        real.McpServerPath = Path.Combine(bin, "PitCrew.Mcp.exe");
        var plain = await real.ChatAsync("Jack", "In one short sentence: what is trail braking?");
        Check("plain chat through the real agy", plain.Length > 10 && !plain.Contains("Antigravity", StringComparison.Ordinal), plain);
        var coachTools = new CoachTools(LocalTelemetryStore.OpenForReading(ownerDb));
        var reply = await real.ChatWithToolsAsync("Jack", "What was my best lap in this race? One sentence.", coachTools.For("Jack", 650));
        Check("a question through the real agy with PitCrew's tools (Imola 650): the real best lap, from the tools",
            !reply.Failed && reply.Text.Contains("1:55.6") && reply.Calls.Count > 0 && reply.Calls.All(c => !c.Failed), $"{reply.Text} [{string.Join(",", reply.Calls.Select(c => c.Name))}]");
        var left = await RunAgy("conversations", "list");
        Check("nothing left behind in agy's saved conversations", left == before, left);
    }

    static async Task<string> RunAgy(params string[] a)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(AntigravityCli.Find()!) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var x in a) psi.ArgumentList.Add(x);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        var o = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return o + await p.StandardError.ReadToEndAsync();
    }
}

Section("Calm moments (layer 2): the coaches' AI lines on a straight");
{
    var now = new DateTime(2026, 10, 22, 12, 0, 0);
    CalmMoments.LapFacts Lap(int lap, float time = 91.2f, float best = 90.0f, bool offs = false, float lost = 0.3f) =>
        new(lap, time, true, best, 0, offs,
            lost > 0 ? new[] { new CalmMoments.CornerLoss(9, "Coppice", lost, new[] { "apex_slow 8.6 km/h (best 120.9)" }) } : Array.Empty<CalmMoments.CornerLoss>(),
            6);
    CalmMoments.StrategyFacts Call(int lap, string said = "Box at the end of lap 14, add 12.5 litres.", bool started = true) =>
        new(lap, said, started, 18.4f, 2.1f, 11.6f, 24.9f, 1.3f, 0, new[] { "in at the end of lap 14, add 12.5 l, for fuel" }, 27f);
    // Advance the clock past the gap between two AI lines
    void Later() => now = now.AddSeconds(CalmMoments.MinSecondsBetweenLines + 1);
    int asked = 0;
    var log = new List<string>();
    var calm = new CalmMoments((r, _) => { asked++; return Task.FromResult<string?>(r.Coach == "Carlo" ? "We stop for fuel: we are short." : $"Corner {r.Lap?.Corners.FirstOrDefault()?.Corner ?? 0}: carry more speed to the apex."); }, () => now);
    calm.Log += log.Add;

    calm.OnLap(Lap(1, time: 90.05f, lost: 0));
    Check("a lap close to the best everywhere: nothing asked", asked == 0);
    calm.OnLap(Lap(2));
    Check("a lap with a corner to fix: asked at the lap line", asked == 1);
    double asked4 = -1;
    string? askedFor = null;
    Check("not while it isn't calm", calm.Take((_, _) => false) == null);
    var said = calm.Take((coach, s) => { askedFor = coach; asked4 = s; return true; });
    Check("in a calm moment: Jack's line, once", said?.Coach == "Jack" && said.Text == "Corner 9: carry more speed to the apex."
        && calm.Take((_, _) => true) == null && calm.Spoken == 1 && calm.SpokenBy("Jack") == 1, said?.Text);
    Check("the calm check is asked for the coach, as long as the line takes to say", askedFor == "Jack"
        && Math.Abs(asked4 - CalmMoments.SpeakSeconds(said!.Text)) < 1e-9 && asked4 > 3 && asked4 < 5, asked4.ToString());
    calm.OnLap(Lap(3));
    Check($"not again within {CalmMoments.LapsBetweenLines} laps", asked == 1);
    calm.OnLap(Lap(4, offs: true, lost: 0));
    Check("an off is worth a line", asked == 2);
    Check($"not within {CalmMoments.MinSecondsBetweenLines:0} s of the last AI line", calm.Take((_, _) => true) == null);
    now = now.AddSeconds(CalmMoments.MaxAge.TotalSeconds + 1);
    Check("no calm moment in time: dropped, never said late", calm.Take((_, _) => true) == null && log.Last().Contains("dropped"), log.Last());

    // Carlo: the why after a strategy call, with his own limits
    Later();
    calm.OnStrategyCall(Call(6));
    var why = calm.Take((_, _) => true);
    Check("Carlo after a call: his line, in his voice", why?.Coach == "Carlo" && why.Text == "We stop for fuel: we are short." && calm.SpokenBy("Carlo") == 1, why?.Text);
    Later();
    calm.OnStrategyCall(Call(7));
    Check($"Carlo not again within {CalmMoments.CarloLapsBetween} laps", calm.Take((_, _) => true) == null && asked == 3);

    // Both ready: the oldest first, the other after the gap; a coach who can't speak doesn't hold up the other
    Later();
    calm.OnLap(Lap(10));
    now = now.AddSeconds(1);
    calm.OnStrategyCall(Call(10));
    var first = calm.Take((_, _) => true);
    Check("Jack and Carlo both ready: the oldest first", first?.Coach == "Jack", first?.Coach);
    Check("the other not straight after it", calm.Take((_, _) => true) == null);
    Later();
    Check("the other after the gap", calm.Take((_, _) => true)?.Coach == "Carlo");
    Later();
    calm.OnStrategyCall(Call(13));
    now = now.AddSeconds(1);
    calm.OnLap(Lap(13));
    var notQuiet = calm.Take((coach, _) => coach != "Carlo");
    Check("Carlo asked to be quiet: Jack's line still goes", notQuiet?.Coach == "Jack", notQuiet?.Coach);

    // Carlo's session limit
    var engineer = new CalmMoments((_, _) => Task.FromResult<string?>("We stop for fuel."), () => now);
    for (int lap = 3; lap <= 60; lap += CalmMoments.CarloLapsBetween)
    {
        engineer.OnStrategyCall(Call(lap));
        engineer.Take((_, _) => true);
        Later();
    }
    Check($"Carlo at most {CalmMoments.CarloMaxPerSession} a session", engineer.SpokenBy("Carlo") == CalmMoments.CarloMaxPerSession, engineer.Spoken.ToString());

    // A slow AI: nothing until the answer is there
    var answer = new TaskCompletionSource<string?>();
    var slow = new CalmMoments((_, _) => answer.Task, () => now);
    slow.OnLap(Lap(2));
    Check("waiting for the answer: nothing to say yet", slow.Take((_, _) => true) == null);
    slow.OnLap(Lap(4));
    answer.SetResult("Corner 9: brake a touch later.");
    CalmMoments.Line? late = null;
    SpinWait.SpinUntil(() => (late = slow.Take((_, _) => true)) != null, 2000);   // the answer comes in on another thread
    Check("the answer arrives: said at the next calm moment", late?.Text == "Corner 9: brake a touch later.", late?.Text);

    // The AI fails, or the guard left nothing
    var failing = new CalmMoments((_, _) => throw new HttpRequestException("offline"), () => now);
    var failLog = new List<string>();
    failing.Log += failLog.Add;
    failing.OnLap(Lap(2));
    Check("a failing AI: logged, nothing said", failing.Take((_, _) => true) == null && failLog.Any(l => l.Contains("offline")), string.Join(" | ", failLog));
    var silent = new CalmMoments((_, _) => Task.FromResult<string?>(null), () => now);
    silent.OnLap(Lap(2));
    Check("no line from the AI: nothing said", silent.Take((_, _) => true) == null);

    // The session's limit, and a new session
    var many = new CalmMoments((_, _) => Task.FromResult<string?>("Corner 9: carry more speed."), () => now);
    for (int lap = 2; lap <= 60; lap += 2)
    {
        many.OnLap(Lap(lap));
        many.Take((_, _) => true);
        Later();
    }
    Check($"at most {CalmMoments.MaxLinesPerSession} a session", many.Spoken == CalmMoments.MaxLinesPerSession, many.Spoken.ToString());
    many.OnLap(Lap(2));
    Check("lap numbers going back: a new session, the limits start again", many.Take((_, _) => true) != null && many.Spoken == 1);

    // A question still out when the session changes is cancelled
    CancellationToken seen = default;
    var cancelled = new CalmMoments((_, ct) => { seen = ct; return new TaskCompletionSource<string?>().Task; }, () => now);
    cancelled.OnLap(Lap(2));
    cancelled.Reset();
    Check("a new session cancels the question still out", seen.IsCancellationRequested);

    // LMU Monza, 6 November 2026: with Dutch set the local model answered in English, and of a corner the lap did not lose time in
    var monza = new CalmMoments.LapFacts(10, 121.7f, true, 108f, 0, false, new[]
    {
        new CalmMoments.CornerLoss(5, null, 0.46f, Array.Empty<string>()), new CalmMoments.CornerLoss(2, null, 0.41f, Array.Empty<string>()),
    }, 3);
    Check("an English line is refused in Dutch", SpokenLineCheck.Refuse("Corner 5: Improve entry speed and use throttle earlier.", "nl", "Bocht {0}", monza)?.StartsWith("not in nl") == true);
    Check("so is the one from the drive", !SpokenLineCheck.InLanguage("Focus on smoother entry into corner 1. Grip left apex is too low. Speed needs to be higher.", "nl"));
    Check("a corner the lap did not lose time in is refused", SpokenLineCheck.Refuse("Neem bocht 1 rustiger.", "nl", "Bocht {0}", monza) == "corner 1 is not in the facts");
    Check("T1 too", SpokenLineCheck.WrongCorners("T1 kost tijd.", new[] { 5 }, "Bocht {0}").SequenceEqual(new[] { 1 }));
    Check("a Dutch line about its own corners passes", SpokenLineCheck.Refuse("In bocht 5 rem je te vroeg, en focus daarna op bocht 3.", "nl", "Bocht {0}", monza) == null);
    Check("a number that is no corner passes", SpokenLineCheck.Refuse("Rem daar 12 meter later.", "nl", "Bocht {0}", monza) == null);
    Check("Dutch with one racing word passes", SpokenLineCheck.InLanguage("Laat het gas langer dicht voor de apex, dan draait de auto beter in de corner.", "nl"));
    Check("French with \"car\" (because) and a racing word passes",
        SpokenLineCheck.InLanguage("Freine plus tard au virage 5, car ta speed en sortie est trop basse.", "fr"));
    Check("German and Italian pass",SpokenLineCheck.InLanguage("In Kurve 5 bremst du zu früh.", "de") && SpokenLineCheck.InLanguage("Nella curva 5 freni troppo presto.", "it"));
    Check("Korean: its own word and its alphabet", SpokenLineCheck.Refuse("5번 코너에서 조금 더 늦게 브레이크를 밟으세요.", "ko", "{0}번 코너", monza) == null
        && !SpokenLineCheck.InLanguage("Brake later in corner 5.", "ko"));
    Check("Russian: another alphabet", SpokenLineCheck.InLanguage("В повороте 5 тормози позже.", "ru") && !SpokenLineCheck.InLanguage("Brake later.", "ru"));
    Check("Japanese: Japanese text passes and an English answer is refused", SpokenLineCheck.InLanguage("コーナーではもう少し遅くブレーキを踏んでください。", "ja") && !SpokenLineCheck.InLanguage("Brake later in the corner.", "ja"));
    Check("Japanese corner names need no spaces", SpokenLineCheck.WrongCorners("第1コーナーでブレーキを踏んでください。", new[] { 5 }, "{0}コーナー").SequenceEqual(new[] { 1 }));
    Check("a label of the facts is not said", SpokenLineCheck.Refuse("Incline brake_early on straight.", "nl", "Bocht {0}", monza) == "a label of the facts");
    Check("in English everything English passes", SpokenLineCheck.Refuse("Corner 5: brake later.", "en", "Corner {0}", monza) == null);
    Check("the language comes in that language", AiChatService.LanguageInstruction("nl") == "Antwoord in Nederlands." && AiChatService.LanguageInstruction("xx") == "Answer in English.");

    var question = CalmMoments.Question(Lap(7, time: 91.245f, best: 89.558f));
    Check("the question: short radio line, only the facts' numbers, the facts", question.Contains("about 12 words") && question.Contains("only numbers from the facts")
        && question.Contains("lap 7: 1:31.245") && question.Contains("+1.687 s against the best (1:29.558)")
        && question.Contains("Corner 9 (Coppice): 0.30 s lost against the best pass; differs: apex_slow 8.6 km/h (best 120.9)")
        && question.Contains("Jack's current focus: corner 6"), question);
    Check("a finding as the question reads it", CalmMoments.Describe(new PitCrewSharp.Core.Coaching.CornerFinding(PitCrewSharp.Core.Coaching.FindingKind.BrakeEarly, 12f, 0, 1.5f)) == "brake_early 12 m");

    var carloQuestion = CalmMoments.CarloQuestion(Call(9));
    Check("Carlo's question: the call quoted, the why asked, not the call again, his numbers", carloQuestion.Contains("\"Box at the end of lap 14, add 12.5 litres.\"")
        && carloQuestion.Contains("say why") && carloQuestion.Contains("Don't repeat the call") && carloQuestion.Contains("only numbers from the facts")
        && carloQuestion.Contains("driving lap 10; fuel now 18.4 l; 2.10 l per lap; 8.8 laps of fuel; 11.6 laps to go; 24.9 l needed to the flag; margin at the flag 1.3 l; a stop costs 27 s.")
        && carloQuestion.Contains("Planned stop: in at the end of lap 14, add 12.5 l, for fuel."), carloQuestion);
    var gridQuestion = CalmMoments.CarloQuestion(Call(0, "Start with 40 litres.", started: false));
    Check("before the race: the plan is for the race ahead", gridQuestion.Contains("before the race") && !gridQuestion.Contains("lap 0"), gridQuestion);

    var race = new CalmMoments.RaceFacts("Spa", 7, 20, 18, "Dré", new[]
    {
        new CalmMoments.RaceCar(1, 1, "Kuipers", "LMDh", null, false, 0, false),
        new CalmMoments.RaceCar(2, 2, "Hendriks", "LMDh", 0.8f, false, 1, false),
        new CalmMoments.RaceCar(6, 2, "Dré", "GT3", 4.2f, false, 0, true),
        new CalmMoments.RaceCar(7, 3, "Visser", "GT3", 0.4f, true, 1, false),
    });
    var colour = CalmMoments.ColourQuestion(race, "Ed");
    Check("Fred & Ed's question: the booth, the player in the third person, never coached, the race's facts", colour.Contains("you are Ed in the commentary booth")
        && colour.Contains("speak of Dré in the third person, never to them, and never give advice") && colour.Contains("only numbers from the facts")
        && colour.Contains("Spa, the leader on lap 7 of 20, 18 cars.") && colour.Contains("P1 Kuipers, P1 in LMDh.")
        && colour.Contains("P2 Hendriks, P2 in LMDh, 0.8 s behind the car ahead, 1 stop.") && colour.Contains("P6 Dré (the player), P2 in GT3, 4.2 s behind the car ahead.")
        && colour.Contains("P7 Visser, P3 in GT3, 0.4 s behind the car ahead, in the pits, 1 stop."), colour);
    var timed = CalmMoments.ColourQuestion(race with { TotalLaps = 0 }, "Fred");
    Check("a race on time: the leader's lap without a total", timed.Contains("Spa, the leader on lap 7, 18 cars.") && !timed.Contains(" of 0"), timed);

    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var hint = L.Get("ui.ai.calm_lines_hint");
        Check($"{lang}: the switch names every coach", L.Get("ui.ai.calm_lines") != "ui.ai.calm_lines" && !L.Get("ui.ai.calm_lines").StartsWith("Jack")
            && new[] { "Jack", "Carlo", "Fred", "Codex" }.All(hint.Contains), hint);   // Ed went into Fred on 23 October 2026
    }
    LocalizationService.Instance.SetLanguage("en");

    // Through the provider: no tools, the guard on the facts, nothing kept in Jack's chat
    var (svc, http) = NewService("openai");
    http.ReplyOk(OpenAiReply("Corner 9: carry more speed, you lose 0.30 s there.")).ReplyOk(OpenAiReply("Sure."));
    var line = await svc.ChatWithToolsAsync("Jack", question, Array.Empty<AiTool>(), answerTokens: 120, remember: false);
    Check("the line through the provider: one request, no tools, backed by the facts", !line.Failed && http.Calls.Count == 1
        && !http.Calls[0].Json.TryGetProperty("tools", out _) && http.Calls[0].Json.GetProperty("max_completion_tokens").GetInt32() == 120, line.Text);
    await svc.ChatAsync("Jack", "Tip?");
    Check("calm lines stay out of Jack's chat history", http.Calls[1].Json.GetProperty("messages").GetArrayLength() == 2);

    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-calm-{Guid.NewGuid():N}.json");
    try
    {
        var a = new AiChatService(new FakeHandler());
        a.Configure("openai", "k");
        Check("off by default", !a.CalmLines);
        a.CalmLines = true;
        await a.SaveSettingsAsync(path);
        var b = new AiChatService(new FakeHandler());
        await b.LoadSettingsAsync(path);
        Check("the switch is saved with the AI settings", b.CalmLines);
    }
    finally { File.Delete(path); }

    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        Check($"{lang}: the switch's texts", L.Get("ui.ai.calm_lines") != "ui.ai.calm_lines" && L.Get("ui.ai.calm_lines_hint").Contains("Codex"));
    }
    LocalizationService.Instance.SetLanguage("en");
}

Section("Talk-back: a question the rules don't know, answered with the AI (24 October 2026)");
{
    // As MainWindow.AnswerWithAiAsync asks it: the radio prompt, the coach's tools, a short answer, nothing kept
    var question = L.Get("chat.radio_question", "What's my best lap here?");
    Check("the radio prompt carries the question", question.Contains("What's my best lap here?") && question != "chat.radio_question", question);
    var (svc, http) = NewService("openai");
    http.ReplyOk(OpenAiToolCall("call_1", "lap_list", "{}"))
        .ReplyOk(OpenAiReply("Your best here is 90.5 seconds, lap 1. That came on fresh tyres. Want the sectors too?"))
        .ReplyOk(OpenAiReply("Sure."));
    var reply = await svc.ChatWithToolsAsync("Carlo", question, Tools(), answerTokens: 160, remember: false);
    var said = PitCrewSharp.Core.Coaching.TalkBack.FirstSentences(reply.Text, 2);
    Check("the answer after a tool round, cut to two sentences for the radio", !reply.Failed && reply.Calls.Count == 1
        && said == "Your best here is 90.5 seconds, lap 1. That came on fresh tyres.", reply.Text);
    Check("a short answer budget (160)", http.Calls[0].Json.GetProperty("max_completion_tokens").GetInt32() == 160);
    await svc.ChatAsync("Carlo", "Fuel?");
    Check("the radio question stays out of Carlo's chat history", http.Calls[2].Json.GetProperty("messages").GetArrayLength() == 2);

    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-talkback-ai-{Guid.NewGuid():N}.json");
    try
    {
        var a = new AiChatService(new FakeHandler());
        a.Configure("openai", "k");
        Check("talk-back with AI is on by default", a.TalkBackAi);
        a.TalkBackAi = false;
        await a.SaveSettingsAsync(path);
        var b = new AiChatService(new FakeHandler());
        await b.LoadSettingsAsync(path);
        Check("switched off, it stays off after a restart", !b.TalkBackAi);
        b.TalkBackAi = true;
        await b.SaveSettingsAsync(path);
        var c = new AiChatService(new FakeHandler());
        await c.LoadSettingsAsync(path);
        Check("switched on again, on", c.TalkBackAi);
    }
    finally { File.Delete(path); }

    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        Check($"{lang}: the switch's texts and the radio prompt", L.Get("ui.ai.talkback_ai") != "ui.ai.talkback_ai"
            && L.Get("ui.ai.talkback_ai_hint").Contains("Codex") && L.Get("chat.radio_question", "QQQ").Contains("QQQ"));
    }
    LocalizationService.Instance.SetLanguage("en");
}

Section("AI usage: requests and tokens since PitCrew started");
{
    var (svc, http) = NewService("openai");
    int changed = 0;
    svc.Usage.Changed += () => changed++;
    http.ReplyOk("""{"choices":[{"message":{"role":"assistant","content":"Brake later."},"finish_reason":"stop"}],"usage":{"prompt_tokens":120,"completion_tokens":8}}""");
    await svc.ChatAsync("Jack", "Tip?");
    Check("OpenAI: prompt and completion tokens counted", svc.Usage.Requests == 1 && svc.Usage.TokensIn == 120 && svc.Usage.TokensOut == 8 && changed == 1);

    var (anthropic, http2) = NewService("anthropic");
    http2.ReplyOk("""{"content":[{"type":"tool_use","id":"t1","name":"lap_list","input":{}}],"stop_reason":"tool_use","usage":{"input_tokens":900,"output_tokens":30}}""")
         .ReplyOk("""{"content":[{"type":"text","text":"Steady laps."}],"stop_reason":"end_turn","usage":{"input_tokens":1100,"output_tokens":12}}""");
    await anthropic.ChatWithToolsAsync("Jack", "Tip?", Tools());
    Check("Anthropic with tools: every round counted", anthropic.Usage.Requests == 2 && anthropic.Usage.TokensIn == 2000 && anthropic.Usage.TokensOut == 42);

    var (gemini, http3) = NewService("gemini");
    http3.ReplyOk("""{"candidates":[{"content":{"parts":[{"text":"Hold the line."}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":300,"candidatesTokenCount":10,"thoughtsTokenCount":50}}""");
    await gemini.ChatAsync("Jack", "Tip?");
    Check("Gemini: thinking tokens count as output", gemini.Usage.TokensIn == 300 && gemini.Usage.TokensOut == 60);

    var ollamaHttp = new FakeHandler().ReplyOk("{\"message\":{\"content\":\"Smooth \"},\"done\":false}\n{\"message\":{\"content\":\"hands.\"},\"done\":true,\"prompt_eval_count\":80,\"eval_count\":6}\n");
    var ollama = new AiChatService(ollamaHttp);
    ollama.Configure("ollama", "", "http://localhost:11434", "llama3");
    var said = await ollama.ChatAsync("Jack", "Tip?");
    Check("Ollama: one request, its tokens from the stream's last line", said == "Smooth hands." && ollama.Usage.Requests == 1
        && ollama.Usage.TokensIn == 80 && ollama.Usage.TokensOut == 6, said);

    var (silent, http4) = NewService("openai");
    http4.ReplyOk(OpenAiReply("No usage in this one."));
    await silent.ChatAsync("Jack", "Tip?");
    Check("an answer without a token count: the request still counts", silent.Usage.Requests == 1 && silent.Usage.TokensIn == 0);

    string fakeCodex = Path.Combine(AppContext.BaseDirectory, "CodexFake.exe");
    var codex = new AiChatService(new FakeHandler());
    codex.Configure("codex", null);
    codex.CodexPath = fakeCodex;
    await codex.ChatAsync("Jack", "Tip?");
    Check("Codex: counted as a request, no tokens (the subscription pays)", codex.Usage.Requests == 1 && codex.Usage.TokensIn == 0 && codex.Usage.TokensOut == 0);

    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var text = L.Get("ui.ai.usage", "12", "34.567", "2.345");
        Check($"{lang}: the cost line, numbers filled in", L.Get("ui.ai.usage_none") != "ui.ai.usage_none"
            && text.Contains("12") && text.Contains("34.567") && text.Contains("2.345") && !text.Contains('{'), text);
    }
    LocalizationService.Instance.SetLanguage("en");
}

// ── Model lists ────────────────────────────────────────────────────────────────────────
Section("Model list parsing");
{
    var openAi = AiModelCatalog.ParseOpenAi("""
        {"data":[
          {"id":"gpt-6-sol","created":200},{"id":"gpt-6-luna","created":300},{"id":"o3","created":100},
          {"id":"text-embedding-3-large","created":1},{"id":"whisper-1","created":1},{"id":"gpt-image-1","created":1},
          {"id":"gpt-4o-audio-preview","created":1},{"id":"tts-1","created":1},{"id":"gpt-6-luna-realtime","created":1},
          {"id":"omni-moderation-latest","created":1},{"id":"gpt-5-codex","created":1}]}
        """);
    Check("OpenAI: chat models only, newest first", string.Join(",", openAi) == "gpt-6-luna,gpt-6-sol,o3", string.Join(",", openAi));

    var (ids, hasMore, last) = AiModelCatalog.ParseAnthropic("""
        {"data":[{"id":"claude-opus-5-5","display_name":"Claude Opus 5.5"},{"id":"claude-sonnet-5"}],"has_more":true,"last_id":"claude-sonnet-5"}
        """);
    Check("Anthropic: ids in API order + paging cursor", string.Join(",", ids) == "claude-opus-5-5,claude-sonnet-5" && hasMore && last == "claude-sonnet-5");

    var gemini = AiModelCatalog.ParseGemini("""
        {"models":[
          {"name":"models/gemini-3.5-flash-lite","supportedGenerationMethods":["generateContent","countTokens"]},
          {"name":"models/gemini-3.8-flash","supportedGenerationMethods":["generateContent"]},
          {"name":"models/gemini-3.8-flash-image","supportedGenerationMethods":["generateContent"]},
          {"name":"models/gemini-embedding-001","supportedGenerationMethods":["embedContent"]},
          {"name":"models/gemma-3-27b-it","supportedGenerationMethods":["generateContent"]}]}
        """);
    Check("Gemini: text-generating gemini models, prefix stripped, newest first",
        string.Join(",", gemini) == "gemini-3.8-flash,gemini-3.5-flash-lite", string.Join(",", gemini));

    var openRouter = AiModelCatalog.ParseOpenRouter("""
        {"data":[
          {"id":"openai/gpt-6-luna","created":300,"architecture":{"output_modalities":["text"]}},
          {"id":"openai/gpt-6-luna:batch","created":300,"architecture":{"output_modalities":["text"]}},
          {"id":"google/gemini-3.1-flash-image","created":250,"architecture":{"output_modalities":["text","image"]}},
          {"id":"meta/llama-free:free","created":200,"architecture":{"output_modalities":["text"]}},
          {"id":"openrouter/auto","created":100}]}
        """);
    Check("OpenRouter: text output only, no :batch, keeps :free, newest first",
        string.Join(",", openRouter) == "openai/gpt-6-luna,meta/llama-free:free,openrouter/auto", string.Join(",", openRouter));

    var ollama = AiModelCatalog.ParseOllama("""{"models":[{"name":"llama3:latest"},{"name":"qwen3:8b"}]}""");
    Check("Ollama: installed model names", string.Join(",", ollama) == "llama3:latest,qwen3:8b");
}

Section("Model list fetching");
{
    // Anthropic pages its list: max page size requested, cursor followed, headers sent.
    var http = new FakeHandler()
        .ReplyOk("""{"data":[{"id":"claude-opus-5-5"}],"has_more":true,"last_id":"claude-opus-5-5"}""")
        .ReplyOk("""{"data":[{"id":"claude-sonnet-5"}],"has_more":false,"last_id":"claude-sonnet-5"}""");
    var svc = new AiChatService(http);
    svc.Configure("anthropic", "ant-key");
    var models = await svc.FetchModelsAsync();
    Check("Anthropic: both pages combined", string.Join(",", models) == "claude-opus-5-5,claude-sonnet-5", string.Join(",", models));
    Check("Anthropic: limit=1000 and cursor", http.Calls[0].Url.Contains("limit=1000") && http.Calls[1].Url.Contains("after_id=claude-opus-5-5"), http.Calls[1].Url);
    Check("Anthropic: auth headers", http.Calls[0].Headers["x-api-key"] == "ant-key" && http.Calls[0].Headers["anthropic-version"] == "2023-06-01");

    // The saved key belongs to one provider and must never be sent to another.
    var http2 = new FakeHandler();
    var svc2 = new AiChatService(http2);
    svc2.Configure("openai", "secret-openai-key");
    var other = await svc2.FetchModelsAsync("anthropic");
    Check("saved key is not sent to a different provider", other.Count == 0 && http2.Calls.Count == 0);

    // A key typed into the settings box (not saved yet) is used.
    http2.ReplyOk("""{"data":[{"id":"gpt-6-luna","created":1}]}""");
    var typed = await svc2.FetchModelsAsync("openai", "typed-key");
    Check("typed key is used", typed.Count == 1 && http2.Calls[0].Headers["Authorization"] == "Bearer typed-key");

    // Gemini: header auth
    var http3 = new FakeHandler().ReplyOk("""{"models":[{"name":"models/gemini-3.8-flash","supportedGenerationMethods":["generateContent"]}]}""");
    var svc3 = new AiChatService(http3);
    svc3.Configure("gemini", "g-key");
    var g = await svc3.FetchModelsAsync();
    Check("Gemini: key in header, not URL", g.Count == 1 && http3.Calls[0].Headers["x-goog-api-key"] == "g-key" && !http3.Calls[0].Url.Contains("key="), http3.Calls[0].Url);

    // OpenRouter: public, works with no key
    var http4 = new FakeHandler().ReplyOk("""{"data":[{"id":"openai/gpt-6-luna","created":1}]}""");
    var svc4 = new AiChatService(http4);
    svc4.Configure("openrouter", "");
    var r = await svc4.FetchModelsAsync();
    Check("OpenRouter: list needs no key", r.Count == 1 && !http4.Calls[0].Headers.ContainsKey("Authorization"));

    // Provider refuses: status is reported.
    var http5 = new FakeHandler().Reply(HttpStatusCode.Unauthorized, """{"error":"invalid key"}""");
    var svc5 = new AiChatService(http5);
    svc5.Configure("openai", "bad");
    try { await svc5.FetchModelsAsync(); Check("401 is reported", false, "no exception"); }
    catch (HttpRequestException ex) { Check("401 is reported with its status code", ex.StatusCode == HttpStatusCode.Unauthorized, ex.Message); }
}

// ── Settings file ──────────────────────────────────────────────────────────────────────
Section("Settings file");
{
    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-ai-{Guid.NewGuid():N}.json");
    try
    {
        var a = new AiChatService(new FakeHandler());
        a.Configure("openrouter", "or-key", model: "anthropic/claude-sonnet-5");
        await a.SaveSettingsAsync(path);
        var b = new AiChatService(new FakeHandler());
        var loaded = await b.LoadSettingsAsync(path);
        Check("provider, model and key survive a save/load", loaded && b.Provider == "openrouter"
            && b.Model == "anthropic/claude-sonnet-5" && b.HasApiKey);

        // A file written by an older PitCrew has no Model at all → the provider default.
        File.WriteAllText(path, """{"provider":"openai","apiKey":"","ollamaUrl":"http://localhost:11434","ollamaModel":"llama3"}""");
        var c = new AiChatService(new FakeHandler());
        await c.LoadSettingsAsync(path);
        Check("old settings file (no model) → provider default, not the retired gpt-4", c.Provider == "openai" && c.Model == "gpt-6-luna", c.Model);

        var d = new AiChatService(new FakeHandler());
        d.Configure("openai", "k");   // model = default
        await d.SaveSettingsAsync(path);
        Check("default model is stored as 'no choice'", File.ReadAllText(path).Contains("\"model\":null"), File.ReadAllText(path));
    }
    finally { File.Delete(path); }
}

// ── Language files ─────────────────────────────────────────────────────────────────────
Section("Translations of the new texts");
{
    string[] keys =
    {
        "chat.empty_reply", "ui.ai.model", "ui.ai.model_tip", "ui.ai.model_refresh_tip", "ui.ai.models_loading",
        "ui.ai.models_loaded", "ui.ai.models_failed", "ui.ai.models_need_key", "ui.ai.model_unknown",
        "ui.ai.key_stored", "ui.ai.openrouter_hint"
    };
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var missing = keys.Where(k => L.Get(k) == k).ToList();
        var formatOk = L.Get("chat.empty_reply", "X", "Y").Contains('X') && L.Get("chat.empty_reply", "X", "Y").Contains('Y')
                       && L.Get("ui.ai.models_loaded", 42).Contains("42")
                       && L.Get("ui.ai.models_failed", "boom").Contains("boom")
                       && L.Get("ui.ai.model_unknown", "m-1").Contains("m-1");
        Check($"{lang}: all keys present, placeholders filled", missing.Count == 0 && formatOk, string.Join(",", missing));
    }
    LocalizationService.Instance.SetLanguage("en");
}

// ── Live: OpenRouter's public catalogue ────────────────────────────────────────────────
if (live)
{
    Section("Live (OpenRouter public catalogue)");
    using var http = new HttpClient();
    var models = await AiModelCatalog.FetchAsync(http, "openrouter", "", "");
    Console.WriteLine($"  {models.Count} text models; newest: {string.Join(", ", models.Take(6))}");
    Check("catalogue is large", models.Count > 100, models.Count.ToString());
    Check("no :batch variants", !models.Any(m => m.EndsWith(":batch")));
    Check("our OpenRouter default exists", models.Contains(AiModelCatalog.DefaultModel("openrouter")));
    foreach (var m in AiModelCatalog.SuggestedModels("openrouter"))
        Check($"suggested '{m}' exists", models.Contains(m));
    // The direct APIs need a key, but OpenRouter mirrors the vendors' catalogues under vendor/ prefixes.
    Check("OpenAI default exists (as seen by OpenRouter)", models.Contains("openai/" + AiModelCatalog.DefaultModel("openai")));
    Check("Anthropic default exists (as seen by OpenRouter)", models.Contains("anthropic/" + AiModelCatalog.DefaultModel("anthropic")));
    Check("Gemini default exists (as seen by OpenRouter)", models.Contains("google/" + AiModelCatalog.DefaultModel("gemini")));
}

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;


// ── Fake provider ──────────────────────────────────────────────────────────────────────
sealed record Call(string Method, string Url, Dictionary<string, string> Headers, string Body)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;
}

/// <summary>The live session as the app's AppCoachLive gives it, for the coach tools' live side.</summary>
sealed class FakeLive : ICoachLive
{
    public int SessionId { get; set; }
    public PitCrewSharp.Core.Strategy.StrategySnapshot? Strategy { get; set; }
    public List<ParticipantTracker.Driver> FieldList { get; } = new();
    public IReadOnlyList<ParticipantTracker.Driver> Field => FieldList;
    public Dictionary<(string, string), float> Gaps { get; } = new();
    public float? GapBetween(string ahead, string behind) => Gaps.TryGetValue((ahead, behind), out var g) ? g : null;
    public List<CoachLine> Lines { get; } = new();
    public IReadOnlyList<CoachLine> RecentLines => Lines;
}

sealed class FakeHandler : HttpMessageHandler
{
    public readonly List<Call> Calls = new();
    private readonly Queue<(HttpStatusCode Status, string Json)> _replies = new();

    public FakeHandler Reply(HttpStatusCode status, string json) { _replies.Enqueue((status, json)); return this; }
    public FakeHandler ReplyOk(string json) => Reply(HttpStatusCode.OK, json);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);

        var call = new Call(request.Method.Method, request.RequestUri!.ToString(), headers, body);
        Calls.Add(call);

        if (_replies.Count == 0)
            throw new InvalidOperationException("Unexpected extra HTTP call to " + call.Url);
        var (status, json) = _replies.Dequeue();
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
