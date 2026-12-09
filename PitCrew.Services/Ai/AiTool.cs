using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// One read-only tool the AI coach may call to look something up in PitCrew's own data (Docs/PLAN-AI-COACHING.md, part 3).
/// Provider-neutral: <see cref="AiChatService"/> turns it into each provider's function-calling format, and a local MCP
/// server can serve the same list.
/// </summary>
/// <param name="Name">snake_case, the same for every provider ("lap_compare").</param>
/// <param name="Description">What it returns, in English: the model reads this to decide when to call it.</param>
/// <param name="Parameters">A JSON schema object (type, properties, required) built with <see cref="ToolSchema"/>.</param>
/// <param name="Run">The handler: the arguments as sent by the model, the result as an object that becomes JSON. It may
/// block (database reads); the caller runs it off the UI thread with a time limit.</param>
public sealed record AiTool(string Name, string Description, JsonObject Parameters, Func<JsonElement, object> Run)
{
    public bool HasParameters => Parameters["properties"] is JsonObject { Count: > 0 };
}

/// <summary>A tool call as the model made it and what PitCrew answered, kept so an eval can replay the conversation.</summary>
public sealed record AiToolCall(string Name, string Arguments, string Result, long Milliseconds, bool Failed);

/// <summary>
/// The answer of a conversation with tools. <paramref name="Failed"/>: the provider refused or broke off (Text then says
/// why, readable for the user, as the plain chat does).
/// </summary>
public sealed record AiToolReply(string Text, IReadOnlyList<AiToolCall> Calls, int Rounds, bool Failed)
{
    /// <summary>
    /// Numbers the model kept saying that PitCrew never gave it (NumberGuard), after its second try: the sentences with them
    /// were left out of <see cref="Text"/>, or (nothing left) the reply failed. Empty when every number was backed.
    /// </summary>
    public IReadOnlyList<string> Unbacked { get; init; } = Array.Empty<string>();
}

/// <summary>How a tool's result goes to the model: compact JSON, unknown values left out, accents and Korean kept readable.</summary>
public static class ToolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(object? result) => result switch
    {
        null => "{}",
        string text => text,
        _ => JsonSerializer.Serialize(result, Options),
    };

    public static string Error(string message) => JsonSerializer.Serialize(new { error = message }, Options);
}

/// <summary>
/// The small part of JSON schema every provider accepts (Gemini takes only an OpenAPI subset): objects with typed
/// properties, descriptions, enums and required names.
/// </summary>
public static class ToolSchema
{
    public static JsonObject Object(params (string Name, JsonObject Schema, bool Required)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, schema, isRequired) in properties)
        {
            props[name] = schema;
            if (isRequired) required.Add(name);
        }
        var result = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0) result["required"] = required;
        return result;
    }

    public static JsonObject None() => Object();

    public static JsonObject Integer(string description) =>
        new() { ["type"] = "integer", ["description"] = description };

    public static JsonObject Text(string description, params string[] choices)
    {
        var result = new JsonObject { ["type"] = "string", ["description"] = description };
        if (choices.Length > 0) result["enum"] = new JsonArray(choices.Select(c => (JsonNode)c).ToArray());
        return result;
    }
}
