using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The Antigravity CLI as a provider (Ai/AntigravityCli): the user's own Google login in agy pays, no API key. Like Codex,
/// one run per question with PitCrew's coach tools from its MCP server, and too slow for anything said while driving: for
/// the chat, the Analyse button and the reports after a session.
/// </summary>
public partial class AiChatService
{
    /// <summary>An agy.exe to use instead of the installed one (tests); null: find it.</summary>
    public string? AntigravityPath { get; set; }

    private Task<AiToolReply> ChatWithAntigravityAsync(string persona, string userMessage, IReadOnlyList<AiTool> tools,
        string system, string? context, bool guardNumbers, CancellationToken ct, bool remember)
    {
        if (AntigravityCli.Find(AntigravityPath) is not { } agy)
            return Task.FromResult(new AiToolReply(L.Get("ui.ai.antigravity_not_installed"), new List<AiToolCall>(), 0, true));
        return ChatWithCliAsync("Antigravity", (request, server) => AntigravityCli.RunAsync(request, agy, server, ct),
            persona, userMessage, tools, system, context, guardNumbers, ct, remember);
    }

    /// <summary>The plain chat (no tools) through Antigravity: the conversation so far in one question.</summary>
    private async Task<string> CallAntigravityAsync(string systemPrompt, List<ChatMessage> history)
    {
        if (AntigravityCli.Find(AntigravityPath) is not { } agy) return L.Get("ui.ai.antigravity_not_installed");
        var outcome = await AntigravityCli.RunAsync(new CodexCli.Request(systemPrompt, CliTranscript(history), CodexModel, null, CodexTimeLimit), agy, null);
        Usage.Add(null);
        LogCli("Antigravity", "chat", outcome);
        return outcome.Ok ? outcome.Answer : L.Get("chat.provider_error", "Antigravity", outcome.ExitCode, Snippet(outcome.Error));
    }
}
