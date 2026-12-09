using System.Text;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The Codex CLI as a provider (Ai/CodexCli): the user's own ChatGPT login in Codex pays, no API key. Every question is
/// one Codex run; the coach's tools come from PitCrew's MCP server (PitCrew.Mcp), which logs each call, so the number
/// guard and Jack's plan work as with the API providers. Too slow for anything said while driving (a new process per
/// question): for the chat, the Analyse button and the reports after a session.
/// </summary>
public partial class AiChatService
{
    /// <summary>A codex.exe or codex.js to use instead of the installed one (tests); null: find it.</summary>
    public string? CodexPath { get; set; }

    /// <summary>PitCrew.Mcp.exe to use instead of the one next to the app (tests); null: next to the app.</summary>
    public string? McpServerPath { get; set; }

    /// <summary>A Codex run that takes longer is stopped: it looks things up and thinks, but a debrief shouldn't hang.</summary>
    public TimeSpan CodexTimeLimit { get; set; } = TimeSpan.FromMinutes(3);

    private async Task<AiToolReply> ChatWithCodexAsync(string persona, string userMessage, IReadOnlyList<AiTool> tools,
        string system, string? context, bool guardNumbers, CancellationToken ct, bool remember)
    {
        var calls = new List<AiToolCall>();
        if (CodexCli.Find(CodexPath) is not { } codex) return new(L.Get("ui.ai.codex_not_installed"), calls, 0, true);
        McpLaunch? launch;
        (string, IReadOnlyList<string>)? server = null;
        try
        {
            launch = tools.Count > 0 ? (tools as IMcpToolSource)?.Launch : null;
            if (launch != null && (server = CodexCli.McpServer(McpServerPath)) == null)
                return new(L.Get("chat.ai_error", "PitCrew.Mcp is missing next to PitCrew"), calls, 0, true);
        }
        catch (InvalidOperationException ex)   // no session to talk about yet
        {
            return new(L.Get("chat.ai_error", ex.Message), calls, 0, true);
        }

        var first = await CodexCli.RunAsync(new CodexCli.Request(system, userMessage, CodexModel, launch, CodexTimeLimit), codex, server, ct);
        calls.AddRange(first.Calls);
        Usage.Add(null);   // Codex reports no tokens: the user's subscription pays
        LogCodex(persona, first);
        if (!first.Ok) return new(L.Get("chat.provider_error", "Codex", first.ExitCode, Snippet(first.Error)), calls, 1, true);

        string text = first.Answer;
        int rounds = 1;
        IReadOnlyList<string> unbacked = Array.Empty<string>();
        if (guardNumbers)
        {
            // What PitCrew gave: the question with its data, the context, every tool result. Never the first answer itself.
            NumberGuard Guard() => new(new[] { userMessage, context ?? "" }.Concat(calls.Select(c => c.Result)));
            unbacked = Guard().Unbacked(text);
            if (unbacked.Count > 0)
            {
                LogGuard(persona, $"not in PitCrew's data: {string.Join(", ", unbacked)}; asked once more");
                // A Codex run keeps nothing: the second one gets the first answer and the check in its question
                var again = userMessage + "\n\nYOUR FIRST ANSWER:\n" + text + "\n\n" + string.Format(NumberCheck, string.Join(", ", unbacked));
                var second = await CodexCli.RunAsync(new CodexCli.Request(system, again, CodexModel, launch, CodexTimeLimit), codex, server, ct);
                calls.AddRange(second.Calls);
                Usage.Add(null);
                LogCodex(persona, second);
                rounds = 2;
                if (second.Ok) text = second.Answer;
                var guard = Guard();
                unbacked = guard.Unbacked(text);
                if (unbacked.Count > 0)
                {
                    text = guard.KeepBacked(text);
                    LogGuard(persona, $"still not in PitCrew's data: {string.Join(", ", unbacked)}; "
                        + (text.Length > 0 ? "those sentences left out" : "nothing left, not shown"));
                    if (text.Length == 0)
                        return new(L.Get("chat.numbers_unbacked", "Codex"), calls, rounds, true) { Unbacked = unbacked };
                }
                else LogGuard(persona, "the second answer is backed");
            }
        }

        if (remember)
        {
            var history = _conversations[persona];
            history.Add(new ChatMessage("user", userMessage));
            history.Add(new ChatMessage("assistant", text));
            if (history.Count > 20) history.RemoveRange(0, history.Count - 20);
        }
        return new(text, calls, rounds, false) { Unbacked = unbacked };
    }

    /// <summary>The plain chat (no tools) through Codex: the conversation so far goes in the question, a run keeps nothing.</summary>
    private async Task<string> CallCodexAsync(string systemPrompt, List<ChatMessage> history)
    {
        if (CodexCli.Find(CodexPath) is not { } codex) return L.Get("ui.ai.codex_not_installed");
        var prompt = new StringBuilder();
        foreach (var m in history.SkipLast(1))
            prompt.Append(m.Role == "assistant" ? "COACH: " : "DRIVER: ").AppendLine(m.Content);
        if (history.Count > 1) prompt.AppendLine();
        prompt.Append(history.LastOrDefault()?.Content ?? "");
        var outcome = await CodexCli.RunAsync(new CodexCli.Request(systemPrompt, prompt.ToString(), CodexModel, null, CodexTimeLimit), codex, null);
        Usage.Add(null);
        LogCodex("chat", outcome);
        return outcome.Ok ? outcome.Answer : L.Get("chat.provider_error", "Codex", outcome.ExitCode, Snippet(outcome.Error));
    }

    /// <summary>The model the user typed for Codex; empty means Codex's own default.</summary>
    private string? CodexModel => string.IsNullOrWhiteSpace(_model) ? null : _model;

    private static void LogCodex(string persona, CodexCli.Outcome outcome) =>
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Codex: {persona}: exit {outcome.ExitCode}, {outcome.Seconds:0.0} s, "
            + $"{outcome.Calls.Count} tool calls{(outcome.Ok ? "" : ", failed: " + Clip(outcome.Error, 160))}{Environment.NewLine}");
}
