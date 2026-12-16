using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Conversations in which the coach looks things up with PitCrew's tools (Docs/PLAN-AI-COACHING.md, part 3): the model asks
/// for a tool, PitCrew runs it and sends the result back, until the model answers. Every provider has its own format. The
/// conversation is kept as that provider's JSON, so what the model sends (Claude's thinking blocks with their signatures,
/// Gemini's thought signatures, OpenRouter's reasoning details) goes back to it unchanged: the providers require that for
/// tool use with their reasoning models.
/// </summary>
public partial class AiChatService
{
    /// <summary>After this many rounds of tool calls the model has to answer with what it has.</summary>
    public const int MaxToolRounds = 6;
    /// <summary>The answer budget with tools: a chat answer or a debrief rather than a spoken one-liner.</summary>
    public const int ToolAnswerTokens = 600;
    private static readonly TimeSpan ToolTimeLimit = TimeSpan.FromSeconds(15);

    /// <summary>Added for every coach that has tools. English, like the identity rule; the answer language is set apart.</summary>
    public const string ToolRule =
        "TOOLS: You can look up the driver's data with PitCrew's tools (laps, corners, fuel, tyres, setup, the race). "
        + "Look it up instead of guessing: every number you say must come from a tool result in this conversation. "
        + "If the data isn't there, say so in a few words. Answer in your own voice; don't recite the raw data.";

    /// <summary>
    /// Told to the model once when its answer holds numbers PitCrew didn't give (NumberGuard): it may look them up or leave
    /// them out. English, like the other rules.
    /// </summary>
    public const string NumberCheck =
        "NUMBER CHECK: these numbers in your answer are not in PitCrew's data: {0}. Every number you say must come from a "
        + "tool result in this conversation or from the question. Look them up with the tools or leave them out, and give "
        + "your whole answer again.";

    private sealed record ToolRequest(string Id, string Name, string Arguments);

    /// <summary>One round with the provider: its text, the tools it asked for, and its own message for the conversation.</summary>
    private sealed record ToolRound(string Text, bool Truncated, List<ToolRequest> Requests, JsonNode? Message, string? Error);

    /// <summary>
    /// Ask a coach something with <paramref name="tools"/> to look things up. Only the question and the final answer are
    /// kept in the coach's chat history; the tool calls come back in the reply (for the eval and the log), not in the history.
    /// </summary>
    /// <param name="context">Extra context for the system prompt, as the plain chat's race context (the AI tab's trained
    /// driver profile); the session data itself comes from the tools.</param>
    /// <param name="guardNumbers">The number guard (on unless a caller has its own): every number in the answer must be
    /// one PitCrew gave in this conversation. Unbacked numbers get the model one more try (<see cref="NumberCheck"/>);
    /// after that the sentences that hold them are left out, and with nothing left the answer fails.</param>
    /// <param name="remember">Keep the question and answer in the coach's chat history (not for a calm-moment line: its
    /// facts would crowd the history, and the next line gets its own).</param>
    public async Task<AiToolReply> ChatWithToolsAsync(string persona, string userMessage, IReadOnlyList<AiTool> tools,
        int answerTokens = ToolAnswerTokens, string? lang = null, string? context = null, bool guardNumbers = true,
        CancellationToken ct = default, bool remember = true)
    {
        var calls = new List<AiToolCall>();
        ct.ThrowIfCancellationRequested();
        if (!IsConfigured) return new(L.Get("chat.ai_not_configured"), calls, 0, true);
        if (!PersonaPrompts.ContainsKey(persona)) return new(L.Get("chat.unknown_persona", persona), calls, 0, true);
        if (!_serverPromptsLoaded) await LoadServerPromptsAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(lang)) lang = LocalizationService.Instance.CurrentLanguage;

        string system = BuildSystemPrompt(persona, lang, context) + (tools.Count > 0 ? "\n\n" + ToolRule : "");
        if (_provider == AiModelCatalog.Codex)
            return await ChatWithCodexAsync(persona, userMessage, tools, system, context, guardNumbers, ct, remember);
        if (_provider == AiModelCatalog.Antigravity)
            return await ChatWithAntigravityAsync(persona, userMessage, tools, system, context, guardNumbers, ct, remember);
        var history = _conversations[persona];
        var conversation = StartConversation(system, history, userMessage);
        int round = 0;
        bool checkedOnce = false;
        try
        {
            while (true)
            {
                round++;
                bool mustAnswer = round > MaxToolRounds || tools.Count == 0;
                var reply = await ToolRoundAsync(system, conversation, tools, answerTokens, mustAnswer, ct);
                if (reply.Error != null) return new(reply.Error, calls, round, true);

                if (reply.Requests.Count == 0 || mustAnswer)
                {
                    var text = reply.Text.Trim();
                    if (text.Length == 0) return new(L.Get("chat.empty_reply", ProviderLabel(_provider), Model), calls, round, true);

                    IReadOnlyList<string> unbacked = Array.Empty<string>();
                    if (guardNumbers)
                    {
                        // What PitCrew gave in this conversation: the question (with its data), the context, every tool result
                        var guard = new NumberGuard(new[] { userMessage, context ?? "" }.Concat(calls.Select(c => c.Result)));
                        unbacked = guard.Unbacked(text);
                        if (unbacked.Count > 0 && !checkedOnce && reply.Message != null)
                        {
                            checkedOnce = true;
                            LogGuard(persona, $"not in PitCrew's data: {string.Join(", ", unbacked)}; asked once more");
                            conversation.Add(reply.Message);
                            AddUserText(conversation, string.Format(NumberCheck, string.Join(", ", unbacked)) + "\n\n" + LanguageInstruction(lang));
                            continue;
                        }
                        if (unbacked.Count > 0)
                        {
                            text = guard.KeepBacked(text);
                            LogGuard(persona, $"still not in PitCrew's data: {string.Join(", ", unbacked)}; "
                                + (text.Length > 0 ? "those sentences left out" : "nothing left, not shown"));
                            if (text.Length == 0)
                                return new(L.Get("chat.numbers_unbacked", ProviderLabel(_provider)), calls, round, true) { Unbacked = unbacked };
                        }
                        else if (checkedOnce) LogGuard(persona, "the second answer is backed");
                    }

                    if (remember)
                    {
                        history.Add(new ChatMessage("user", userMessage));
                        history.Add(new ChatMessage("assistant", text));
                        if (history.Count > 20) history.RemoveRange(0, history.Count - 20);
                    }
                    return new(text, calls, round, false) { Unbacked = unbacked };
                }

                if (reply.Message != null) conversation.Add(reply.Message);
                var results = new List<(ToolRequest Request, AiToolCall Call)>();
                foreach (var request in reply.Requests)
                {
                    var call = await RunToolAsync(tools, request, ct);
                    calls.Add(call);
                    results.Add((request, call));
                }
                AddToolResults(conversation, results);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return new(L.Get("chat.rate_limit_reached"), calls, round, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AiChat] Tool chat error: {ex.Message}");
            return new(L.Get("chat.ai_error", ex.Message), calls, round, true);
        }
    }

    private JsonArray StartConversation(string system, List<ChatMessage> history, string userMessage)
    {
        var messages = new JsonArray();
        switch (_provider)
        {
            case AiModelCatalog.Anthropic:   // the system prompt goes beside the messages
                foreach (var m in history) messages.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = userMessage });
                break;
            case AiModelCatalog.Gemini:      // the same, with "model" for the coach's turns
                foreach (var m in history) messages.Add(GeminiText(m.Role == "assistant" ? "model" : "user", m.Content));
                messages.Add(GeminiText("user", userMessage));
                break;
            default:                         // OpenAI, OpenRouter, Ollama: the system prompt is the first message
                messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
                foreach (var m in history) messages.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = userMessage });
                break;
        }
        return messages;
    }

    private static JsonObject GeminiText(string role, string text) =>
        new() { ["role"] = role, ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) };

    /// <summary>
    /// One round, with the same thinking-room retry as the plain chat (<see cref="CompleteAsync"/>): a reasoning model
    /// that spends the whole budget on thinking gets one retry with room, and keeps that room for the next calls.
    /// </summary>
    private async Task<ToolRound> ToolRoundAsync(string system, JsonArray conversation, IReadOnlyList<AiTool> tools,
        int answerTokens, bool mustAnswer, CancellationToken ct)
    {
        var key = $"{_provider}|{Model}";
        bool hasRoom = _needsThinkingRoom.ContainsKey(key);
        var reply = await SendToolRoundAsync(system, conversation, tools, hasRoom ? answerTokens + ThinkingTokens : answerTokens, mustAnswer, ct);
        if (reply.Error == null && reply.Requests.Count == 0 && string.IsNullOrWhiteSpace(reply.Text) && reply.Truncated && !hasRoom)
        {
            _needsThinkingRoom[key] = true;
            reply = await SendToolRoundAsync(system, conversation, tools, answerTokens + ThinkingTokens, mustAnswer, ct);
        }
        return reply;
    }

    private async Task<ToolRound> SendToolRoundAsync(string system, JsonArray conversation, IReadOnlyList<AiTool> tools,
        int maxTokens, bool mustAnswer, CancellationToken ct)
    {
        var (url, body, decorate) = BuildToolRequest(system, conversation, tools, maxTokens, mustAnswer);
        var (status, text) = await _rateLimiter.ExecuteAsync(_provider, async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            decorate(request);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _client.SendAsync(request, ct);
            var responseText = await response.Content.ReadAsStringAsync(ct);
            Usage.Add(responseText);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new HttpRequestException("Rate limited", null, response.StatusCode);
            return (response.StatusCode, responseText);
        }, ct);

        if ((int)status is < 200 or > 299) return Failed(status, text);
        return _provider switch
        {
            AiModelCatalog.Anthropic => ParseAnthropicRound(text),
            AiModelCatalog.Gemini => ParseGeminiRound(text),
            AiModelCatalog.Ollama => ParseOllamaRound(text),
            _ => ParseChatCompletionsRound(text),
        };
    }

    private ToolRound Failed(HttpStatusCode status, string body) =>
        new("", false, new(), null, L.Get("chat.provider_error", ProviderLabel(_provider), status, Snippet(body)));

    private (string Url, string Body, Action<HttpRequestMessage> Decorate) BuildToolRequest(
        string system, JsonArray conversation, IReadOnlyList<AiTool> tools, int maxTokens, bool mustAnswer)
    {
        // A node can have only one parent, so every request gets its own copy of the conversation and the schemas.
        bool withTools = tools.Count > 0;
        JsonArray FunctionTools() => new(tools.Select(t => (JsonNode)new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Parameters.DeepClone() },
        }).ToArray());

        switch (_provider)
        {
            case AiModelCatalog.Anthropic:
            {
                var request = new JsonObject
                {
                    ["model"] = Model,
                    ["max_tokens"] = maxTokens,
                    ["system"] = system,
                    ["messages"] = conversation.DeepClone(),
                };
                if (withTools)
                {
                    request["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
                    {
                        ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = t.Parameters.DeepClone(),
                    }).ToArray());
                    request["tool_choice"] = new JsonObject { ["type"] = mustAnswer ? "none" : "auto" };
                }
                return ($"{AiModelCatalog.AnthropicBase}/messages", request.ToJsonString(), r =>
                {
                    r.Headers.Add("x-api-key", _apiKey);
                    r.Headers.Add("anthropic-version", "2023-06-01");
                });
            }
            case AiModelCatalog.Gemini:
            {
                var request = new JsonObject
                {
                    ["system_instruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
                    ["contents"] = conversation.DeepClone(),
                    ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = maxTokens },
                };
                if (withTools)
                {
                    // Gemini rejects an object schema without properties: a tool without arguments has no "parameters"
                    request["tools"] = new JsonArray(new JsonObject
                    {
                        ["functionDeclarations"] = new JsonArray(tools.Select(t =>
                        {
                            var declaration = new JsonObject { ["name"] = t.Name, ["description"] = t.Description };
                            if (t.HasParameters) declaration["parameters"] = t.Parameters.DeepClone();
                            return (JsonNode)declaration;
                        }).ToArray()),
                    });
                    request["toolConfig"] = new JsonObject
                    {
                        ["functionCallingConfig"] = new JsonObject { ["mode"] = mustAnswer ? "NONE" : "AUTO" },
                    };
                }
                return ($"{AiModelCatalog.GeminiBase}/models/{Uri.EscapeDataString(Model)}:generateContent", request.ToJsonString(),
                    r => r.Headers.Add("x-goog-api-key", _apiKey));
            }
            case AiModelCatalog.Ollama:
            {
                var request = new JsonObject
                {
                    ["model"] = _ollamaModel,
                    ["messages"] = conversation.DeepClone(),
                    ["stream"] = false,
                    ["think"] = false,
                };
                // Ollama has no tool_choice: to make the model answer, the tools are left out
                if (withTools && !mustAnswer) request["tools"] = FunctionTools();
                return ($"{_ollamaUrl}/api/chat", request.ToJsonString(), _ => { });
            }
            default:
            {
                bool openRouter = _provider == AiModelCatalog.OpenRouter;
                var request = new JsonObject
                {
                    ["model"] = Model,
                    ["messages"] = conversation.DeepClone(),
                    // OpenAI's current models want max_completion_tokens; OpenRouter speaks max_tokens (as in the plain chat)
                    [openRouter ? "max_tokens" : "max_completion_tokens"] = maxTokens,
                };
                if (withTools)
                {
                    request["tools"] = FunctionTools();
                    request["tool_choice"] = mustAnswer ? "none" : "auto";
                }
                string url = openRouter ? $"{AiModelCatalog.OpenRouterBase}/chat/completions" : $"{AiModelCatalog.OpenAiBase}/chat/completions";
                return (url, request.ToJsonString(), r =>
                {
                    r.Headers.Add("Authorization", $"Bearer {_apiKey}");
                    if (openRouter)
                    {
                        r.Headers.Add("HTTP-Referer", "https://pitcrewdrive.nl");
                        r.Headers.Add("X-OpenRouter-Title", "PitCrew");
                    }
                });
            }
        }
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Arguments as JSON text: OpenAI sends a string, Ollama and Gemini an object.</summary>
    private static string Args(JsonNode? node) => node == null ? "{}" : Str(node) ?? node.ToJsonString();

    private ToolRound ParseChatCompletionsRound(string body)
    {
        var root = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        // OpenRouter can report an upstream failure as a 200 with an "error" object and no choices
        if (root["choices"] is not JsonArray { Count: > 0 } choices)
            return root["error"] is JsonNode error ? Failed(HttpStatusCode.OK, error.ToJsonString()) : new("", false, new(), null, null);

        var choice = choices[0]!;
        var message = choice["message"] as JsonObject;
        var requests = new List<ToolRequest>();
        if (message?["tool_calls"] is JsonArray toolCalls)
            foreach (var call in toolCalls)
                requests.Add(new(Str(call?["id"]) ?? "", Str(call?["function"]?["name"]) ?? "", Args(call?["function"]?["arguments"])));
        return new(Str(message?["content"]) ?? "", Str(choice["finish_reason"]) == "length", requests, message?.DeepClone(), null);
    }

    private static ToolRound ParseAnthropicRound(string body)
    {
        var root = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        var content = root["content"] as JsonArray ?? new JsonArray();
        var text = new StringBuilder();
        var requests = new List<ToolRequest>();
        foreach (var block in content)
            switch (Str(block?["type"]))
            {
                case "text": text.Append(Str(block!["text"])); break;
                case "tool_use": requests.Add(new(Str(block!["id"]) ?? "", Str(block["name"]) ?? "", Args(block["input"]))); break;
            }
        // The whole content goes back as it came, thinking blocks and their signatures included
        var message = new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() };
        return new(text.ToString(), Str(root["stop_reason"]) == "max_tokens", requests, message, null);
    }

    private static ToolRound ParseGeminiRound(string body)
    {
        var root = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        if (root["candidates"] is not JsonArray { Count: > 0 } candidates) return new("", false, new(), null, null);
        var candidate = candidates[0]!;
        var content = candidate["content"] as JsonObject;
        var text = new StringBuilder();
        var requests = new List<ToolRequest>();
        // When thinking eats the whole budget there is no content at all; thought summaries are not part of the answer
        if (content?["parts"] is JsonArray parts)
            foreach (var part in parts)
            {
                if (part?["functionCall"] is JsonObject call)
                {
                    requests.Add(new(Str(call["id"]) ?? "", Str(call["name"]) ?? "", Args(call["args"])));
                    continue;
                }
                if (part?["thought"] is JsonValue thought && thought.TryGetValue<bool>(out bool isThought) && isThought) continue;
                text.Append(Str(part?["text"]));
            }
        // Back as it came: the parts carry Gemini's thought signatures
        var message = content?.DeepClone() as JsonObject;
        if (message != null && message["role"] == null) message["role"] = "model";
        return new(text.ToString(), Str(candidate["finishReason"]) == "MAX_TOKENS", requests, message, null);
    }

    private ToolRound ParseOllamaRound(string body)
    {
        var root = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        if (Str(root["error"]) is { } error) return Failed(HttpStatusCode.OK, error);
        var message = root["message"] as JsonObject;
        var requests = new List<ToolRequest>();
        if (message?["tool_calls"] is JsonArray toolCalls)
            foreach (var call in toolCalls)
                requests.Add(new(Str(call?["id"]) ?? "", Str(call?["function"]?["name"]) ?? "", Args(call?["function"]?["arguments"])));
        return new(Str(message?["content"]) ?? "", Str(root["done_reason"]) == "length", requests, message?.DeepClone(), null);
    }

    private void AddToolResults(JsonArray conversation, List<(ToolRequest Request, AiToolCall Call)> results)
    {
        switch (_provider)
        {
            case AiModelCatalog.Anthropic:
            {
                var blocks = new JsonArray();
                foreach (var (request, call) in results)
                {
                    var block = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = request.Id, ["content"] = call.Result };
                    if (call.Failed) block["is_error"] = true;
                    blocks.Add(block);
                }
                conversation.Add(new JsonObject { ["role"] = "user", ["content"] = blocks });
                break;
            }
            case AiModelCatalog.Gemini:
            {
                var parts = new JsonArray();
                foreach (var (request, call) in results)
                {
                    // Gemini wants the result as an object
                    var parsed = ParseOrText(call.Result);
                    var response = parsed as JsonObject ?? new JsonObject { ["result"] = parsed };
                    var functionResponse = new JsonObject { ["name"] = request.Name, ["response"] = response };
                    if (request.Id.Length > 0) functionResponse["id"] = request.Id;
                    parts.Add(new JsonObject { ["functionResponse"] = functionResponse });
                }
                conversation.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
                break;
            }
            case AiModelCatalog.Ollama:
                foreach (var (request, call) in results)
                    conversation.Add(new JsonObject { ["role"] = "tool", ["content"] = call.Result, ["tool_name"] = request.Name });
                break;
            default:
                foreach (var (request, call) in results)
                    conversation.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = request.Id, ["content"] = call.Result });
                break;
        }
    }

    /// <summary>A plain user turn in the provider's format (the number check).</summary>
    private void AddUserText(JsonArray conversation, string text) =>
        conversation.Add(_provider == AiModelCatalog.Gemini
            ? GeminiText("user", text)
            : new JsonObject { ["role"] = "user", ["content"] = text });

    private static void LogGuard(string persona, string text) =>
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] NumberGuard: {persona}: {text}{Environment.NewLine}");

    private static JsonNode? ParseOrText(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }

    private static async Task<AiToolCall> RunToolAsync(IReadOnlyList<AiTool> tools, ToolRequest request, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        string result;
        bool failed = false;
        var tool = tools.FirstOrDefault(t => t.Name == request.Name);
        if (tool == null)
        {
            result = ToolJson.Error($"no tool '{request.Name}'");
            failed = true;
        }
        else
        {
            try
            {
                JsonElement args;
                using (var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(request.Arguments) ? "{}" : request.Arguments))
                    args = doc.RootElement.Clone();
                // Database reads block: off the caller's thread, with a time limit
                var run = Task.Run(() => tool.Run(args), ct);
                if (await Task.WhenAny(run, Task.Delay(ToolTimeLimit, ct)) != run)
                {
                    result = ToolJson.Error("the tool took too long");
                    failed = true;
                }
                else result = ToolJson.Serialize(await run);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = ToolJson.Error(ex.Message);
                failed = true;
            }
        }

        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] AiTool: {request.Name}({Clip(request.Arguments, 80)}) "
            + $"{watch.ElapsedMilliseconds} ms, {result.Length} chars{(failed ? ", failed: " + Clip(result, 120) : "")}{Environment.NewLine}");
        return new AiToolCall(request.Name, request.Arguments, result, watch.ElapsedMilliseconds, failed);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
