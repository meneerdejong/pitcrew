using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services.Ai;

/// <summary>What an MCP client needs to start PitCrew's tool server (PitCrew.Mcp) for one conversation.</summary>
public sealed record McpLaunch(string DbPath, int SessionId, string Persona, string Lang);

/// <summary>A tool list that PitCrew's MCP server can serve as well (CoachTools.For): for the command-line providers.</summary>
public interface IMcpToolSource
{
    McpLaunch Launch { get; }
}

/// <summary>
/// The Codex CLI (OpenAI's coding agent) as an AI provider, so a ChatGPT subscription can pay for the coaches instead of
/// API tokens (Docs/PLAN-AI-COACHING.md part 7). The user installs Codex and logs in themselves (codex login); PitCrew
/// never reads, stores or passes on that login, it only asks whether there is one (codex login status).
///
/// Each conversation is one locked-down run: <c>codex exec</c> from an empty temporary folder, the user's own Codex
/// settings left out (--ignore-user-config), Codex's own tools off (shell, web search, images), a read-only sandbox that
/// never asks for approval, nothing kept afterwards (--ephemeral), the coach's prompt in place of Codex's coding
/// instructions (model_instructions_file), the question on stdin, and PitCrew's read-only coach tools as the only tools
/// (PitCrew.Mcp, started by Codex). The flags follow OpenAI's documentation of October 2026.
/// </summary>
public static class CodexCli
{
    /// <summary>How to start Codex: a native codex.exe, or node with the npm package's script (no shell in between).</summary>
    public sealed record Found(string File, IReadOnlyList<string> Prefix);

    public sealed record State(bool Installed, bool LoggedIn);

    public sealed record Request(string Instructions, string Prompt, string? Model, McpLaunch? Tools, TimeSpan TimeLimit);

    public sealed record Outcome(bool Ok, string Answer, string Error, int ExitCode, IReadOnlyList<AiToolCall> Calls, double Seconds);

    /// <summary>Codex on this PC, or null. <paramref name="overridePath"/>: a codex.exe or codex.js to use instead (tests).</summary>
    public static Found? Find(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            if (!File.Exists(overridePath)) return null;
            return overridePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                ? FindOnPath("node.exe") is { } node ? new Found(node, new[] { overridePath }) : null
                : new Found(overridePath, Array.Empty<string>());
        }
        var dirs = SearchDirs().ToList();
        foreach (var dir in dirs)
            if (File.Exists(Path.Combine(dir, "codex.exe"))) return new Found(Path.Combine(dir, "codex.exe"), Array.Empty<string>());
        // An npm install puts a codex.cmd shim on the PATH; run its script with node directly, so arguments with spaces
        // and quotes reach Codex as they are (cmd.exe would reparse them)
        foreach (var dir in dirs)
        {
            if (!File.Exists(Path.Combine(dir, "codex.cmd"))) continue;
            var script = Path.Combine(dir, "node_modules", "@openai", "codex", "bin", "codex.js");
            var node = File.Exists(Path.Combine(dir, "node.exe")) ? Path.Combine(dir, "node.exe") : FindOnPath("node.exe");
            if (File.Exists(script) && node != null) return new Found(node, new[] { script });
        }
        return null;
    }

    private static IEnumerable<string> SearchDirs()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (dir.Trim().Length > 0) yield return dir.Trim().Trim('"');
        // npm's global folder, also when it isn't on the PATH of a process started from the Start menu
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
    }

    private static string? FindOnPath(string file) =>
        SearchDirs().Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists);

    /// <summary>Installed, and logged in (<c>codex login status</c> exits with 0 then). Never reads the login itself.</summary>
    public static async Task<State> StatusAsync(string? overridePath = null, CancellationToken ct = default)
    {
        if (Find(overridePath) is not { } codex) return new State(false, false);
        try
        {
            var (exit, _, _) = await RunProcessAsync(codex, new[] { "login", "status" }, "", null, TimeSpan.FromSeconds(15), ct);
            return new State(true, exit == 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new State(true, false);
        }
    }

    /// <summary>How PitCrew's tool server starts: PitCrew.Mcp.exe next to the app, else its dll with this app's .NET.</summary>
    public static (string Command, IReadOnlyList<string> Args)? McpServer(string? overrideExe = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideExe))
            return File.Exists(overrideExe) ? (overrideExe, Array.Empty<string>()) : null;
        var exe = Path.Combine(AppContext.BaseDirectory, "PitCrew.Mcp.exe");
        if (File.Exists(exe)) return (exe, Array.Empty<string>());
        // The installer takes the app's dlls and json files: the server's dll and runtime config are among them
        var dll = Path.Combine(AppContext.BaseDirectory, "PitCrew.Mcp.dll");
        if (!File.Exists(dll)) return null;
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
        return (File.Exists(dotnet) ? dotnet : "dotnet", new[] { dll });
    }

    /// <summary>The arguments of one run (without the Codex program itself). Public for the tests.</summary>
    public static List<string> ExecArguments(Request request, string workDir, string answerFile, string instructionsFile,
        string logFile, (string Command, IReadOnlyList<string> Args)? server)
    {
        var a = new List<string>
        {
            "exec", "--ephemeral", "--skip-git-repo-check", "--ignore-user-config", "--sandbox", "read-only",
            "-C", workDir, "-o", answerFile,
            "-c", "approval_policy=\"never\"",
            "-c", "features.shell_tool=false",
            "-c", "web_search=\"disabled\"",
            "-c", "tools.view_image=false",
            "-c", $"model_instructions_file={Toml(instructionsFile)}",
        };
        if (request.Model is { Length: > 0 } model)
        {
            a.Add("-m");
            a.Add(model);
        }
        if (server is { } s && request.Tools is { } tools)
        {
            var serverArgs = s.Args.Concat(new[]
            {
                "--db", tools.DbPath, "--session", tools.SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--persona", tools.Persona, "--lang", tools.Lang, "--log", logFile,
            });
            a.AddRange(new[]
            {
                "-c", $"mcp_servers.pitcrew.command={Toml(s.Command)}",
                "-c", $"mcp_servers.pitcrew.args=[{string.Join(",", serverArgs.Select(Toml))}]",
                "-c", "mcp_servers.pitcrew.required=true",
                "-c", "mcp_servers.pitcrew.startup_timeout_sec=30",
                "-c", "mcp_servers.pitcrew.tool_timeout_sec=30",
                // The tools only read: no approval to wait for in a run nobody can answer
                "-c", "mcp_servers.pitcrew.default_tools_approval_mode=\"approve\"",
            });
        }
        a.Add("-");   // the question comes on stdin
        return a;
    }

    /// <summary>A TOML string for a -c value: a literal string ('...', no escapes: Windows paths as they are) when it can be.</summary>
    public static string Toml(string value)
    {
        if (!value.Contains('\'') && !value.Any(char.IsControl)) return $"'{value}'";
        var sb = new StringBuilder("\"");
        foreach (char c in value)
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        return sb.Append('"').ToString();
    }

    /// <summary>One conversation: the run, its answer, and the tool calls the server logged.</summary>
    public static async Task<Outcome> RunAsync(Request request, Found codex, (string Command, IReadOnlyList<string> Args)? server,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var dir = Path.Combine(Path.GetTempPath(), "pitcrew-codex", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(dir, "work");   // the workspace Codex sees: empty
        Directory.CreateDirectory(work);
        var answerFile = Path.Combine(dir, "answer.txt");
        var instructionsFile = Path.Combine(dir, "instructions.md");
        var logFile = Path.Combine(dir, "calls.jsonl");
        var watch = Stopwatch.StartNew();
        try
        {
            File.WriteAllText(instructionsFile, request.Instructions, new UTF8Encoding(false));
            var args = ExecArguments(request, work, answerFile, instructionsFile, logFile, server);
            var (exit, stdout, stderr) = await RunProcessAsync(codex, args, request.Prompt, work, request.TimeLimit, ct);
            var calls = ReadCalls(logFile);
            if (exit == int.MinValue)
                return new Outcome(false, "", $"no answer within {request.TimeLimit.TotalSeconds:0} s", -1, calls, watch.Elapsed.TotalSeconds);
            var answer = (File.Exists(answerFile) ? File.ReadAllText(answerFile) : stdout).Trim();
            bool ok = exit == 0 && answer.Length > 0;
            return new Outcome(ok, answer, ok ? "" : LastLines(stderr.Length > 0 ? stderr : stdout, 3), exit, calls, watch.Elapsed.TotalSeconds);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The server's call log: one JSON line per tool call.</summary>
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
    private static async Task<(int Exit, string Stdout, string Stderr)> RunProcessAsync(Found program, IEnumerable<string> args,
        string stdin, string? workDir, TimeSpan timeLimit, CancellationToken ct)
    {
        var start = new ProcessStartInfo(program.File)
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
        foreach (var a in program.Prefix.Concat(args)) start.ArgumentList.Add(a);

        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {program.File}");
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
