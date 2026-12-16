using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// The Antigravity CLI (agy, Google's coding agent) as an AI provider, so the user's own Google login pays for the coaches
/// instead of a Gemini API key; the counterpart of <see cref="CodexCli"/> (owner, 13 December 2026). The user installs agy
/// and signs in themselves; PitCrew never reads, stores or passes on that login.
///
/// agy has no switch to leave the user's own settings out or to add an MCP server for one run, so a run is locked down
/// with what it does have, each part tried on Station with agy 1.5.30 before this was written:
/// - an empty temporary folder as the workspace, with the coach's prompt as its AGENTS.md (agy reads that as its rules)
///   and PitCrew's read-only coach tools as the folder's own MCP server (.agents/mcp_config.json);
/// - <c>--settings</c> (this run only, never saved): every shell command, file read and write and web use denied, only
///   the pitcrew tools allowed. A denied tool is refused before it runs ("Matches user-configured deny rule");
/// - the question on stdin as stream-json (a long debrief question does not fit on a command line), the answer from the
///   result event;
/// - the conversation agy saves anyway is deleted after the run (<c>agy conversations clean --yes id</c>).
/// What cannot be shut out: the user's own global agy rules (~/.gemini/GEMINI.md and the like) still apply.
/// </summary>
public static class AntigravityCli
{
    /// <summary>agy on the PATH, else the installer's place (%LOCALAPPDATA%\agy\bin on Windows, also when it is not on the
    /// PATH of the app's process; ~/.local/bin on Linux).</summary>
    public static string? Find(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath)) return File.Exists(overridePath) ? overridePath : null;
        string exe = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        var places = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
        };
        places.InsertRange(0, (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => d.Trim().Trim('"')).Where(d => d.Length > 0));
        return places.Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);
    }

    /// <summary>The coach's instructions go in AGENTS.md up to this size (agy reads 24,000 bytes of a rules file); a longer
    /// prompt goes in front of the question instead.</summary>
    public const int RulesFileLimit = 20_000;

    /// <summary>Every built-in tool denied, only PitCrew's coach tools allowed: the settings for one run.</summary>
    public static string LockedSettings() => new JsonObject
    {
        ["permissions"] = new JsonObject
        {
            ["deny"] = new JsonArray("command(*)", "write_file(*)", "read_file(*)", "read_url(*)", "execute_url(*)", "download_url(*)"),
            ["allow"] = new JsonArray("mcp(pitcrew/*)"),
        },
        ["toolPermission"] = "request-review",
    }.ToJsonString();

    /// <summary>The arguments of one run (without agy itself). Public for the tests.</summary>
    public static List<string> RunArguments(CodexCli.Request request)
    {
        var a = new List<string>
        {
            "--input-format", "stream-json", "--output-format", "stream-json",
            "--settings", LockedSettings(),
            "--disable-slash-commands",
            "--print-timeout", $"{Math.Max(1, (int)request.TimeLimit.TotalSeconds)}s",
        };
        if (request.Model is { Length: > 0 } model)
        {
            a.Add("--model");
            a.Add(model);
        }
        return a;
    }

    /// <summary>The workspace's MCP file: PitCrew's tool server for this conversation.</summary>
    public static string McpConfig((string Command, IReadOnlyList<string> Args) server, McpLaunch tools, string logFile)
    {
        var args = new JsonArray();
        foreach (var a in server.Args.Concat(new[]
                 {
                     "--db", tools.DbPath, "--session", tools.SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "--persona", tools.Persona, "--lang", tools.Lang, "--log", logFile,
                 }))
            args.Add(a);
        return new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["pitcrew"] = new JsonObject { ["command"] = server.Command, ["args"] = args, ["timeoutSeconds"] = 30 },
            },
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The question as agy's stream-json input: one user message on one line.</summary>
    public static string InputLine(string message) =>
        new JsonObject { ["event"] = "user", ["message"] = new JsonObject { ["content"] = message } }.ToJsonString() + "\n";

    /// <summary>The result event of a stream-json run: (status, answer, error, conversation id); null without one.</summary>
    public static (string Status, string Answer, string Error, string ConversationId)? ReadResult(string stdout)
    {
        string conversation = "";
        foreach (var line in stdout.Replace("\r\n", "\n").Split('\n'))
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                if (e.TryGetProperty("conversation_id", out var top) && top.GetString() is { Length: > 0 } c) conversation = c;
                if (!e.TryGetProperty("event", out var ev) || ev.GetString() != "result" || !e.TryGetProperty("result", out var r)) continue;
                string Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var id = Text("conversation_id");
                return (Text("status"), Text("response").Trim(), Text("error"), id.Length > 0 ? id : conversation);
            }
            catch (JsonException) { }
        }
        return null;
    }

    /// <summary>The models agy offers this account (<c>agy models</c>: a slug and a label per line); empty when it can't say.</summary>
    public static async Task<IReadOnlyList<string>> ModelsAsync(string? overridePath = null, CancellationToken ct = default)
    {
        if (Find(overridePath) is not { } agy) return Array.Empty<string>();
        try
        {
            var (exit, stdout, _) = await RunProcessAsync(agy, new[] { "models" }, "", null, TimeSpan.FromSeconds(20), ct);
            return exit == 0 ? ParseModels(stdout) : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>The slugs of <c>agy models</c>: the first column of each line that has a label after a tab.</summary>
    public static IReadOnlyList<string> ParseModels(string text) =>
        text.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Split('\t'))
            .Where(c => c.Length >= 2 && c[0].Trim().Length > 0 && !c[0].Contains(' '))
            .Select(c => c[0].Trim()).Distinct().ToList();

    /// <summary>Installed, and signed in: <c>agy usage --json</c> shows the account's quota without starting a session.</summary>
    public static async Task<CodexCli.State> StatusAsync(string? overridePath = null, CancellationToken ct = default)
    {
        if (Find(overridePath) is not { } agy) return new CodexCli.State(false, false);
        try
        {
            var (exit, stdout, _) = await RunProcessAsync(agy, new[] { "usage", "--json" }, "", null, TimeSpan.FromSeconds(20), ct);
            bool ok = exit == 0 && stdout.Contains("\"SUCCESS\"", StringComparison.Ordinal);
            return new CodexCli.State(true, ok);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new CodexCli.State(true, false);
        }
    }

    /// <summary>One conversation: the run, its answer, and the tool calls the server logged; then agy's copy is deleted.</summary>
    public static async Task<CodexCli.Outcome> RunAsync(CodexCli.Request request, string agy,
        (string Command, IReadOnlyList<string> Args)? server, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var dir = Path.Combine(Path.GetTempPath(), "pitcrew-agy", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(dir, "work");   // the workspace agy sees: the rules file and the tool server, nothing else
        Directory.CreateDirectory(work);
        var logFile = Path.Combine(dir, "calls.jsonl");
        var watch = Stopwatch.StartNew();
        string conversation = "";
        try
        {
            string message = request.Prompt;
            if (Encoding.UTF8.GetByteCount(request.Instructions) <= RulesFileLimit)
                File.WriteAllText(Path.Combine(work, "AGENTS.md"), request.Instructions, new UTF8Encoding(false));
            else
                message = "INSTRUCTIONS:\n" + request.Instructions + "\n\nQUESTION:\n" + request.Prompt;
            if (server is { } s && request.Tools is { } tools)
            {
                Directory.CreateDirectory(Path.Combine(work, ".agents"));
                File.WriteAllText(Path.Combine(work, ".agents", "mcp_config.json"), McpConfig(s, tools, logFile), new UTF8Encoding(false));
            }

            // A little longer than agy's own limit, so agy reports its own timeout first
            var (exit, stdout, stderr) = await RunProcessAsync(agy, RunArguments(request), InputLine(message), work,
                request.TimeLimit + TimeSpan.FromSeconds(15), ct);
            var calls = ReadCalls(logFile);
            if (exit == int.MinValue)
                return new CodexCli.Outcome(false, "", $"no answer within {request.TimeLimit.TotalSeconds:0} s", -1, calls, watch.Elapsed.TotalSeconds);
            var result = ReadResult(stdout);
            conversation = result?.ConversationId ?? "";
            bool ok = exit == 0 && result is { Status: "SUCCESS", Answer.Length: > 0 };
            string error = ok ? "" : result is { } r && (r.Error.Length > 0 || r.Status.Length > 0)
                ? $"{r.Status} {r.Error}".Trim() : LastLines(stderr.Length > 0 ? stderr : stdout, 3);
            return new CodexCli.Outcome(ok, ok ? result!.Value.Answer : "", error, exit, calls, watch.Elapsed.TotalSeconds);
        }
        finally
        {
            if (conversation.Length > 0)
            {
                try { await RunProcessAsync(agy, new[] { "conversations", "clean", "--yes", conversation }, "", null, TimeSpan.FromSeconds(20), CancellationToken.None); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { }
            }
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The server's call log: one JSON line per tool call (as for Codex).</summary>
    private static List<AiToolCall> ReadCalls(string logFile)
    {
        var calls = new List<AiToolCall>();
        if (!File.Exists(logFile)) return calls;
        foreach (var line in File.ReadAllLines(logFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                calls.Add(new AiToolCall(e.GetProperty("name").GetString() ?? "", e.GetProperty("arguments").GetString() ?? "{}",
                    e.GetProperty("result").GetString() ?? "", e.GetProperty("ms").GetInt64(), e.GetProperty("failed").GetBoolean()));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
        return calls;
    }

    private static string LastLines(string text, int count) =>
        string.Join(" | ", text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(count)).Trim();

    /// <returns>The exit code, or int.MinValue when it ran out of time (then it was stopped, with all it started).</returns>
    private static async Task<(int Exit, string Stdout, string Stderr)> RunProcessAsync(string program, IEnumerable<string> args,
        string stdin, string? workDir, TimeSpan timeLimit, CancellationToken ct)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workDir != null) start.WorkingDirectory = workDir;
        foreach (var a in args) start.ArgumentList.Add(a);

        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {program}");
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeLimit);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            return (int.MinValue, await stdout, await stderr);
        }
        return (process.ExitCode, await stdout, await stderr);
    }
}
