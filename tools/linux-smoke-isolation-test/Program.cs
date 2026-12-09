using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using PitCrewSharp.LinuxApp;

if (args is ["--child", var childScenario, var childDataRoot, var childReport])
{
    var startup = childScenario switch
    {
        "normal" => new[] { "--data-root", childDataRoot },
        "conflict" => new[] { "--smoke-test", childReport, "--data-root", childDataRoot },
        "reverse-conflict" => new[] { "--data-root", childDataRoot, "--smoke-test", childReport },
        "missing" => new[] { "--smoke-test" },
        "duplicate" => new[] { "--smoke-test", childReport, "--smoke-test", childReport },
        "smoke" => new[] { "--smoke-test", childReport },
        _ => throw new ArgumentException("Unknown scenario")
    };
    var okay = SmokeIsolation.Prepare(startup, out var root, out var error);
    Console.WriteLine(JsonSerializer.Serialize(new { okay, root, error,
        home = Environment.GetEnvironmentVariable("HOME"), data = Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
        config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"), cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME"),
        state = Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
        logs = Environment.GetEnvironmentVariable("PITCREW_LOG_DIR"), runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") }));
    return;
}

int passed = 0;
void Check(bool okay, string description)
{
    if (!okay) throw new Exception("FAIL " + description);
    Console.WriteLine("PASS " + description); passed++;
}
var fixture = Directory.CreateTempSubdirectory("pitcrew-smoke-isolation-test-").FullName;
try
{
    var home = Path.Combine(fixture, "existing-home"); var profile = Path.Combine(home, "real-looking-profile");
    var runtime = Path.Combine(fixture, "runtime-sentinel"); var report = Path.Combine(fixture, "existing-report-directory");
    Directory.CreateDirectory(profile); Directory.CreateDirectory(runtime); Directory.CreateDirectory(report);
    var credentials = Path.Combine(profile, "credentials.json"); var pointer = Path.Combine(profile, "active-profile.json");
    File.WriteAllText(credentials, "synthetic credentials sentinel"); File.WriteAllText(pointer, "synthetic profile sentinel");
    var oldData = Path.Combine(home, "data"); var oldConfig = Path.Combine(home, "config");
    var oldCache = Path.Combine(home, "cache"); var oldState = Path.Combine(home, "state"); var oldLogs = Path.Combine(home, "logs");
    Directory.CreateDirectory(oldState);
    var oldStateSentinel = Path.Combine(oldState, "update-state.json");
    File.WriteAllText(oldStateSentinel, "synthetic state sentinel");
    async Task<JsonElement> Child(string scenario, bool stateUnset = false)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { Assembly.GetExecutingAssembly().Location, "--child", scenario, profile, report }) info.ArgumentList.Add(arg);
        info.Environment["HOME"] = home; info.Environment["XDG_DATA_HOME"] = oldData;
        info.Environment["XDG_CONFIG_HOME"] = oldConfig; info.Environment["XDG_CACHE_HOME"] = oldCache;
        if (stateUnset) info.Environment.Remove("XDG_STATE_HOME"); else info.Environment["XDG_STATE_HOME"] = oldState;
        info.Environment["PITCREW_LOG_DIR"] = oldLogs; info.Environment["XDG_RUNTIME_DIR"] = runtime;
        info.Environment["TMPDIR"] = fixture;
        using var process = Process.Start(info) ?? throw new IOException("Cannot start fixture child");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (process.ExitCode != 0) throw new IOException("Fixture child failed: " + await stderr);
        return JsonSerializer.Deserialize<JsonElement>(await stdout);
    }
    bool Unchanged(JsonElement result) => result.GetProperty("home").GetString() == home &&
        result.GetProperty("data").GetString() == oldData && result.GetProperty("config").GetString() == oldConfig &&
        result.GetProperty("cache").GetString() == oldCache && result.GetProperty("state").GetString() == oldState &&
        result.GetProperty("logs").GetString() == oldLogs &&
        result.GetProperty("runtime").GetString() == runtime;
    bool Sentinels() => File.ReadAllText(credentials) == "synthetic credentials sentinel" &&
        File.ReadAllText(pointer) == "synthetic profile sentinel" && File.ReadAllText(oldStateSentinel) == "synthetic state sentinel";
    var normal = await Child("normal");
    Check(normal.GetProperty("okay").GetBoolean() && normal.GetProperty("root").ValueKind == JsonValueKind.Null && Unchanged(normal),
        "normal startup does not replace the user's home or data environment");
    var normalUnset = await Child("normal", stateUnset: true);
    Check(normalUnset.GetProperty("okay").GetBoolean() && normalUnset.GetProperty("state").ValueKind == JsonValueKind.Null && Sentinels(),
        "normal startup leaves an unset XDG_STATE_HOME unset");
    foreach (var scenario in new[] { "conflict", "reverse-conflict", "missing", "duplicate" })
    {
        var before = Directory.EnumerateFileSystemEntries(fixture).Order().ToArray();
        var refused = await Child(scenario);
        Check(!refused.GetProperty("okay").GetBoolean() && refused.GetProperty("root").ValueKind == JsonValueKind.Null &&
              Unchanged(refused) && Sentinels() && before.SequenceEqual(Directory.EnumerateFileSystemEntries(fixture).Order()),
              scenario + " is refused before changes to app data, environment or temporary directories");
    }
    var smoke = await Child("smoke"); var smokeRoot = smoke.GetProperty("root").GetString()!;
    bool Below(string child) => Path.GetFullPath(child).StartsWith(Path.GetFullPath(smokeRoot) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    Check(smoke.GetProperty("okay").GetBoolean() && Directory.Exists(smokeRoot) && Below(smoke.GetProperty("home").GetString()!) &&
          Below(smoke.GetProperty("data").GetString()!) && Below(smoke.GetProperty("config").GetString()!) &&
          Below(smoke.GetProperty("cache").GetString()!) && Below(smoke.GetProperty("state").GetString()!) &&
          Below(smoke.GetProperty("logs").GetString()!),
          "smoke reserves a new private home, XDG paths and log directory");
    Check(!OperatingSystem.IsLinux() || File.GetUnixFileMode(smokeRoot) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
        "smoke root is owner-only on Linux");
    var statePath = smoke.GetProperty("state").GetString()!;
    Check(statePath != oldState && Directory.Exists(statePath) &&
          (!OperatingSystem.IsLinux() || File.GetUnixFileMode(statePath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) && Sentinels(),
          "smoke state root is private and the previous state sentinel is untouched");
    var smokeUnset = await Child("smoke", stateUnset: true);
    var secondRoot = smokeUnset.GetProperty("root").GetString()!;
    var secondState = smokeUnset.GetProperty("state").GetString()!;
    Check(smokeUnset.GetProperty("okay").GetBoolean() && secondRoot != smokeRoot &&
          Path.GetFullPath(secondState).StartsWith(Path.GetFullPath(secondRoot) + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
          Directory.Exists(secondState) && Sentinels(), "smoke with no prior state variable still creates a separate state root");
    Check(smoke.GetProperty("runtime").GetString() == runtime, "the active XDG runtime is preserved");
    Check(Sentinels() && Directory.Exists(report), "existing credentials, profile pointer and report directory are untouched");
    var newReport = Path.Combine(fixture, "new-report.json");
    await SmokeIsolation.WriteNewTextAsync(newReport, "synthetic report");
    Check(File.ReadAllText(newReport) == "synthetic report", "a new explicit report can be created");
    async Task<bool> Refused(string path)
    {
        try { await SmokeIsolation.WriteNewTextAsync(path, "must not overwrite"); return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
    Check(await Refused(credentials) && Sentinels(), "an existing report file is never overwritten");
    Check(await Refused(report) && Directory.Exists(report), "an existing directory is rejected as report file");
    if (OperatingSystem.IsLinux())
    {
        var link = Path.Combine(fixture, "report-link"); var missing = Path.Combine(fixture, "missing-target");
        File.CreateSymbolicLink(link, credentials);
        Check(await Refused(link) && Sentinels(), "a report symlink cannot overwrite an existing target");
        var broken = Path.Combine(fixture, "broken-report-link"); File.CreateSymbolicLink(broken, missing);
        Check(await Refused(broken) && !File.Exists(missing), "a dangling report symlink cannot create its target");
    }
}
finally { Directory.Delete(fixture, true); }
Console.WriteLine($"{passed} passed; isolated child processes and synthetic sentinels only.");
