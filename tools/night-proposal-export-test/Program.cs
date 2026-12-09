using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

if (args.Length == 5 && args[0] == "--decision-child")
{
    using var childStore = new LocalTelemetryStore();
    if (!childStore.Initialize(args[1])) throw new Exception("child database init");
    var childFolder = new NightProposalStore(args[2]);
    var proposal = new NightProposal(args[3], "2026-11-01", "Jack", "corner", "nl", "old", "new", "");
    Console.WriteLine("ready"); Console.Out.Flush();
    while (!File.Exists(args[4])) Thread.Sleep(10);
    for (var attempt = 0; attempt < 100; attempt++)
    {
        try
        {
            var result = LinuxNightProposalExport.Decide(childStore, childFolder, () =>
            { Thread.Sleep(75); return LinuxNightProposals.Leave(childStore, proposal) == "left"; });
            if (!result.Completed || !result.Exported) throw new Exception("child decision or export failed");
            return;
        }
        catch (IOException) { Thread.Sleep(20); }
    }
    throw new Exception("profile lock never became available");
}
var root = Path.Combine(Path.GetTempPath(), "pitcrew-night-export-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
try
{
    var folder = new NightProposalStore(Path.Combine(root, "night"));
    using var a = new LocalTelemetryStore(); using var b = new LocalTelemetryStore();
    Check(a.Initialize(Path.Combine(root, "a")) && b.Initialize(Path.Combine(root, "b")), "separate local profiles open");
    Check(LinuxNightProposalExport.Export(a, folder) == null && !Directory.Exists(folder.ProposalsFolder), "missing night folder is never created");
    var p = new NightProposal("2026-11-01|Jack|corner|nl|0", "2026-11-01", "Jack", "corner", "nl", "old", "new", "");
    var missing = LinuxNightProposalExport.Decide(a, folder, () => LinuxNightProposals.Leave(a, p) == "left");
    Check(missing.Completed && !missing.Exported && LinuxNightProposalExport.IsDirty(a, folder), "missing folder keeps the decision and marks export pending");
    using (var reopened = new LocalTelemetryStore())
    {
        Check(reopened.Initialize(Path.Combine(root, "a")) && LinuxNightProposalExport.IsDirty(reopened, folder), "pending status survives reopening the profile");
    }
    Directory.CreateDirectory(folder.ProposalsFolder);
    var legacy = Path.Combine(folder.ProposalsFolder, "besluiten.json");
    File.WriteAllText(legacy, "existing legacy data");
    Check(LinuxNightProposalExport.IsDirty(a, folder), "a committed decision marks the profile as needing export");
    var idA = LinuxNightProposalExport.Export(a, folder)!;
    LinuxNightProposals.Leave(b, p with { Id = "another" });
    var idB = LinuxNightProposalExport.Export(b, folder)!;
    var pathA = Path.Combine(folder.ProposalsFolder, "decisions", idA + ".json");
    var pathB = Path.Combine(folder.ProposalsFolder, "decisions", idB + ".json");
    using var dataA = JsonDocument.Parse(File.ReadAllText(pathA));
    Check(!LinuxNightProposalExport.IsDirty(a, folder), "successful publication clears the persistent pending notice");
    Check(idA != idB && File.Exists(pathB) && dataA.RootElement.GetProperty(p.Id).GetProperty("status").GetString() == "left", "profiles export separate readable decisions");
    Check(File.ReadAllText(legacy) == "existing legacy data", "legacy decisions remain untouched");
    LinuxNightProposals.Leave(a, p with { Id = "second" });
    Check(LinuxNightProposalExport.Export(a, folder) == idA && File.ReadAllText(pathA).Contains("second"), "same profile updates its own unchanged export");
    // Simulate a crash after recording intent, before replacing the old file.
    a.SaveCoachSetting("ui_night_export_pending", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("not yet published"))));
    Check(LinuxNightProposalExport.Export(a, folder) == idA, "retry recovers an interruption before replacement");
    // Simulate a crash after replacement but before the final SQLite commit.
    var published = "{\"interrupted\":{\"status\":\"left\",\"when\":\"2026-11-01T20:00:00Z\"}}";
    a.SaveCoachSetting("ui_night_export_pending", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(published))));
    File.WriteAllText(pathA, published);
    Check(LinuxNightProposalExport.Export(a, folder) == idA && !File.ReadAllText(pathA).Contains("interrupted"), "retry recovers an interruption after replacement");
    var lastExport = File.ReadAllText(pathA);
    File.WriteAllText(pathA, "external change");
    Check(LinuxNightProposalExport.IsDirty(a, folder), "external changes make the saved export visibly pending");
    try { LinuxNightProposalExport.Export(a, folder); throw new Exception("external change overwritten"); }
    catch (IOException) { Check(File.ReadAllText(pathA) == "external change", "an externally changed file is preserved"); }
    File.WriteAllText(pathA, lastExport);
    Check(!LinuxNightProposalExport.IsDirty(a, folder), "restored export passes the integrity check");
    File.Delete(pathA);
    Check(LinuxNightProposalExport.IsDirty(a, folder), "a deleted export is visibly pending");
    File.WriteAllText(pathA, lastExport);
    var fileSyncField = typeof(LinuxNightProposalExport).GetField("syncFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var syncFile = (Action<FileStream>)fileSyncField.GetValue(null)!;
    try
    {
        LinuxNightProposals.Leave(a, p with { Id = "file-flush-failure" });
        fileSyncField.SetValue(null, (Action<FileStream>)(_ => throw new IOException("synthetic file fsync failure")));
        try { LinuxNightProposalExport.Export(a, folder); throw new Exception("file fsync failure ignored"); }
        catch (IOException) { Check(LinuxNightProposalExport.IsDirty(a, folder), "file fsync failure keeps the decision pending"); }
    }
    finally { fileSyncField.SetValue(null, syncFile); }
    Check(LinuxNightProposalExport.Export(a, folder) == idA && !LinuxNightProposalExport.IsDirty(a, folder), "retry succeeds after file fsync recovers");
    var syncField = typeof(LinuxNightProposalExport).GetField("syncDirectory", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var sync = (Action<string>)syncField.GetValue(null)!;
    try
    {
        LinuxNightProposals.Leave(a, p with { Id = "flush-failure" });
        syncField.SetValue(null, (Action<string>)(path => { if (path == folder.ProposalsFolder) throw new IOException("synthetic parent fsync failure"); sync(path); }));
        try { LinuxNightProposalExport.Export(a, folder); throw new Exception("parent fsync failure ignored"); }
        catch (IOException) { Check(LinuxNightProposalExport.IsDirty(a, folder), "parent directory fsync failure keeps the decision pending"); }
        syncField.SetValue(null, (Action<string>)(path => { if (path.EndsWith("decisions")) throw new IOException("synthetic directory fsync failure"); sync(path); }));
        try { LinuxNightProposalExport.Export(a, folder); throw new Exception("directory fsync failure ignored"); }
        catch (IOException) { Check(LinuxNightProposalExport.IsDirty(a, folder), "post-publication fsync failure keeps the decision pending"); }
    }
    finally { syncField.SetValue(null, sync); }
    Check(LinuxNightProposalExport.Export(a, folder) == idA && !LinuxNightProposalExport.IsDirty(a, folder), "retry safely confirms an already published file after fsync succeeds");
    lastExport = File.ReadAllText(pathA);
    var hold = new ProcessStartInfo("/usr/bin/python3") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
    hold.ArgumentList.Add("-c");
    hold.ArgumentList.Add("import sys,fcntl; f=open(sys.argv[1], 'r+'); fcntl.lockf(f, fcntl.LOCK_EX); print('locked',flush=True); sys.stdin.readline()");
    hold.ArgumentList.Add(Path.Combine(folder.ProposalsFolder, "decisions", "." + idA + ".lock"));
    using var locker = Process.Start(hold)!;
    try
    {
        Check(locker.StandardOutput.ReadLine() == "locked", "another process holds the profile lock");
        try { LinuxNightProposalExport.Export(a, folder); throw new Exception("concurrent lock ignored"); }
        catch (IOException) { Check(File.ReadAllText(pathA) == lastExport, "another writer cannot be overwritten during its lock"); }
    }
    finally { locker.StandardInput.WriteLine(); locker.WaitForExit(); }
    Check(LinuxNightProposalExport.Export(a, folder) == idA, "retry succeeds after another writer releases the lock");
    Check(File.Exists(pathB), "other profile stays untouched");
    var responses = new ResponseManager();
    var trigger = responses.GetTriggerTypes("Jack").First();
    var profileHold = new ProcessStartInfo("/usr/bin/python3") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
    profileHold.ArgumentList.Add("-c");
    profileHold.ArgumentList.Add("import sys,fcntl; f=open(sys.argv[1], 'r+'); fcntl.lockf(f, fcntl.LOCK_EX); print('locked',flush=True); sys.stdin.readline()");
    profileHold.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(a.GetDatabasePath())!, ".night-decisions.lock"));
    using (var profileLocker = Process.Start(profileHold)!)
    {
        try
        {
            Check(profileLocker.StandardOutput.ReadLine() == "locked", "another process holds the shared decision and editor lock");
            try { LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, ["offline test line"]); throw new Exception("editor lock ignored"); }
            catch (IOException) { Check(LinuxCoachTexts.Read(a, "Jack").Count == 0, "coach editor cannot overwrite a locked proposal update"); }
        }
        finally { profileLocker.StandardInput.WriteLine(); profileLocker.WaitForExit(); }
    }
    Check(LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, ["offline test line"]), "coach editor saves after profile lock release");
    var start = Path.Combine(root, "children-start");
    Process Child(string id)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        foreach (var arg in new[] { "--decision-child", Path.Combine(root, "a"), folder.Folder, id, start }) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }
    using var child1 = Child("child-1"); using var child2 = Child("child-2");
    Check(child1.StandardOutput.ReadLine() == "ready" && child2.StandardOutput.ReadLine() == "ready", "two independent app processes open the same profile");
    File.WriteAllText(start, "go");
    if (!child1.WaitForExit(10000)) { child1.Kill(true); throw new Exception("first child hung"); }
    if (!child2.WaitForExit(10000)) { child2.Kill(true); throw new Exception("second child hung"); }
    Check(child1.ExitCode == 0 && child2.ExitCode == 0, "both independent processes finish their decisions");
    var afterChildren = LinuxNightProposals.Read(a);
    Check(afterChildren.ContainsKey("child-1") && afterChildren.ContainsKey("child-2"), "concurrent decisions retain both independent writes");
    using var firstAttempt = new LocalTelemetryStore();
    Check(firstAttempt.Initialize(Path.Combine(root, "first-attempt")), "first-attempt profile opens");
    var firstId = Guid.NewGuid().ToString("N");
    firstAttempt.SaveCoachSetting("ui_night_export_id", firstId);
    firstAttempt.SaveCoachSetting("ui_night_export_pending", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("pending"))));
    Check(LinuxNightProposalExport.Export(firstAttempt, folder) == firstId, "first export resumes if interrupted before creating its file");
    using var foreign = new LocalTelemetryStore();
    Check(foreign.Initialize(Path.Combine(root, "foreign-profile")), "foreign-file profile opens");
    var foreignId = Guid.NewGuid().ToString("N");
    foreign.SaveCoachSetting("ui_night_export_id", foreignId);
    var foreignPath = Path.Combine(folder.ProposalsFolder, "decisions", foreignId + ".json");
    File.WriteAllText(foreignPath, "foreign file");
    try { LinuxNightProposalExport.Export(foreign, folder); throw new Exception("foreign file overwritten"); }
    catch (IOException) { Check(File.ReadAllText(foreignPath) == "foreign file", "an unowned existing file is preserved"); }
    var rawConnection = (System.Data.SQLite.SQLiteConnection)typeof(LocalTelemetryStore).GetField("_connection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(a)!;
    rawConnection.DefaultTimeout = 1;
    using (var pragma = rawConnection.CreateCommand())
    {
        pragma.CommandText = "PRAGMA synchronous";
        var before = Convert.ToInt64(pragma.ExecuteScalar());
        LinuxNightProposalExport.Export(a, folder);
        Check(Convert.ToInt64(pragma.ExecuteScalar()) == before, "durable export restores the profile's SQLite synchronous mode");
    }
    using var blocker = new System.Data.SQLite.SQLiteConnection("Data Source=" + a.GetDatabasePath() + ";Version=3;");
    blocker.Open();
    var blocked = LinuxNightProposalExport.Decide(a, folder, () =>
    {
        var done = LinuxNightProposals.Leave(a, p with { Id = "sqlite-locked" }) == "left";
        using var begin = blocker.CreateCommand(); begin.CommandText = "BEGIN IMMEDIATE"; begin.ExecuteNonQuery();
        return done;
    });
    using (var end = blocker.CreateCommand()) { end.CommandText = "ROLLBACK"; end.ExecuteNonQuery(); }
    Check(blocked.Completed && !blocked.Exported && LinuxNightProposalExport.IsDirty(a, folder)
        && LinuxNightProposals.Read(a).ContainsKey("sqlite-locked"), "SQLite export failure preserves the decision and pending notice");
    Check(LinuxNightProposalExport.Export(a, folder) == idA && !LinuxNightProposalExport.IsDirty(a, folder), "retry succeeds after the SQLite lock clears");
    Console.WriteLine($"{passed} passed");
}
finally { Directory.Delete(root, recursive: true); }
