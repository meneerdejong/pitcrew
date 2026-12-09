using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
var fixtureParent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "pitcrew-managed-install-test");
if (args.Length == 3 && args[0] == "--crash-rollback-fixture")
{
    var childRoot = Path.GetFullPath(args[1]);
    if (!childRoot.StartsWith(Path.GetFullPath(fixtureParent) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
        args[2] is not ("journal-file-synced" or "journal-renamed" or "journal-synced" or "state-renamed" or "state-synced" or "journal-unlinked"))
        throw new ArgumentException("Only private fixture roots and known interruption points are accepted");
    var childPlan = ManagedInstallPrototype.PrepareRollback(childRoot);
    ManagedInstallPrototype.RollbackPhaseForTest = phase => { if (phase == args[2]) Environment.Exit(73); };
    ManagedInstallPrototype.Rollback(childRoot, childPlan);
    throw new Exception("Requested interruption was not reached");
}
Directory.CreateDirectory(fixtureParent);
File.SetUnixFileMode(fixtureParent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
var scratch = Path.Combine(fixtureParent, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);
File.SetUnixFileMode(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
var count = 0;
void Check(bool value, string name) { if (!value) throw new Exception(name); Console.WriteLine("PASS " + name); count++; }
void Refused(Action action, string name) { try { action(); throw new Exception("accepted: " + name); } catch (IOException) { Check(true, name); } catch (InvalidDataException) { Check(true, name); } catch (ArgumentException) { Check(true, name); } }
string NewRoot(string name) { var path = Path.Combine(scratch, name); Directory.CreateDirectory(path); File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); return path; }
string Digest(string file) { using var input = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant(); }
// Tests inspect raw fixture bytes only to prove GetState refuses both possible intermediate states.
(string? Current, string? Previous) PeekStateFixture(string path)
{
    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "state.json")));
    return (doc.RootElement.GetProperty("Current").GetString(), doc.RootElement.GetProperty("Previous").GetString());
}
void Rollback(string path) => ManagedInstallPrototype.Rollback(path, ManagedInstallPrototype.PrepareRollback(path));
if (args.Length == 3 && args[0] == "--package")
{
    // Read an already-built local archive and exercise the prototype only in a new throwaway root.
    // This is a compatibility check, not an installation, signature check or launch.
    try
    {
        var fixtureRoot = NewRoot("actual-package");
        ManagedInstallPrototype.Create(fixtureRoot);
        var id = ManagedInstallPrototype.Install(fixtureRoot, Path.GetFullPath(args[1]), args[2], Digest(args[1]));
        Check(ManagedInstallPrototype.GetState(fixtureRoot) == (id, null), "local package validates and installs into an isolated fixture root");
        Console.WriteLine($"{count} passed");
    }
    finally { Directory.Delete(scratch, true); }
    return;
}
var packageNo = 0;
var assembly = typeof(ManagedInstallPrototype).Assembly;
var assemblyVersion = assembly.GetName().Version!;
var validVersion = $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}";
string Package(string marker, Action<TarWriter>? extra = null, bool complete = true, string? manifestVersion = null, string platform = "linux-x64", bool x64 = true, bool wrongAssembly = false)
{
    var path = Path.Combine(scratch, "fixture-" + packageNo++ + ".tar.gz");
    using var file = File.Create(path); using var gzip = new GZipStream(file, CompressionMode.Compress); using var tar = new TarWriter(gzip);
    foreach (var name in new[] { "pitcrew", "PitCrew.Linux", "PitCrew.Linux.dll", "PitCrew.Linux.deps.json", "PitCrew.Linux.runtimeconfig.json", "libcoreclr.so", "libhostpolicy.so", "release-manifest.json" }.Take(complete ? 8 : 7))
    {
        var data = name switch
        {
            "PitCrew.Linux.dll" => File.ReadAllBytes(wrongAssembly ? typeof(System.Text.Json.JsonDocument).Assembly.Location : assembly.Location),
            "PitCrew.Linux" => new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, x64 ? (byte)0x3e : (byte)0xb7, 0 },
            "release-manifest.json" => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform, version = manifestVersion ?? validVersion }),
            _ => Encoding.UTF8.GetBytes(marker + name)
        };
        var item = new PaxTarEntry(TarEntryType.RegularFile, "PitCrew/" + name)
        { DataStream = new MemoryStream(data), Mode = name is "pitcrew" or "PitCrew.Linux" ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserWrite };
        tar.WriteEntry(item);
    }
    extra?.Invoke(tar);
    return path;
}
void FileEntry(TarWriter writer, string path) => writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream([1]) });
string OversizedHeader()
{
    var path = Path.Combine(scratch, "fixture-" + packageNo++ + ".tar.gz");
    var header = new byte[512];
    void Field(int offset, int size, string value) { var bytes = Encoding.ASCII.GetBytes(value); if (bytes.Length > size) throw new Exception(); bytes.CopyTo(header, offset); }
    Field(0, 100, "PitCrew/oversized"); Field(100, 8, "0000600\0"); Field(108, 8, "0000000\0"); Field(116, 8, "0000000\0");
    Field(124, 12, Convert.ToString(1024L * 1024 * 1024 + 1, 8).PadLeft(11, '0') + "\0"); Field(136, 12, "00000000000\0");
    for (var i = 148; i < 156; i++) header[i] = 32;
    header[156] = (byte)'0'; Field(257, 6, "ustar\0"); Field(263, 2, "00");
    Field(148, 8, Convert.ToString(header.Sum(x => (int)x), 8).PadLeft(6, '0') + "\0 ");
    using var file = File.Create(path); using var gzip = new GZipStream(file, CompressionMode.Compress); gzip.Write(header);
    return path;
}
try
{
    var notEmpty = NewRoot("occupied"); var sentinel = Path.Combine(notEmpty, "keep"); File.WriteAllText(sentinel, "original");
    Refused(() => ManagedInstallPrototype.Create(notEmpty), "existing user files are never adopted");
    Check(File.ReadAllText(sentinel) == "original", "unmanaged root remains untouched");
    var outside = NewRoot("outside"); var link = Path.Combine(scratch, "linked"); Directory.CreateSymbolicLink(link, outside);
    Refused(() => ManagedInstallPrototype.Create(link), "a linked managed root is refused");
    Check(!Directory.EnumerateFileSystemEntries(outside).Any(), "linked destination remains untouched");
    var root = NewRoot("managed"); ManagedInstallPrototype.Create(root);
    Check(File.GetUnixFileMode(root) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "managed root is private");
    var interruptedInit = NewRoot("interrupted-init");
    Refused(() => ManagedInstallPrototype.Create(interruptedInit, () => throw new IOException("simulated interruption")), "initialization interruption after marker");
    ManagedInstallPrototype.Create(interruptedInit);
    Check(Directory.Exists(Path.Combine(interruptedInit, "releases")), "initialization resumes from its complete marker");
    var foreignInit = NewRoot("foreign-init");
    Refused(() => ManagedInstallPrototype.Create(foreignInit, () => throw new IOException("simulated interruption")), "second initialization interruption");
    File.WriteAllText(Path.Combine(foreignInit, "unexpected"), "keep");
    Refused(() => ManagedInstallPrototype.Create(foreignInit), "initialization will not adopt an unexpected file");
    Check(File.ReadAllText(Path.Combine(foreignInit, "unexpected")) == "keep", "foreign file survives interrupted initialization");
    Refused(() => Rollback(root), "rollback requires an installed release");
    var first = Package("first"); var second = Package("second");
    var guardedRoot = NewRoot("expected-current"); ManagedInstallPrototype.Create(guardedRoot);
    Refused(() => ManagedInstallPrototype.Install(guardedRoot, first, validVersion, Digest(first), expectedCurrent: "missing"), "expected current refuses an uninitialized state");
    Check(ManagedInstallPrototype.GetState(guardedRoot) == (null, null), "refused initial expectation leaves state empty");
    var guardedOld = ManagedInstallPrototype.Install(guardedRoot, first, validVersion, Digest(first));
    var guardedNew = ManagedInstallPrototype.Install(guardedRoot, second, validVersion, Digest(second), expectedCurrent: guardedOld);
    Check(ManagedInstallPrototype.GetState(guardedRoot) == (guardedNew, guardedOld), "matching expected current permits a switch");
    Refused(() => ManagedInstallPrototype.Install(guardedRoot, first, validVersion, Digest(first), expectedCurrent: guardedOld), "stale expected current is refused");
    Check(ManagedInstallPrototype.GetState(guardedRoot) == (guardedNew, guardedOld), "stale expectation preserves both releases");
    Check(!Directory.EnumerateFileSystemEntries(guardedRoot, ".download-*").Any(), "stale expectation leaves no downloaded copy");
    var sealedRoot = NewRoot("sealed-copy"); ManagedInstallPrototype.Create(sealedRoot);
    var mutableSource = Path.Combine(scratch, "mutable-source.tar.gz"); File.Copy(first, mutableSource);
    var replacement = Path.Combine(scratch, "replacement.tar.gz"); File.Copy(second, replacement);
    var originalHash = Digest(first);
    var sealedId = ManagedInstallPrototype.Install(sealedRoot, mutableSource, validVersion, originalHash, afterVerifiedForTest: sealedFile =>
    {
        void KernelRefused(Action attempt, string name)
        {
            try { attempt(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Check(true, name); return; }
            throw new Exception("kernel accepted: " + name);
        }
        var descriptor = sealedFile.SafeFileHandle.DangerousGetHandle().ToInt64();
        using var writableHandle = File.OpenHandle("/proc/self/fd/" + descriptor, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        KernelRefused(() => RandomAccess.Write(writableHandle, new byte[] { 0 }, 0), "kernel rejects writing the verified memfd through a second descriptor");
        KernelRefused(() => sealedFile.SetLength(0), "kernel rejects truncating the verified memfd");
        KernelRefused(() => sealedFile.SetLength(sealedFile.Length + 1), "kernel rejects growing the verified memfd");
        File.Move(replacement, mutableSource, true);
        Check(Digest(mutableSource) != originalHash, "source path was actually replaced after verification");
    });
    Check(sealedId == validVersion + "-" + originalHash && ManagedInstallPrototype.GetState(sealedRoot).Current == sealedId,
        "extraction uses verified sealed bytes despite source replacement");
    Check(File.ReadAllText(Path.Combine(sealedRoot, "releases", sealedId, "PitCrew", "pitcrew")) == "firstpitcrew",
        "extracted bytes come from the verified package");
    var limitedRoot = NewRoot("bounded-copy"); ManagedInstallPrototype.Create(limitedRoot);
    Refused(() => ManagedInstallPrototype.Install(limitedRoot, first, validVersion, originalHash, maxPackageForTest: 32), "package above the injected lower limit is refused");
    Check(ManagedInstallPrototype.GetState(limitedRoot) == (null, null), "size refusal leaves no active release");
    Refused(() => ManagedInstallPrototype.Install(limitedRoot, first, validVersion, originalHash, maxPackageForTest: 257L * 1024 * 1024), "fixture limit cannot be raised by tests");
    MemoryMappedFile? openMapping = null;
    MemoryMappedViewAccessor? openView = null;
    try
    {
        Refused(() => ManagedInstallPrototype.Install(limitedRoot, first, validVersion, originalHash, beforeSealForTest: file =>
        {
            openMapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            openView = openMapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
        }), "an existing writable mapping makes sealing fail closed");
        Check(ManagedInstallPrototype.GetState(limitedRoot) == (null, null), "seal failure leaves no active release");
    }
    finally { openView?.Dispose(); openMapping?.Dispose(); }
    var id1 = ManagedInstallPrototype.Install(root, first, validVersion, Digest(first));
    Check(ManagedInstallPrototype.GetState(root) == (id1, null), "first validated release becomes current");
    Check((File.GetUnixFileMode(Path.Combine(root, "releases", id1, "PitCrew", "pitcrew")) & UnixFileMode.UserExecute) != 0, "executable permission is preserved without widening access");
    var id2 = ManagedInstallPrototype.Install(root, second, validVersion, Digest(second));
    Check(ManagedInstallPrototype.GetState(root) == (id2, id1), "the new release and previous release switch in one state");
    Rollback(root);
    Check(ManagedInstallPrototype.GetState(root) == (id1, id2), "rollback swaps to the previous release");
    Rollback(root);
    Check(ManagedInstallPrototype.GetState(root) == (id2, id1), "rollback can switch back");
    var damagedCurrent = NewRoot("damaged-current"); ManagedInstallPrototype.Create(damagedCurrent);
    var healthyBefore = ManagedInstallPrototype.Install(damagedCurrent, first, validVersion, Digest(first));
    var damaged = ManagedInstallPrototype.Install(damagedCurrent, second, validVersion, Digest(second));
    File.WriteAllText(Path.Combine(damagedCurrent, "releases", damaged, "PitCrew", "pitcrew"), "broken");
    Rollback(damagedCurrent);
    Check(ManagedInstallPrototype.GetState(damagedCurrent) == (healthyBefore, null), "rollback recovers a damaged current release without preserving it as previous");
    var damagedPrevious = NewRoot("damaged-previous"); ManagedInstallPrototype.Create(damagedPrevious);
    var brokenBefore = ManagedInstallPrototype.Install(damagedPrevious, first, validVersion, Digest(first));
    var healthyCurrent = ManagedInstallPrototype.Install(damagedPrevious, second, validVersion, Digest(second));
    File.WriteAllText(Path.Combine(damagedPrevious, "releases", brokenBefore, "PitCrew", "pitcrew"), "broken");
    var third = Package("third"); var healthyNext = ManagedInstallPrototype.Install(damagedPrevious, third, validVersion, Digest(third));
    Check(ManagedInstallPrototype.GetState(damagedPrevious) == (healthyNext, healthyCurrent), "a damaged obsolete previous release does not block a safe update");
    var staleRoot = NewRoot("stale-plan"); ManagedInstallPrototype.Create(staleRoot);
    ManagedInstallPrototype.Install(staleRoot, first, validVersion, Digest(first));
    ManagedInstallPrototype.Install(staleRoot, second, validVersion, Digest(second));
    var stalePlan = ManagedInstallPrototype.PrepareRollback(staleRoot);
    var later = ManagedInstallPrototype.Install(staleRoot, third, validVersion, Digest(third));
    Refused(() => ManagedInstallPrototype.Rollback(staleRoot, stalePlan), "a stale rollback plan is refused");
    Check(ManagedInstallPrototype.GetState(staleRoot).Current == later, "a stale rollback plan leaves the new release active");
    void RetryRollbackAfterSyncFailure(string label, bool damageCurrent)
    {
        var targetRoot = NewRoot("rollback-sync-" + label); ManagedInstallPrototype.Create(targetRoot);
        var target = ManagedInstallPrototype.Install(targetRoot, first, validVersion, Digest(first));
        var source = ManagedInstallPrototype.Install(targetRoot, second, validVersion, Digest(second));
        if (damageCurrent) File.WriteAllText(Path.Combine(targetRoot, "releases", source, "PitCrew", "pitcrew"), "damaged");
        var plan = ManagedInstallPrototype.PrepareRollback(targetRoot);
        var rootSyncs = 0;
        ManagedInstallPrototype.SyncingForTest = path => { if (path == targetRoot && ++rootSyncs == 3) throw new IOException("simulated state root sync failure"); };
        try { Refused(() => ManagedInstallPrototype.Rollback(targetRoot, plan), label + " rollback root sync failure"); }
        finally { ManagedInstallPrototype.SyncingForTest = null; }
        var expected = (target, damageCurrent ? null : source);
        Check(PeekStateFixture(targetRoot) == expected, label + " rollback may already have switched after sync failure");
        Refused(() => ManagedInstallPrototype.GetState(targetRoot), label + " interrupted rollback does not expose a startable state");
        var calls = new List<string>(); ManagedInstallPrototype.SyncingForTest = calls.Add;
        try { ManagedInstallPrototype.Rollback(targetRoot, plan); }
        finally { ManagedInstallPrototype.SyncingForTest = null; }
        Check(ManagedInstallPrototype.GetState(targetRoot) == expected && calls.Contains(targetRoot) && calls.Contains(Path.Combine(targetRoot, "releases")), label + " retry keeps target and resyncs both directories");
    }
    RetryRollbackAfterSyncFailure("healthy", false);
    RetryRollbackAfterSyncFailure("damaged", true);
    void CrashAndRecover(string phase, bool damageCurrent = false)
    {
        var targetRoot = NewRoot("crash-" + phase + (damageCurrent ? "-damaged" : "")); ManagedInstallPrototype.Create(targetRoot);
        var target = ManagedInstallPrototype.Install(targetRoot, first, validVersion, Digest(first));
        var source = ManagedInstallPrototype.Install(targetRoot, second, validVersion, Digest(second));
        if (damageCurrent) File.WriteAllText(Path.Combine(targetRoot, "releases", source, "PitCrew", "pitcrew"), "damaged");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        start.ArgumentList.Add(assembly.Location); start.ArgumentList.Add("--crash-rollback-fixture");
        start.ArgumentList.Add(targetRoot); start.ArgumentList.Add(phase);
        using var process = Process.Start(start) ?? throw new Exception("Could not start crash fixture");
        if (!process.WaitForExit(30000)) { process.Kill(true); throw new Exception("Crash fixture timed out"); }
        Check(process.ExitCode == 73, phase + " child terminated at requested interruption point");
        var journal = Path.Combine(targetRoot, ".rollback-journal.json");
        var hasJournal = phase is "journal-renamed" or "journal-synced" or "state-renamed" or "state-synced";
        Check(File.Exists(journal) == hasJournal, phase + " journal visibility matches interruption point");
        if (phase is "journal-renamed" or "journal-synced")
            Check(PeekStateFixture(targetRoot) == (source, target), phase + " raw state can still show the old release while recovery is pending");
        if (phase is "state-renamed" or "state-synced")
            Check(PeekStateFixture(targetRoot) == (target, damageCurrent ? null : source), phase + " raw state can show the switched release while recovery is pending");
        if (hasJournal)
        {
            Refused(() => ManagedInstallPrototype.PrepareRollback(targetRoot), phase + " refuses a new rollback before recovery");
            Refused(() => ManagedInstallPrototype.Install(targetRoot, third, validVersion, Digest(third)), phase + " refuses installation before recovery");
            Refused(() => ManagedInstallPrototype.GetState(targetRoot), phase + " refuses state selection before recovery");
        }
        Check(ManagedInstallPrototype.RecoverRollback(targetRoot) == hasJournal, phase + " recovery reports pending journal");
        if (phase == "journal-file-synced") Rollback(targetRoot);
        Check(ManagedInstallPrototype.GetState(targetRoot) == (target, damageCurrent ? null : source), phase + " recovery preserves intended rollback direction");
        Check(!File.Exists(journal) && !ManagedInstallPrototype.RecoverRollback(targetRoot), phase + " recovery is idempotent and clears journal");
    }
    foreach (var phase in new[] { "journal-file-synced", "journal-renamed", "journal-synced", "state-renamed", "state-synced", "journal-unlinked" }) CrashAndRecover(phase);
    CrashAndRecover("journal-synced", true);
    CrashAndRecover("state-synced", true);
    var badJournalRoot = NewRoot("bad-journal"); ManagedInstallPrototype.Create(badJournalRoot);
    var badJournalTarget = ManagedInstallPrototype.Install(badJournalRoot, first, validVersion, Digest(first));
    var badJournalSource = ManagedInstallPrototype.Install(badJournalRoot, second, validVersion, Digest(second));
    var badJournalPlan = ManagedInstallPrototype.PrepareRollback(badJournalRoot);
    ManagedInstallPrototype.RollbackPhaseForTest = phase => { if (phase == "journal-synced") throw new IOException("simulated interruption"); };
    try { Refused(() => ManagedInstallPrototype.Rollback(badJournalRoot, badJournalPlan), "interruption leaves a recoverable rollback journal"); }
    finally { ManagedInstallPrototype.RollbackPhaseForTest = null; }
    var badJournalPath = Path.Combine(badJournalRoot, ".rollback-journal.json");
    var validJournal = File.ReadAllText(badJournalPath);
    foreach (var invalid in new[] { "not-json", validJournal.Replace("\"Schema\":1", "\"Schema\":1,\"Schema\":1"), new string('x', 4097), validJournal.Replace(badJournalTarget, "../../outside") })
    {
        File.WriteAllText(badJournalPath, invalid);
        Refused(() => ManagedInstallPrototype.RecoverRollback(badJournalRoot), "invalid journal is refused");
        Check(PeekStateFixture(badJournalRoot) == (badJournalSource, badJournalTarget), "invalid journal leaves state unchanged");
        Refused(() => ManagedInstallPrototype.GetState(badJournalRoot), "invalid journal refuses state selection");
    }
    File.Delete(badJournalPath);
    var journalOutside = Path.Combine(scratch, "outside-journal"); File.WriteAllText(journalOutside, validJournal);
    File.CreateSymbolicLink(badJournalPath, journalOutside);
    Refused(() => ManagedInstallPrototype.RecoverRollback(badJournalRoot), "linked journal is refused");
    Check(File.ReadAllText(journalOutside) == validJournal, "linked journal target is untouched");
    File.Delete(badJournalPath); File.WriteAllText(badJournalPath, validJournal);
    ManagedInstallPrototype.SyncingForTest = path => { if (path == badJournalRoot) throw new IOException("simulated journal directory sync failure"); };
    try { Refused(() => ManagedInstallPrototype.RecoverRollback(badJournalRoot), "journal must be durably synced before recovery switches state"); }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    Check(PeekStateFixture(badJournalRoot) == (badJournalSource, badJournalTarget), "failed journal sync preserves source state");
    var targetFile = Path.Combine(badJournalRoot, "releases", badJournalTarget, "PitCrew", "pitcrew");
    var targetBytes = File.ReadAllBytes(targetFile); File.WriteAllText(targetFile, "damaged target");
    Refused(() => ManagedInstallPrototype.RecoverRollback(badJournalRoot), "recovery refuses a modified rollback target");
    Check(File.Exists(badJournalPath) && PeekStateFixture(badJournalRoot) == (badJournalSource, badJournalTarget), "damaged target leaves journal and state intact");
    File.WriteAllBytes(targetFile, targetBytes);
    var sourceFile = Path.Combine(badJournalRoot, "releases", badJournalSource, "PitCrew", "pitcrew");
    var sourceBytes = File.ReadAllBytes(sourceFile); File.WriteAllText(sourceFile, "damaged planned previous");
    Refused(() => ManagedInstallPrototype.RecoverRollback(badJournalRoot), "recovery conservatively refuses a damaged planned previous release");
    Check(File.Exists(badJournalPath) && PeekStateFixture(badJournalRoot) == (badJournalSource, badJournalTarget), "damaged planned previous leaves journal and state intact");
    File.WriteAllBytes(sourceFile, sourceBytes);
    var savedState = File.ReadAllBytes(Path.Combine(badJournalRoot, "state.json"));
    File.WriteAllText(Path.Combine(badJournalRoot, "state.json"), System.Text.Json.JsonSerializer.Serialize(new { Current = validVersion + "-" + Digest(third), Previous = (string?)null }));
    Refused(() => ManagedInstallPrototype.RecoverRollback(badJournalRoot), "recovery refuses a stale journal");
    Check(File.Exists(badJournalPath), "stale journal is retained for investigation");
    File.WriteAllBytes(Path.Combine(badJournalRoot, "state.json"), savedState);
    Check(ManagedInstallPrototype.RecoverRollback(badJournalRoot) && ManagedInstallPrototype.GetState(badJournalRoot) == (badJournalTarget, badJournalSource), "valid journal remains recoverable after refusals");
    var state = ManagedInstallPrototype.GetState(root);
    void Bad(string name, string file, string? hash = null, string? version = null)
    {
        Refused(() => ManagedInstallPrototype.Install(root, file, version ?? validVersion, hash ?? Digest(file)), name);
        Check(ManagedInstallPrototype.GetState(root) == state, name + " leaves current and previous intact");
        Check(!Directory.EnumerateFileSystemEntries(root, ".download-*").Any() && !Directory.EnumerateDirectories(Path.Combine(root, "releases"), ".stage-*").Any(), name + " removes temporary files");
    }
    Bad("wrong SHA-256", first, new string('0', 64));
    Bad("wrong archive for existing release", second, Digest(first));
    Bad("unsafe version", first, Digest(first), "../outside");
    Bad("missing required file", Package("incomplete", complete: false));
    Bad("manifest version mismatch", Package("bad-version", manifestVersion: "999.999.999"));
    Bad("manifest platform mismatch", Package("bad-platform", platform: "windows-x64"));
    Bad("assembly identity mismatch", Package("bad-assembly", wrongAssembly: true));
    Bad("wrong ELF architecture", Package("bad-arch", x64: false));
    Bad("parent traversal", Package("bad", t => FileEntry(t, "PitCrew/../../escape")));
    Bad("absolute path", Package("bad", t => FileEntry(t, "/tmp/pitcrew-escape")));
    Bad("foreign archive root", Package("bad", t => FileEntry(t, "other/escape")));
    Bad("backslash path", Package("bad", t => FileEntry(t, "PitCrew/..\\escape")));
    Bad("duplicate entry", Package("bad", t => FileEntry(t, "PitCrew/pitcrew")));
    Bad("symbolic link", Package("bad", t => t.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "PitCrew/link") { LinkName = "../../outside" })));
    Bad("hard link", Package("bad", t => t.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "PitCrew/link") { LinkName = "../../outside" })));
    Bad("FIFO", Package("bad", t => t.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, "PitCrew/fifo"))));
    Bad("special permission bits", Package("bad", t => t.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "PitCrew/special") { Mode = (UnixFileMode)0x800, DataStream = new MemoryStream([1]) })));
    Bad("oversized archive entry", OversizedHeader());
    var corrupt = Package("corrupt"); var corrupted = File.ReadAllBytes(corrupt); corrupted[^5] ^= 0x10; File.WriteAllBytes(corrupt, corrupted);
    Bad("corrupt gzip trailer", corrupt);
    var sourceLink = Path.Combine(scratch, "package-link"); File.CreateSymbolicLink(sourceLink, first);
    Bad("linked package source", sourceLink, Digest(first));
    Check(!File.Exists(Path.Combine(scratch, "escape")) && !Directory.EnumerateFileSystemEntries(outside).Any(), "archive attempts never write outside the managed directory");
    var orphan = Package("orphan");
    Refused(() => ManagedInstallPrototype.Install(root, orphan, validVersion, Digest(orphan), () => throw new IOException("simulated interruption")), "interruption after publishing release");
    Check(ManagedInstallPrototype.GetState(root) == state, "interrupted publish leaves the old active release");
    var recovered = ManagedInstallPrototype.Install(root, orphan, validVersion, Digest(orphan));
    Check(ManagedInstallPrototype.GetState(root) == (recovered, state.Current), "verified orphan can be resumed without deleting it");
    var interruptedSync = NewRoot("interrupted-release-sync"); ManagedInstallPrototype.Create(interruptedSync);
    var releaseDir = Path.Combine(interruptedSync, "releases"); var releaseId = validVersion + "-" + Digest(first);
    ManagedInstallPrototype.SyncingForTest = path => { if (path == releaseDir && Directory.Exists(Path.Combine(releaseDir, releaseId))) throw new IOException("simulated sync failure"); };
    try { Refused(() => ManagedInstallPrototype.Install(interruptedSync, first, validVersion, Digest(first)), "release directory sync failure"); }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    var synced = new List<string>(); ManagedInstallPrototype.SyncingForTest = synced.Add;
    try { ManagedInstallPrototype.Install(interruptedSync, first, validVersion, Digest(first)); }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    Check(synced.Contains(releaseDir) && synced.Contains(interruptedSync), "resuming an orphan resyncs releases and atomic state");
    var interruptedState = NewRoot("interrupted-state-sync"); ManagedInstallPrototype.Create(interruptedState);
    ManagedInstallPrototype.SyncingForTest = path => { if (path == interruptedState && File.Exists(Path.Combine(interruptedState, "state.json"))) throw new IOException("simulated sync failure"); };
    try { Refused(() => ManagedInstallPrototype.Install(interruptedState, first, validVersion, Digest(first)), "state directory sync failure"); }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    synced.Clear(); ManagedInstallPrototype.SyncingForTest = synced.Add;
    try { ManagedInstallPrototype.Install(interruptedState, first, validVersion, Digest(first)); }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    Check(synced.Contains(interruptedState) && synced.Contains(Path.Combine(interruptedState, "releases")), "retrying an already switched release resyncs both directories");
    var tampered = Package("tampered-orphan"); var tamperedHash = Digest(tampered);
    Refused(() => ManagedInstallPrototype.Install(root, tampered, validVersion, tamperedHash, () => throw new IOException("simulated interruption")), "second interrupted publish");
    var tamperedId = validVersion + "-" + tamperedHash;
    File.WriteAllText(Path.Combine(root, "releases", tamperedId, "PitCrew", "pitcrew"), "changed");
    Refused(() => ManagedInstallPrototype.Install(root, tampered, validVersion, tamperedHash), "tampered orphan cannot be adopted");
    Check(ManagedInstallPrototype.GetState(root).Current == recovered, "tampered orphan does not change the active release");
    var previousExe = Path.Combine(root, "releases", state.Current!, "PitCrew", "PitCrew.Linux");
    File.WriteAllBytes(previousExe, [1, 2, 3]);
    Refused(() => Rollback(root), "rollback refuses modified release contents");
    var missingRoot = NewRoot("missing-rollback"); ManagedInstallPrototype.Create(missingRoot);
    var missingFirst = ManagedInstallPrototype.Install(missingRoot, first, validVersion, Digest(first));
    ManagedInstallPrototype.Install(missingRoot, second, validVersion, Digest(second));
    var beforeMissing = File.ReadAllBytes(Path.Combine(missingRoot, "state.json"));
    Directory.Delete(Path.Combine(missingRoot, "releases", missingFirst, "PitCrew"), true);
    Refused(() => Rollback(missingRoot), "rollback refuses a missing prior release directory");
    Check(File.ReadAllBytes(Path.Combine(missingRoot, "state.json")).SequenceEqual(beforeMissing), "failed rollback does not alter the atomic state");
    var pendingRoot = NewRoot("shared-root"); File.SetUnixFileMode(pendingRoot, (UnixFileMode)0x1ff);
    Refused(() => ManagedInstallPrototype.Create(pendingRoot), "a directory writable by other users is refused");
    var sharedParent = NewRoot("shared-parent"); var nested = Path.Combine(sharedParent, "child"); Directory.CreateDirectory(nested);
    File.SetUnixFileMode(nested, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    File.SetUnixFileMode(sharedParent, (UnixFileMode)0x1ff);
    Refused(() => ManagedInstallPrototype.Create(nested), "a root beneath a writable shared parent is refused");
    Check(!Directory.EnumerateFileSystemEntries(nested).Any(), "a refused shared parent leaves the root untouched");
    var largeMarker = NewRoot("large-marker"); ManagedInstallPrototype.Create(largeMarker);
    File.WriteAllBytes(Path.Combine(largeMarker, ".pitcrew-managed"), new byte[1024 * 1024]);
    Refused(() => ManagedInstallPrototype.GetState(largeMarker), "oversized ownership marker is refused");
    var renamedRoot = NewRoot("foreign-state"); ManagedInstallPrototype.Create(renamedRoot); File.WriteAllText(Path.Combine(renamedRoot, "state.json"), "{\"Current\":\"../../outside\"}");
    Refused(() => ManagedInstallPrototype.GetState(renamedRoot), "foreign state cannot escape the managed root");
    Console.WriteLine($"{count} passed");
}
finally { Directory.Delete(scratch, true); }
