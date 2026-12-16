using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>
/// Everything PitCrew knows about the AI providers' models, in one place.
///
/// Model IDs used to be hard-coded in the request code, which left users stuck on whatever
/// was current when the app was written. Now the model is a setting, and the list the user
/// picks from is fetched live from the provider (so it never goes stale). The static
/// <see cref="SuggestedModels"/> are only a fallback for when the list cannot be fetched
/// (offline, no API key yet) — the model box is editable, so any ID can be typed in.
/// </summary>
public static class AiModelCatalog
{
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";
    public const string Gemini = "gemini";
    public const string OpenRouter = "openrouter";
    public const string Ollama = "ollama";
    /// <summary>The Codex CLI with the user's own ChatGPT login (Ai/CodexCli): no key, the model is Codex's unless chosen.</summary>
    public const string Codex = "codex";
    /// <summary>The Antigravity CLI (agy) with the user's own Google login (Ai/AntigravityCli): no key, agy's model unless chosen.</summary>
    public const string Antigravity = "antigravity";

    /// <summary>A provider run through a command-line agent with the user's own login (no key, no tokens counted, slow).</summary>
    public static bool IsCli(string provider) => provider is Codex or Antigravity;

    internal const string OpenAiBase = "https://api.openai.com/v1";
    internal const string AnthropicBase = "https://api.anthropic.com/v1";
    internal const string GeminiBase = "https://generativelanguage.googleapis.com/v1beta";
    internal const string OpenRouterBase = "https://openrouter.ai/api/v1";

    /// <summary>The model used when the user has not picked one. Update here when a provider retires it.</summary>
    public static string DefaultModel(string provider) => provider switch
    {
        OpenAi => "gpt-6-luna",
        Anthropic => "claude-sonnet-5",
        Gemini => "gemini-3.8-flash",
        OpenRouter => "openai/gpt-6-luna",
        Ollama => "llama3",
        _ => ""
    };

    /// <summary>Fallback choices shown when the live list is unavailable. The default comes first.</summary>
    public static IReadOnlyList<string> SuggestedModels(string provider) => provider switch
    {
        OpenAi => new[] { "gpt-6-luna", "gpt-6-sol", "gpt-6-astra" },
        Anthropic => new[] { "claude-sonnet-5", "claude-opus-5-5", "claude-opus-5", "claude-fable-5-1", "claude-haiku-4-5" },
        Gemini => new[] { "gemini-3.8-flash", "gemini-3.7-flash", "gemini-3.5-flash-lite" },
        OpenRouter => new[] { "openai/gpt-6-luna", "anthropic/claude-sonnet-5", "google/gemini-3.8-flash" },
        Ollama => new[] { "llama3" },
        _ => Array.Empty<string>()
    };

    /// <summary>Whether listing this provider's models needs the user's API key.</summary>
    public static bool ListNeedsApiKey(string provider) =>
        provider is OpenAi or Anthropic or Gemini;

    /// <summary>Gemini lists models as "models/gemini-…"; the request URL wants them without the prefix.</summary>
    public static string NormalizeModelId(string provider, string? model)
    {
        var id = (model ?? "").Trim();
        if (provider == Gemini && id.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            id = id["models/".Length..];
        return id;
    }

    /// <summary>
    /// Fetch the models the provider currently offers, newest first where the provider says so.
    /// Throws <see cref="HttpRequestException"/> (with StatusCode) when the provider refuses.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FetchAsync(
        HttpClient http, string provider, string apiKey, string ollamaUrl, CancellationToken ct = default)
    {
        if (ListNeedsApiKey(provider) && string.IsNullOrWhiteSpace(apiKey))
            return Array.Empty<string>();

        switch (provider)
        {
            case OpenAi:
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{OpenAiBase}/models");
                req.Headers.Add("Authorization", $"Bearer {apiKey}");
                return ParseOpenAi(await SendAsync(http, req, ct));
            }
            case Anthropic:
                return await FetchAnthropicAsync(http, apiKey, ct);
            case Gemini:
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{GeminiBase}/models?pageSize=1000");
                req.Headers.Add("x-goog-api-key", apiKey);
                return ParseGemini(await SendAsync(http, req, ct));
            }
            case OpenRouter:
            {
                // The catalogue is public — it works before the user has entered a key.
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{OpenRouterBase}/models");
                return ParseOpenRouter(await SendAsync(http, req, ct));
            }
            case Ollama:
            {
                var url = string.IsNullOrWhiteSpace(ollamaUrl) ? "http://localhost:11434" : ollamaUrl.TrimEnd('/');
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{url}/api/tags");
                return ParseOllama(await SendAsync(http, req, ct));
            }
            case Antigravity:
                return await Ai.AntigravityCli.ModelsAsync(ct: ct);   // the account's own list, from agy
            default:
                return Array.Empty<string>();
        }
    }

    // Anthropic pages its list (default 20 per page). Ask for the maximum and follow the cursor.
    private static async Task<IReadOnlyList<string>> FetchAnthropicAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        var all = new List<string>();
        string? after = null;
        for (var page = 0; page < 5; page++)
        {
            var url = $"{AnthropicBase}/models?limit=1000" + (after == null ? "" : $"&after_id={Uri.EscapeDataString(after)}");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("x-api-key", apiKey);
            req.Headers.Add("anthropic-version", "2023-06-01");

            var (ids, hasMore, lastId) = ParseAnthropic(await SendAsync(http, req, ct));
            all.AddRange(ids);
            if (!hasMore || string.IsNullOrEmpty(lastId)) break;
            after = lastId;
        }
        return all;
    }

    private static async Task<string> SendAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        using var response = await http.SendAsync(req, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)response.StatusCode} {response.ReasonPhrase}: {Truncate(body)}", null, response.StatusCode);
        return body;
    }

    private static string Truncate(string s) => s.Length <= 100 ? s : s[..100];

    // ── Parsers (public so the test tool can run them against captured JSON) ──────────────────────────

    private static readonly string[] OpenAiNonChat =
    {
        "audio", "realtime", "transcribe", "tts", "image", "embedding", "moderation",
        "instruct", "codex", "search", "deep-research", "whisper", "dall-e", "sora", "davinci", "babbage"
    };

    public static IReadOnlyList<string> ParseOpenAi(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return Array.Empty<string>();

        var models = new List<(string Id, long Created)>();
        foreach (var m in data.EnumerateArray())
        {
            var id = GetString(m, "id");
            if (id == null) continue;
            var chatFamily = id.StartsWith("gpt-", StringComparison.Ordinal)
                          || id.StartsWith("chatgpt-", StringComparison.Ordinal)
                          || (id.Length > 1 && id[0] == 'o' && char.IsDigit(id[1]));
            if (!chatFamily || OpenAiNonChat.Any(t => id.Contains(t, StringComparison.Ordinal))) continue;
            models.Add((id, m.TryGetProperty("created", out var c) && c.TryGetInt64(out var created) ? created : 0));
        }
        return models.OrderByDescending(x => x.Created).ThenBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).ToList();
    }

    public static (IReadOnlyList<string> Ids, bool HasMore, string? LastId) ParseAnthropic(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ids = new List<string>();
        if (root.TryGetProperty("data", out var data))
            foreach (var m in data.EnumerateArray())
                if (GetString(m, "id") is { } id) ids.Add(id);   // the API lists newest first

        var hasMore = root.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
        return (ids, hasMore, GetString(root, "last_id"));
    }

    private static readonly string[] GeminiNonChat =
        { "image", "tts", "live", "native-audio", "embedding", "robotics", "computer-use", "aqa" };

    public static IReadOnlyList<string> ParseGemini(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("models", out var models)) return Array.Empty<string>();

        var ids = new List<string>();
        foreach (var m in models.EnumerateArray())
        {
            var name = NormalizeModelId(Gemini, GetString(m, "name"));
            if (!name.StartsWith("gemini", StringComparison.Ordinal)) continue;
            if (GeminiNonChat.Any(t => name.Contains(t, StringComparison.Ordinal))) continue;

            // Only models that can generate text; the list also has embedding-only models etc.
            if (m.TryGetProperty("supportedGenerationMethods", out var methods) &&
                !methods.EnumerateArray().Any(x => x.GetString() == "generateContent")) continue;

            ids.Add(name);
        }
        // Gemini gives no release date; descending IDs put gemini-3.x above gemini-2.x.
        return ids.OrderByDescending(x => x, StringComparer.Ordinal).ToList();
    }

    public static IReadOnlyList<string> ParseOpenRouter(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return Array.Empty<string>();

        var models = new List<(string Id, long Created)>();
        foreach (var m in data.EnumerateArray())
        {
            var id = GetString(m, "id");
            if (id == null) continue;
            if (id.EndsWith(":batch", StringComparison.Ordinal)) continue;   // async batch variants can't answer a chat turn

            // Chat needs text out. Skip image/audio generators (their output_modalities carry more than "text").
            if (m.TryGetProperty("architecture", out var arch) &&
                arch.TryGetProperty("output_modalities", out var outs) && outs.ValueKind == JsonValueKind.Array)
            {
                var mods = outs.EnumerateArray().Select(x => x.GetString()).ToList();
                if (!mods.Contains("text") || mods.Any(x => x != "text")) continue;
            }
            models.Add((id, m.TryGetProperty("created", out var c) && c.TryGetInt64(out var created) ? created : 0));
        }
        return models.OrderByDescending(x => x.Created).ThenBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).ToList();
    }

    public static IReadOnlyList<string> ParseOllama(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var names = new List<string>();
        if (doc.RootElement.TryGetProperty("models", out var models))
            foreach (var m in models.EnumerateArray())
                if (GetString(m, "name") is { } name) names.Add(name);
        return names;
    }

    private static string? GetString(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;
}
