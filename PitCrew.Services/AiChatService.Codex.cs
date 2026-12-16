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

    private Task<AiToolReply> ChatWithCodexAsync(string persona, string userMessage, IReadOnlyList<AiTool> tools,
        string system, string? context, bool guardNumbers, CancellationToken ct, bool remember)
    {
        if (CodexCli.Find(CodexPath) is not { } codex)
            return Task.FromResult(new AiToolReply(L.Get("ui.ai.codex_not_installed"), new List<AiToolCall>(), 0, true));
        return ChatWithCliAsync("Codex", (request, server) => CodexCli.RunAsync(request, codex, server, ct),
            persona, userMessage, tools, system, context, guardNumbers, ct, remember);
    }

    /// <summary>
    /// A conversation through a command-line provider (Codex, Antigravity): one run per question, PitCrew's MCP server for
    /// the tools, the number guard with one more run when an answer has numbers PitCrew never gave.
    /// </summary>
    private async Task<AiToolReply> ChatWithCliAsync(string label,
        Func<CodexCli.Request, (string, IReadOnlyList<string>)?, Task<CodexCli.Outcome>> run,
        string persona, string userMessage, IReadOnlyList<AiTool> tools,
        string system, string? context, bool guardNumbers, CancellationToken ct, bool remember)
    {
        var calls = new List<AiToolCall>();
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

        var first = await run(new CodexCli.Request(system, userMessage, CodexModel, launch, CodexTimeLimit), server);
        calls.AddRange(first.Calls);
        Usage.Add(null);   // no tokens counted here: the user's own subscription or login pays
        LogCli(label, persona, first);
        if (!first.Ok) return new(L.Get("chat.provider_error", label, first.ExitCode, Snippet(first.Error)), calls, 1, true);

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
                // A run keeps nothing: the second one gets the first answer and the check in its question
                var again = userMessage + "\n\nYOUR FIRST ANSWER:\n" + text + "\n\n" + string.Format(NumberCheck, string.Join(", ", unbacked));
                var second = await run(new CodexCli.Request(system, again, CodexModel, launch, CodexTimeLimit), server);
                calls.AddRange(second.Calls);
                Usage.Add(null);
                LogCli(label, persona, second);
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
                        return new(L.Get("chat.numbers_unbacked", label), calls, rounds, true) { Unbacked = unbacked };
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
        var outcome = await CodexCli.RunAsync(new CodexCli.Request(systemPrompt, CliTranscript(history), CodexModel, null, CodexTimeLimit), codex, null);
        Usage.Add(null);
        LogCli("Codex", "chat", outcome);
        return outcome.Ok ? outcome.Answer : L.Get("chat.provider_error", "Codex", outcome.ExitCode, Snippet(outcome.Error));
    }

    /// <summary>The conversation so far as one question, for a command-line run that keeps nothing.</summary>
    private static string CliTranscript(List<ChatMessage> history)
    {
        var prompt = new StringBuilder();
        foreach (var m in history.SkipLast(1))
            prompt.Append(m.Role == "assistant" ? "COACH: " : "DRIVER: ").AppendLine(m.Content);
        if (history.Count > 1) prompt.AppendLine();
        prompt.Append(history.LastOrDefault()?.Content ?? "");
        return prompt.ToString();
    }

    /// <summary>The model the user typed for Codex or Antigravity; empty means the CLI's own default.</summary>
    private string? CodexModel => string.IsNullOrWhiteSpace(_model) ? null : _model;

    private static void LogCli(string label, string persona, CodexCli.Outcome outcome) =>
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] {label}: {persona}: exit {outcome.ExitCode}, {outcome.Seconds:0.0} s, "
            + $"{outcome.Calls.Count} tool calls{(outcome.Ok ? "" : ", failed: " + Clip(outcome.Error, 160))}{Environment.NewLine}");
}
