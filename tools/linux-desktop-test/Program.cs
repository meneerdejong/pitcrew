using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Install;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("These checks must execute on real Linux.");
if (args.Length >= 3 && args[0] == "--coach-review-race-child") return await DesktopCoachReviewTests.RaceChild(args[1], args[2]);
if (args.Length >= 2 && args[0] == "--coach-review-lock-child")
{
    using var file = new FileStream(args[1], FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    Console.WriteLine("locked"); Console.Out.Flush(); Console.ReadLine();
    return 0;
}
if (args.Length >= 2 && args[0] == "--database-read-child") return LocalDatabaseTests.ReadChild(args[1]);
if (args.Length >= 3 && args[0] == "--champ-live") return await ChampionshipMoneyTests.Live(args[1], args[2]);
if (args.Length >= 3 && args[0] == "--crash-child") return DesktopCrashTests.Child(args[1], args[2]);
if (args.Length >= 2 && args[0] == "--shm-child") return SharedMemoryTests.Child(args[1]);
var syncOnly = args.FirstOrDefault() == "--sync";
var experimentOnly = args.FirstOrDefault() == "--experiment";
var databaseOnly = args.FirstOrDefault() == "--database";
var coachOnly = args.FirstOrDefault() == "--coach-preferences";
var champStartOnly = args.FirstOrDefault() == "--champ-start";
var audioStallOnly = args.FirstOrDefault() == "--audio-stall";
var retentionOnly = args.FirstOrDefault() == "--retention";
var crashOnly = args.FirstOrDefault() == "--crash";
var accountOnly = args.FirstOrDefault() == "--account";
var moneyOnly = args.FirstOrDefault() == "--champ-money";
var rivalOnly = args.FirstOrDefault() == "--rival";
var debugRecorderOnly = args.FirstOrDefault() == "--debug-recorder";
var calendarOnly = args.FirstOrDefault() == "--calendar";
var trackLimitsOnly = args.FirstOrDefault() == "--track-limits";
var smallOnly = args.FirstOrDefault() == "--small";
var champTreeOnly = args.FirstOrDefault() == "--champ-tree";
var dedicatedOnly = args.FirstOrDefault() == "--dedicated";
var serverAiOnly = args.FirstOrDefault() == "--server-ai";
var cloudVoiceOnly = args.FirstOrDefault() == "--cloud-voice";
var duckingOnly = args.FirstOrDefault() == "--ducking";
var coachTextSyncOnly = args.FirstOrDefault() == "--coach-text-sync";
var output = ((coachTextSyncOnly || cloudVoiceOnly || serverAiOnly || dedicatedOnly || champTreeOnly || coachOnly || databaseOnly || syncOnly || experimentOnly || champStartOnly || audioStallOnly || retentionOnly || crashOnly || accountOnly || moneyOnly || rivalOnly || debugRecorderOnly || calendarOnly || trackLimitsOnly || smallOnly || duckingOnly) ? args.ElementAtOrDefault(1) : args.FirstOrDefault()) ?? "/artifacts/runtime-tests.json";
var cases = new List<object>();
var failed = 0;
void Check(string name, bool okay, string? detail = null)
{
    Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}{(okay ? "" : ": " + detail)}");
    cases.Add(new { name, passed = okay, detail });
    if (!okay) failed++;
}
// Ubuntu 26.04's sleep is a multi-call binary that refuses another name; bash runs under any name, and its read needs an open stdin.
Process SyntheticProcess(string executable)
{
    File.Copy("/bin/bash", executable);
    File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var process = Process.Start(new ProcessStartInfo(executable) { ArgumentList = { "-c", "read -t 15" }, UseShellExecute = false, RedirectStandardInput = true })!;
    Thread.Sleep(ProcessCheck.MaxAge + TimeSpan.FromMilliseconds(100));
    return process;
}
void Run(string name, Action action)
{
    try { action(); }
    catch (Exception ex) { Check(name, false, ex.ToString()); }
}
var fixture = Path.Combine(Environment.GetEnvironmentVariable("PITCREW_TEST_FIXTURE_ROOT") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "fixtures"), Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(fixture, "logs"));

if (coachTextSyncOnly) { await DesktopCoachTextSyncTests.Run(fixture, Check); await DesktopCoachReviewTests.Run(fixture, Check); }
else if (audioStallOnly) { LinuxAudioStallTests.Run(Check); await LinuxAudioStallTests.Notice(fixture, Check); }
else if (retentionOnly) await LinuxRetentionTests.Run(fixture, Check);
else if (crashOnly) DesktopCrashTests.Run(fixture, Check);
else if (accountOnly) await DesktopAccountTests.Run(fixture, Check);
else if (rivalOnly) await DesktopRivalTests.Run(fixture, Check);
else if (debugRecorderOnly) await DesktopDebugRecorderTests.Run(fixture, Check);
else if (calendarOnly) await DesktopCalendarTests.Run(fixture, Check);
else if (trackLimitsOnly) await DesktopTrackLimitsTests.Run(fixture, Check);
else if (serverAiOnly) await DesktopServerAiTests.Run(fixture, Check);
else if (cloudVoiceOnly) await DesktopCloudVoiceTests.Run(fixture, Check);
else if (dedicatedOnly) await DesktopDedicatedServerTests.Run(fixture, Check);
else if (champTreeOnly) await ServerChampionshipTests.Run(fixture, Check);
else if (smallOnly) await DesktopSmallItemsTests.Run(fixture, Check);
else if (duckingOnly) await GameDuckingTests.Run(fixture, Check);
else if (moneyOnly) { await DesktopChampionshipSyncTests.Run(fixture, Check); await ChampionshipMoneyTests.Run(fixture, Check); }
else if (champStartOnly) DesktopChampionshipStartTests.Run(fixture, Check);
else if (experimentOnly) await DesktopExperimentTests.Run(fixture, Check);
else if (syncOnly) { await DesktopSyncTests.Run(fixture, Check); await SyncProgressTests.Run(fixture, Check); await DesktopChampionshipSyncTests.Run(fixture, Check); }
else if (databaseOnly) await LocalDatabaseTests.Run(fixture, Check);
else if (coachOnly) await CoachPreferencesTests.Run(fixture, Check);
else
{
// Run first: compile-only builds cannot prove either SQLite native provider is loadable.
Run("SQLite native writer and dashboard", () =>
{
    using var store = new LocalTelemetryStore();
    var profile = Path.Combine(fixture, "profile-a");
    var initialized = store.Initialize(profile);
    Check("LocalTelemetryStore.Initialize loads the actual Linux native provider", initialized, store.LastInitError);
    if (!initialized) return;
    var id = store.StartSession("Synthetic circuit", "Synthetic car", "Practice", gameName: "Fixture");
    Check("Linux SQLite creates a real session", id > 0);
    store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 20, Throttle = .6f });
    store.SaveLapTime(1, 60, 20, 20, 20, true);
    store.EndSession();
    Check("Dashboard sessions read the committed writer data", store.GetAllSessions().Any(s => s.Id == id));
    using var read = store.CreateReadConnection();
    read.Open();
    using var cmd = read.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM telemetry";
    Check("The configured reader reads the active SQLite writer on Linux", Convert.ToInt64(cmd.ExecuteScalar()) == 1);
    store.Initialize(Path.Combine(fixture, "profile-b"));
    Check("Profile switch opens an independent real SQLite database", store.GetAllSessions().Count == 0);
    store.Initialize(profile);
    Check("Returning to a profile preserves its stored session", store.GetAllSessions().Any(s => s.Id == id));
    bool unusual = store.Initialize(Path.Combine(fixture, "profile ; quoted ' \" folder"));
    Check("Linux SQLite safely quotes profile paths with connection-string punctuation", unusual, store.LastInitError);
    if (unusual)
    {
        int other = store.StartSession("Punctuation", "Car", "Practice"); store.EndSession();
        using var specialRead = store.CreateReadConnection(); specialRead.Open();
        using var specialCommand = specialRead.CreateCommand(); specialCommand.CommandText = "SELECT COUNT(*) FROM sessions";
        Check("Writer and reader open the same quoted profile path", other > 0 && Convert.ToInt64(specialCommand.ExecuteScalar()) == 1);
    }
});

Run("Linux AES storage", () =>
{
    const string plain = "synthetic-test-secret-no-real-account";
    var first = ApiKeyProtector.Protect(plain);
    var second = ApiKeyProtector.Protect(plain);
    Check("Linux secrets are encrypted and randomized", first.StartsWith("aes1:") && first != second && !first.Contains(plain));
    Check("Linux AES-GCM round-trips", ApiKeyProtector.Unprotect(first) == plain);
    var bytes = Convert.FromBase64String(first[5..]);
    bytes[^1] ^= 1;
    Check("Linux AES-GCM rejects a modified ciphertext", ApiKeyProtector.Unprotect("aes1:" + Convert.ToBase64String(bytes)) == "");
    var key = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "api-keys.key");
    Check("Generated Linux key is private0600", File.GetUnixFileMode(key) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
});

Run("Linux Steam and process discovery", () =>
{
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var steam = Path.Combine(home, ".local/share/Steam");
    var library = Path.Combine(fixture, "Second Steam Library");
    Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
    Directory.CreateDirectory(Path.Combine(library, "steamapps/common/SyntheticGame"));
    File.WriteAllText(Path.Combine(steam, "steamapps/libraryfolders.vdf"), "\"libraryfolders\" { \"1\" { \"path\" \"" + library + "\" } }");
    var folders = SteamLibrary.GameFolders(@"steamapps\common\SyntheticGame").ToArray();
    Check("Linux Steam discovery reads a library path containing spaces", folders.Contains(Path.Combine(library, "steamapps/common/SyntheticGame")));
    Check("Linux Steam discovery emits no Windows fallback paths", folders.All(p => !p.StartsWith("C:")));
    using var process = SyntheticProcess(Path.Combine(fixture, "PitCrewSyntheticLongProcess.exe"));
    Check("Linux process discovery handles truncated comm and full argv", ProcessCheck.AnyRunning(["PitCrewSyntheticLongProcess"]),
        $"ProcessName={process.ProcessName};comm={File.ReadAllText($"/proc/{process.Id}/comm").Trim()};argv={File.ReadAllText($"/proc/{process.Id}/cmdline").Replace('\0', '|')}");
    process.Kill(); process.WaitForExit();
    Thread.Sleep(ProcessCheck.MaxAge + TimeSpan.FromMilliseconds(100));
    Check("Linux process cache releases an exited synthetic process", !ProcessCheck.AnyRunning(["PitCrewSyntheticLongProcess"]));
});

Run("Real /dev/shm mapping and AMS2 reader", () =>
{
    var path = SharedMemoryMap.LinuxPath("Local\\$pcars2$");
    Check("Bridge filename maps to /dev/shm", path == "/dev/shm/$pcars2$");
    var payload = new byte[40000];
    void U(int at, uint value) => BitConverter.GetBytes(value).CopyTo(payload, at);
    void F(int at, float value) => BitConverter.GetBytes(value).CopyTo(payload, at);
    void S(int at, string value) => Encoding.UTF8.GetBytes(value).CopyTo(payload, at);
    U(0, 14); U(8, 2); U(12, 2); U(16, 2); U(20, 0); U(24, 1);
    payload[28] = 1; S(29, "Synthetic driver"); F(28 + 80, 123); U(28 + 84, 1); U(28 + 92, 2);
    S(6444, "Synthetic car"); S(6576, "Synthetic circuit"); F(6704, 3000); F(6848, 30); F(6428, .7f); F(6864, .7f);
    try
    {
        File.WriteAllBytes(path, payload);
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var map = SharedMemoryMap.OpenRead("Global\\$pcars2$");
        using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        Check("Linux maps bytes from an actual /dev/shm file", view.ReadUInt32(0) == 14);
        writer.Position = 0; writer.Write(BitConverter.GetBytes(15u)); writer.Flush();
        SharedMemoryMap.Refresh(map);
        Check("A live writer update is visible through the mapped file", view.ReadUInt32(0) == 15);
        using var reader = new AMS2SharedMemoryReader();
        Check("Actual AMS2 reader opens the Linux bridge", reader.TryConnect());
        var frame = reader.ReadTelemetry();
        Check("AMS2 parses the complete bridge byte layout", frame != null && frame.CarName == "Synthetic car" && frame.TrackName == "Synthetic circuit",
            frame?.DebugSummary ?? "null frame");
        Check("AMS2 reads physical speed and pedal values from Linux shared memory", frame != null && Math.Abs(frame.Speed - 30) < .01 && Math.Abs(frame.Throttle - .7f) < .01);
        reader.Disconnect();
        Check("Linux shared-memory disconnect closes the reader", !reader.IsConnected);
    }
    finally { File.Delete(path); }
    using var missing = new AMS2SharedMemoryReader();
    Check("Missing Linux bridge is a clean disconnected result", !missing.TryConnect());
});

Run("Real AC three-map shared-memory reader", () =>
{
    var paths = new[] { "acpmf_physics", "acpmf_graphics", "acpmf_static" }.Select(SharedMemoryMap.LinuxPath).ToArray();
    var physics = new byte[32768];
    BitConverter.GetBytes(1).CopyTo(physics, 0);
    BitConverter.GetBytes(.6f).CopyTo(physics, 4);
    BitConverter.GetBytes(144f).CopyTo(physics, 28);
    var graphics = new byte[32768];
    BitConverter.GetBytes(1).CopyTo(graphics, 0);
    BitConverter.GetBytes(2).CopyTo(graphics, 4);
    var details = new byte[32768];
    Encoding.Unicode.GetBytes("Synthetic AC car").CopyTo(details, 68);
    Encoding.Unicode.GetBytes("Synthetic AC circuit").CopyTo(details, 134);
    BitConverter.GetBytes(7500).CopyTo(details, 412);
    BitConverter.GetBytes(60f).CopyTo(details, 416);
    try
    {
        File.WriteAllBytes(paths[0], physics);
        File.WriteAllBytes(paths[1], graphics);
        File.WriteAllBytes(paths[2], details);
        using var game = SyntheticProcess(Path.Combine(fixture, "acs.exe"));
        using var reader = new ACSharedMemoryReader();
        Check("AC opens physics/graphics/static bridges on Linux", reader.TryConnect());
        var frame = reader.ReadTelemetry();
        Check("AC decodes UTF16 names from real Linux maps", frame?.CarName == "Synthetic AC car" && frame.TrackName == "Synthetic AC circuit", frame?.DebugSummary ?? "null");
        Check("AC converts mapped speed144kmh to40mps", frame != null && Math.Abs(frame.Speed - 40) < .01 && Math.Abs(frame.Throttle - .6f) < .01);
    }
    finally
    {
        foreach (var path in paths) File.Delete(path);
        Thread.Sleep(ProcessCheck.MaxAge + TimeSpan.FromMilliseconds(100));
    }
});

Run("Truncated bridge fails without a process crash", () =>
{
    var path = SharedMemoryMap.LinuxPath("$pcars2$");
    try
    {
        File.WriteAllBytes(path, new byte[4]);
        using var reader = new AMS2SharedMemoryReader();
        reader.TryConnect();
        Check("Truncated /dev/shm data does not produce a valid frame", reader.ReadTelemetry() == null && !reader.IsConnected);
    }
    finally { File.Delete(path); }
});

Run("Offline Proton path validation", () => ProtonPathTests.Run(fixture, Check));
SharedMemoryTests.Run(Check);
await LocalDatabaseTests.Run(fixture, Check);
await DesktopModeTests.Run(fixture, Check);
await DesktopExperimentTests.Run(fixture, Check);
await DesktopHostTests.Run(fixture, Check);
await CoachPreferencesTests.Run(fixture, Check);
await DesktopSyncTests.Run(fixture, Check);
await DesktopChampionshipSyncTests.Run(fixture, Check);
DesktopChampionshipStartTests.Run(fixture, Check);
await SyncProgressTests.Run(fixture, Check);
await DesktopFaultTests.Run(fixture, Check);
LinuxAudioStallTests.Run(Check);
await LinuxAudioStallTests.Notice(fixture, Check);
await LinuxRetentionTests.Run(fixture, Check);
DesktopCrashTests.Run(fixture, Check);
await DesktopAccountTests.Run(fixture, Check);
await DesktopRivalTests.Run(fixture, Check);
if (Directory.Exists("/work/App/Voices")) await SpeechTests.Run(fixture, Path.GetDirectoryName(Path.GetFullPath(output))!, Check);

}

Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
File.WriteAllText(output, JsonSerializer.Serialize(new { os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(), passed = cases.Count - failed, failed, cases }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Linux runtime: {cases.Count - failed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
