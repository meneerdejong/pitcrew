using System.Text.Json.Nodes;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// What the AI cost since PitCrew started (Docs/PLAN-AI-COACHING.md part 8): the requests, and the tokens the providers
/// report for them. Tokens, not money: prices differ per model and change, and the provider's own bill is the truth. Codex
/// reports no tokens (the user's subscription pays), so its runs count as requests only.
/// </summary>
public sealed class AiUsage
{
    private long _requests, _tokensIn, _tokensOut;

    public long Requests => Interlocked.Read(ref _requests);
    public long TokensIn => Interlocked.Read(ref _tokensIn);
    public long TokensOut => Interlocked.Read(ref _tokensOut);

    /// <summary>After every request (any thread).</summary>
    public event Action? Changed;

    /// <summary>One request and what its answer says it cost (<see cref="Read"/>).</summary>
    public void Add(string? responseBody)
    {
        var (input, output) = Read(responseBody);
        Interlocked.Increment(ref _requests);
        Interlocked.Add(ref _tokensIn, input);
        Interlocked.Add(ref _tokensOut, output);
        Changed?.Invoke();
    }

    /// <summary>Tokens only, for a request already counted (the lines of Ollama's streamed answer).</summary>
    public void AddTokens(int input, int output)
    {
        if (input == 0 && output == 0) return;
        Interlocked.Add(ref _tokensIn, input);
        Interlocked.Add(ref _tokensOut, output);
        Changed?.Invoke();
    }

    /// <summary>
    /// The tokens a provider says an answer cost, in each one's own words: OpenAI and OpenRouter (prompt/completion),
    /// Anthropic (input/output), Gemini (usageMetadata, thinking included), Ollama (prompt_eval_count/eval_count). 0 when the
    /// answer doesn't say.
    /// </summary>
    public static (int In, int Out) Read(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody)) return (0, 0);
        try
        {
            if (JsonNode.Parse(responseBody) is not JsonObject root) return (0, 0);
            if (root["usage"] is JsonObject u)
                return (Int(u["prompt_tokens"]) + Int(u["input_tokens"]), Int(u["completion_tokens"]) + Int(u["output_tokens"]));
            if (root["usageMetadata"] is JsonObject g)
                return (Int(g["promptTokenCount"]), Int(g["candidatesTokenCount"]) + Int(g["thoughtsTokenCount"]));
            return (Int(root["prompt_eval_count"]), Int(root["eval_count"]));
        }
        catch (System.Text.Json.JsonException)
        {
            return (0, 0);
        }
    }

    private static int Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out int n) ? n : 0;
}
