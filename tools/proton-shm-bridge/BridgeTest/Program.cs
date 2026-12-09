using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.SharedMemory;

if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine("Requires Linux, Wine64 and an isolated prefix; no game is launched."); return 2; }
string? Arg(string name) { int index = Array.IndexOf(args, name); return index >= 0 && index + 1 < args.Length ? args[index + 1] : null; }
string evidence = Path.GetFullPath(Arg("--evidence") ?? "/artifacts/bridge");
string binary = Path.GetFullPath(Arg("--bin") ?? "tools/proton-shm-bridge/bin");
string wine = Arg("--wine") ?? "/usr/lib/wine/wine64";
Directory.CreateDirectory(evidence);
string control = Path.Combine(evidence, "control"); Directory.CreateDirectory(control);
var controlDirectories = new List<string> { control };
string identity = Guid.NewGuid().ToString("N");
string compat = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PitCrew bridge test " + identity);
string prefix = Path.Combine(compat, "pfx"); Directory.CreateDirectory(prefix);
File.SetUnixFileMode(compat, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
string owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
string publicPath = SharedMemoryMap.LinuxPath("$pcars2$");
string rrPath = SharedMemoryMap.LinuxPath("$R3E");
var results = new List<object>();
var logs = new ConcurrentQueue<string>();
var children = new List<Process>();
int passed = 0, failed = 0;
void Check(string name, bool okay, string? detail = null)
{
    Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}" + (detail == null ? "" : ": " + detail));
    results.Add(new { name, passed = okay, detail }); if (okay) passed++; else failed++;
}
async Task<bool> Until(Func<bool> condition, int milliseconds = 5000)
{
    var timer = Stopwatch.StartNew();
    while (timer.ElapsedMilliseconds < milliseconds)
    {
        if (condition()) return true;
        await Task.Delay(15);
    }
    return condition();
}
string Windows(string path) => "Z:" + Path.GetFullPath(path).Replace('/', '\\');
void Mark(string name) => File.WriteAllText(Path.Combine(control, name), "test");
Process Start(string executable, IEnumerable<string> arguments, string label, string? selectedPrefix = null)
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string argument in arguments) start.ArgumentList.Add(argument);
    start.Environment["WINEPREFIX"] = selectedPrefix ?? prefix;
    start.Environment["WINEARCH"] = "win64";
    start.Environment["WINEDEBUG"] = "-all";
    start.Environment["WINEDLLOVERRIDES"] = "mscoree,mshtml=";
    var process = Process.Start(start) ?? throw new IOException("Cannot start " + label);
    process.OutputDataReceived += (_, e) => { if (e.Data != null) logs.Enqueue(label + ": " + e.Data); };
    process.ErrorDataReceived += (_, e) => { if (e.Data != null) logs.Enqueue(label + " stderr: " + e.Data); };
    process.BeginOutputReadLine(); process.BeginErrorReadLine(); children.Add(process);
    return process;
}
Process Bridge(string stop, string label, string? selectedPrefix = null, string? selectedControl = null, string group = "all") => Start(wine, new[] { Path.Combine(binary, "pitcrew-proton-bridge.exe"), "--group", group, "--owner", owner,
    "--interval-ms", "100", "--stop-file", Windows(Path.Combine(selectedControl ?? control, stop)) }, label, selectedPrefix);
async Task<bool> Exit(Process process, int milliseconds = 5000)
{
    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(milliseconds)); return true; }
    catch (TimeoutException) { return false; }
}
byte[] foreign = Encoding.ASCII.GetBytes("Unowned bridge fixture: preserve me");
bool foreignWritten = false;
Process? syntheticProcess = null;
try
{
    if (File.Exists(publicPath) || File.Exists(rrPath)) throw new IOException("An existing bridge file is not owned by this test; refusing to replace it.");
    string processAlias = Path.Combine(compat, "AMS2AVX.exe");
    // Some distributions ship sleep as a multicall executable that refuses a renamed argv[0].
    File.Copy("/bin/sh", processAlias);
    File.SetUnixFileMode(processAlias, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    syntheticProcess = Start(processAlias, new[] { "-c", "sleep 120; :" }, "synthetic-process-only");
    Check("a controlled sleep alias keeps the game-process fallback alive without launching a game", await Until(() => ProcessCheck.AnyRunning(new[] { "AMS2AVX" })));
    Check("a static Win64 bridge executable and Windows fixture are present", File.Exists(Path.Combine(binary, "pitcrew-proton-bridge.exe")) && File.Exists(Path.Combine(binary, "bridge-fixture.exe")));
    var fixture = Start(wine, new[] { Path.Combine(binary, "bridge-fixture.exe"), Windows(control) }, "fixture");
    Check("real Wine creates the Windows named mapping in the private prefix", await Until(() => File.Exists(Path.Combine(control, "ready")), 45000));
    if (!File.Exists(Path.Combine(control, "ready"))) throw new IOException("Wine fixture did not initialize.");
    var bridge = Bridge("stop-first", "bridge-first");
    Check("the Win32 helper atomically publishes a real named mapping to Linux", await Until(() => File.Exists(publicPath)));
    bool ReadRaceRoom(uint value)
    {
        try { using var map = SharedMemoryMap.OpenRead("$R3E"); using var view = map.CreateViewAccessor(); return view.ReadUInt32(0) == value; }
        catch (IOException) { return false; }
    }
    Check("the all group publishes RaceRoom's real Win32 mapping", await Until(() => ReadRaceRoom(36)));
    using var reader = new AMS2SharedMemoryReader();
    bool ReadSpeed(float speed)
    {
        if (!reader.IsConnected && !reader.TryConnect()) return false;
        return reader.ReadTelemetry() is { } frame && Math.Abs(frame.Speed - speed) < .01f;
    }
    Check("the production Linux AMS2 reader decodes 30m/s from Windows memory", await Until(() => ReadSpeed(30)));
    await Task.Delay(350);
    Check("an existing busy LMU SDK lock prevents publishing an incomplete update", !File.Exists(SharedMemoryMap.LinuxPath("LMU_Data")));
    Mark("check-waiters");
    Check("bounded LMU timeouts restore the shared waiter count to zero", await Until(() => File.Exists(Path.Combine(control, "waiters-clean"))));
    Mark("release-lmu");
    Check("the real Windows LMU event releases a coherent locked snapshot to Linux", await Until(() =>
    {
        try { using var map = SharedMemoryMap.OpenRead("LMU_Data"); using var view = map.CreateViewAccessor(); return view.ReadUInt32(0) == 84; }
        catch (IOException) { return false; }
    }));
    Check("LMU release occurs while the helper is in the SDK event/waiter path", await Until(() => File.Exists(Path.Combine(control, "lmu-released-with-waiter"))));
    Mark("update");
    Check("Windows live writes reach the same Linux reader as 45m/s", await Until(() => ReadSpeed(45)));
    Check("RaceRoom mapping changes reach the Linux bridge", await Until(() => ReadRaceRoom(45)));
    Mark("close");
    Check("producer close is observed although the helper previously opened its mapping", await Until(() => File.Exists(Path.Combine(control, "closed")) && !File.Exists(publicPath)));
    Check("a vanished producer cleanly disconnects the Linux reader", reader.ReadTelemetry() == null && !reader.IsConnected);
    Mark("reopen");
    Check("a recreated Windows mapping reconnects with fresh 60m/s telemetry", await Until(() => ReadSpeed(60)));
    bool truncated = false;
    for (int attempt = 0; attempt < 20 && !truncated; attempt++)
    {
        try { using var file = new FileStream(publicPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); file.SetLength(4); }
        catch (FileNotFoundException) { }
        truncated = reader.ReadTelemetry() == null && !reader.IsConnected;
    }
    Check("a deliberately truncated public snapshot cannot crash its reader", truncated);
    Check("the running helper repairs a truncated snapshot and the reader reconnects", await Until(() => ReadSpeed(60)));

    bridge.Kill(entireProcessTree: true); await bridge.WaitForExitAsync();
    Check("an abruptly killed bridge leaves its inode ownership proof", File.Exists(publicPath) && Directory.EnumerateFiles("/dev/shm/.pitcrew-bridge-" + owner, "frame-*.bin").Any());
    Check("an owned heartbeat expires after helper SIGKILL and disconnects the production reader",
        await Until(() => reader.ReadTelemetry() == null && !reader.IsConnected, 6500));
    Check("the SIGKILL disconnect did not come from the ordinary game-process exit fallback", !syntheticProcess.HasExited && ProcessCheck.AnyRunning(new[] { "AMS2AVX" }));
    Mark("update-again");
    Check("the independent Windows producer remains alive after helper termination", await Until(() => File.Exists(Path.Combine(control, "updated-again"))));
    var restarted = Bridge("stop-restarted", "bridge-restarted");
    Check("bridge restart recovers its own stale inode and delivers fresh 75m/s", await Until(() => ReadSpeed(75)));
    restarted.Kill(entireProcessTree: true); await restarted.WaitForExitAsync();
    string otherPrefix = Path.Combine(compat, "second-game-prefix"); Directory.CreateDirectory(otherPrefix);
    string otherControl = Path.Combine(evidence, "other-control"); Directory.CreateDirectory(otherControl);
    controlDirectories.Add(otherControl);
    var otherFixture = Start(wine, new[] { Path.Combine(binary, "bridge-fixture.exe"), Windows(otherControl) }, "other-prefix-fixture", otherPrefix);
    Check("a second isolated Wine prefix creates its own independent Windows mapping", await Until(() => File.Exists(Path.Combine(otherControl, "ready")), 45000));
    var otherBridge = Bridge("stop", "other-prefix-bridge", otherPrefix, otherControl);
    Check("switching prefixes after SIGKILL recovers the same user's stale snapshots", await Until(() => ReadSpeed(30)));
    File.WriteAllText(Path.Combine(otherControl, "stop"), "test");
    Check("a normal stop closes only this helper and its owned snapshots", await Exit(otherBridge) && otherBridge.ExitCode == 0 && !File.Exists(publicPath));
    File.WriteAllText(Path.Combine(otherControl, "finish"), "test");
    Check("the second prefix shuts down its fixture independently", await Exit(otherFixture) && otherFixture.ExitCode == 0);

    var raceRoomOnly = Bridge("stop-rr", "race-room-only", group: "rr");
    Check("the rr group publishes RaceRoom alone", await Until(() => ReadRaceRoom(45)) && !File.Exists(publicPath));
    Mark("stop-rr");
    Check("the rr bridge cleans up its own mapping", await Exit(raceRoomOnly) && raceRoomOnly.ExitCode == 0 && !File.Exists(rrPath));

    File.WriteAllBytes(publicPath, foreign); foreignWritten = true;
    var conflict = Bridge("stop-conflict", "bridge-conflict");
    Check("the helper refuses to overwrite a pre-existing unowned bridge file", await Exit(conflict) && conflict.ExitCode == 4 && File.ReadAllBytes(publicPath).SequenceEqual(foreign));
    if (File.ReadAllBytes(publicPath).SequenceEqual(foreign)) { File.Delete(publicPath); foreignWritten = false; }
    Mark("finish");
    Check("the Windows producer exits cleanly without a game or global Wine shutdown", await Exit(fixture) && fixture.ExitCode == 0);
}
catch (Exception error) { Check("bridge integration exception", false, error.ToString()); }
finally
{
    foreach (string directory in controlDirectories)
        foreach (string stop in new[] { "stop", "stop-first", "stop-restarted", "stop-conflict", "stop-rr", "finish" }) File.WriteAllText(Path.Combine(directory, stop), "test");
    if (syntheticProcess is { HasExited: false }) { syntheticProcess.Kill(entireProcessTree: true); await syntheticProcess.WaitForExitAsync(); }
    foreach (var child in children)
    {
        if (!child.HasExited && !await Exit(child, 3000)) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        child.Dispose();
    }
    if (foreignWritten && File.Exists(publicPath) && File.ReadAllBytes(publicPath).SequenceEqual(foreign)) File.Delete(publicPath);
    File.WriteAllLines(Path.Combine(evidence, "wine-processes.log"), logs);
    File.WriteAllText(Path.Combine(evidence, "result.json"), JsonSerializer.Serialize(new { passed, failed, prefix, checks = results }, new JsonSerializerOptions { WriteIndented = true }));
}
Console.WriteLine($"{passed} passed, {failed} failed; evidence {evidence}");
return failed == 0 ? 0 : 1;
