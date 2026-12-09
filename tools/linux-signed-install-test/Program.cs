using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using PitCrewSharp.Services.Desktop;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
var fixtureParent = NativeFixture.PrepareParent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
if (args.Length == 3 && args[0] == "--high-water-rollback-child")
{
    var childRoot = Path.GetFullPath(args[1]);
    if (!childRoot.StartsWith(Path.GetFullPath(fixtureParent) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
        args[2] is not ("journal-synced" or "state-renamed" or "state-synced"))
        throw new ArgumentException("Only private fixture roots and known phases are accepted");
    var plan = ManagedInstallPrototype.PrepareRollback(childRoot);
    ManagedInstallPrototype.RollbackPhaseForTest = phase => { if (phase == args[2]) Environment.Exit(73); };
    ManagedInstallPrototype.Rollback(childRoot, plan);
    throw new Exception("Requested interruption was not reached");
}
if (args.Length == 6 && args[0] == "--high-water-child")
{
    var childRoot = Path.GetFullPath(args[1]); var childArchive = Path.GetFullPath(args[2]);
    var allowed = Path.GetFullPath(fixtureParent) + Path.DirectorySeparatorChar;
    if (!childRoot.StartsWith(allowed, StringComparison.Ordinal) || !childArchive.StartsWith(allowed, StringComparison.Ordinal) ||
        args[5] is not ("normal" or "release-published" or "state-file-synced" or "state-renamed" or "state-synced"))
        throw new ArgumentException("Only private fixture paths and known phases are accepted");
    ManagedInstallPrototype.InstallPhaseForTest = phase => { if (phase == args[5]) Environment.Exit(73); };
    try { ManagedInstallPrototype.Install(childRoot, childArchive, args[3], args[4]); }
    catch (IOException) { Environment.Exit(74); }
    if (args[5] != "normal") throw new Exception("Requested interruption was not reached");
    return;
}
var scratch = NativeFixture.CreatePrivateDirectory(fixtureParent);
int passed = 0;
void Check(bool value, string name) { if (!value) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
async Task Refused(Func<Task> action, string name)
{
    try { await action(); throw new Exception("Accepted: " + name); }
    catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or OperationCanceledException)
    { Check(true, name); }
}
byte[] Package(string version, byte[] assembly, string variant = "")
{
    using var output = new MemoryStream();
    using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
    using (var tar = new TarWriter(gzip))
    {
        foreach (var name in new[] { "pitcrew", "PitCrew.Linux", "PitCrew.Linux.dll", "PitCrew.Linux.deps.json", "PitCrew.Linux.runtimeconfig.json", "libcoreclr.so", "libhostpolicy.so", "release-manifest.json" })
        {
            var data = name switch
            {
                "PitCrew.Linux.dll" => assembly,
                "PitCrew.Linux" => new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x3e, 0 },
                "release-manifest.json" => JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version }),
                _ => Encoding.UTF8.GetBytes("synthetic " + version + " " + name + variant)
            };
            using var input = new MemoryStream(data, writable: false);
            var entry = new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/" + name)
            {
                DataStream = input, ModificationTime = DateTimeOffset.UnixEpoch,
                Mode = name is "pitcrew" or "PitCrew.Linux"
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite
            };
            tar.WriteEntry(entry);
        }
    }
    return output.ToArray();
}
string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
byte[] Metadata(string version, byte[] bytes, string keyId, long expiry, long? size = null) => JsonSerializer.SerializeToUtf8Bytes(new
{ schema = 1, platform = "linux-x64", version, sha256 = Hash(bytes), size = size ?? bytes.LongLength, expires = expiry, keyId });
byte[] Sign(ECDsa key, byte[] metadata) => key.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

// This is deliberately a fixture-only composition, not a product updater. Both the verifier and
// installer are actual source; the stream, trusted keys, clock and private installation are synthetic.
async Task<string> ApplyFixture(string root, byte[] metadata, byte[] signature, IReadOnlyDictionary<string, byte[]> trustedKeys,
    Stream download, Func<DateTimeOffset> clock, Action<string>? afterVerification = null,
    Action? afterStateCheck = null, CancellationToken token = default, Action<LinuxSignedRelease>? verifiedAttempt = null)
{
    var state = ManagedInstallPrototype.GetState(root);
    var current = state.Current ?? throw new InvalidDataException("No fixture baseline");
    var dash = current.IndexOf('-');
    if (dash <= 0 || !Version.TryParse(current[..dash], out var installed)) throw new InvalidDataException("Invalid fixture state");
    // Hold immutable snapshots of the submitted metadata and caller-supplied key bytes throughout this fixture.
    var metadataSnapshot = metadata.ToArray(); var signatureSnapshot = signature.ToArray();
    var pinned = trustedKeys.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray(), StringComparer.Ordinal);
    var verified = LinuxSignedRelease.VerifyMetadata(metadataSnapshot, signatureSnapshot, pinned, clock(), installed)
        ?? throw new InvalidDataException("Signature or release identity rejected");
    if (verified.Size > ManagedInstallPrototype.MaxPackage)
        throw new InvalidDataException("Signed package exceeds fixture resource limit");
    var staged = Path.Combine(scratch, "download-" + Guid.NewGuid().ToString("N"));
    try
    {
        await using (var output = new FileStream(staged, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
            Share = FileShare.None, Options = FileOptions.Asynchronous,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
        {
            byte[] buffer = new byte[81920]; long total = 0;
            while (true)
            {
                int read = await download.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, verified.Size + 1 - total)), token);
                if (read == 0) break;
                total += read;
                if (total > verified.Size) throw new InvalidDataException("Download exceeds signed size");
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (total != verified.Size) throw new InvalidDataException("Download is incomplete");
            await output.FlushAsync(token); output.Flush(true);
        }
        await using (var file = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
            if (!await LinuxSignedRelease.VerifyPackageAsync(verified, file, token)) throw new InvalidDataException("Signed package digest differs");
        afterVerification?.Invoke(staged);
        // Expiry is checked again after the staged download; a switched fixture baseline is refused.
        var reverified = LinuxSignedRelease.VerifyMetadata(metadataSnapshot, signatureSnapshot, pinned, clock(), installed);
        if (reverified == null || ManagedInstallPrototype.GetState(root).Current != current)
            throw new InvalidDataException("Expired or stale fixture release");
        afterStateCheck?.Invoke(); // Fixture-only: expose the gap before Install acquires its separate lock.
        token.ThrowIfCancellationRequested();
        // A receipt is issued only after both metadata and downloaded package were verified.
        verifiedAttempt?.Invoke(reverified);
        // The expected-current comparison is repeated inside Install's lock before any switch.
        // The fixture's installer hashes and extracts the same sealed memfd; this is not product integration.
        return ManagedInstallPrototype.Install(root, staged, verified.Version.ToString(3), verified.Sha256, expectedCurrent: current);
    }
    finally { if (File.Exists(staged) || new FileInfo(staged).LinkTarget != null) File.Delete(staged); }
}

// The caller retains this previously authenticated in-memory descriptor only for an uncertain
// attempt. It does not establish persistent receipt authenticity across process restarts.
bool ConfirmFixture(string root, LinuxSignedRelease verifiedAttempt, Action? beforeLock = null, Action? afterMatch = null) =>
    ManagedInstallPrototype.TryConfirmCurrent(root, verifiedAttempt.Version.ToString(3), verifiedAttempt.Sha256, beforeLock, afterMatch);

try
{
    var hostileHome = Path.Combine(scratch, "hostile-home"); var hostileCache = Path.Combine(hostileHome, ".cache");
    var foreignDirectory = Path.Combine(scratch, "foreign-directory");
    Directory.CreateDirectory(hostileCache); Directory.CreateDirectory(foreignDirectory);
    var sentinel = Path.Combine(foreignDirectory, "keep"); File.WriteAllText(sentinel, "original");
    var hostileParent = Path.Combine(hostileCache, "pitcrew-signed-install-test");
    Directory.CreateSymbolicLink(hostileParent, foreignDirectory);
    await Refused(() => { NativeFixture.PrepareParent(hostileHome); return Task.CompletedTask; }, "a linked fixture parent is refused");
    Check(File.ReadAllText(sentinel) == "original" && Directory.EnumerateFileSystemEntries(foreignDirectory).Count() == 1,
        "linked parent contents are neither adopted nor modified");
    Directory.Delete(hostileParent); Directory.CreateDirectory(hostileParent);
    File.SetUnixFileMode(hostileParent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
    var originalMode = File.GetUnixFileMode(hostileParent); var existing = Path.Combine(hostileParent, "existing"); File.WriteAllText(existing, "keep");
    await Refused(() => { NativeFixture.PrepareParent(hostileHome); return Task.CompletedTask; }, "a non-private existing fixture parent is refused");
    Check(File.GetUnixFileMode(hostileParent) == originalMode && File.ReadAllText(existing) == "keep", "existing parent permissions and files stay unchanged");

    var root = Path.Combine(scratch, "installation"); Directory.CreateDirectory(root);
    File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    ManagedInstallPrototype.Create(root);
    var baselineAssembly = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "baseline-fixture.dll"));
    var candidateAssembly = File.ReadAllBytes(Assembly.GetExecutingAssembly().Location);
    var baseline = Package("0.0.1", baselineAssembly); var candidate = Package("0.0.2", candidateAssembly);
    Check(candidate.SequenceEqual(Package("0.0.2", candidateAssembly)), "synthetic package bytes are deterministic within the fixture");
    Console.WriteLine("Synthetic archive SHA-256: baseline=" + Hash(baseline) + " candidate=" + Hash(candidate));
    var baselinePath = Path.Combine(scratch, "baseline.tar.gz"); File.WriteAllBytes(baselinePath, baseline);
    var baselineId = ManagedInstallPrototype.Install(root, baselinePath, "0.0.1", Hash(baseline));
    Check(ManagedInstallPrototype.GetState(root) == (baselineId, null), "synthetic baseline is installed in a private throwaway root");

    using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var key = signer.ExportSubjectPublicKeyInfo(); var keyId = Hash(key);
    var keys = new Dictionary<string, byte[]> { [keyId] = key };
    var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    var metadata = Metadata("0.0.2", candidate, keyId, now.AddMinutes(1).ToUnixTimeSeconds());
    var signature = Sign(signer, metadata);
    bool Unchanged() => ManagedInstallPrototype.GetState(root) == (baselineId, null) &&
        Directory.EnumerateDirectories(Path.Combine(root, "releases")).Count() == 1 &&
        !Directory.EnumerateFiles(scratch, "download-*").Any();
    async Task<string> Apply(byte[] meta, byte[] sig, Stream bytes, IReadOnlyDictionary<string, byte[]>? k = null,
        Func<DateTimeOffset>? time = null, Action<string>? after = null, CancellationToken token = default) =>
        await ApplyFixture(root, meta, sig, k ?? keys, bytes, time ?? (() => now), after, token: token);

    using (var neverRead = new CountingStream(candidate))
    {
        await Refused(async () => await Apply(metadata, Sign(attacker, metadata), neverRead), "untrusted signature is rejected before package bytes are read");
        Check(neverRead.BytesRead == 0 && Unchanged(), "signature failure leaves installation and staging unchanged");
    }
    using (var neverRead = new CountingStream(candidate))
    {
        await Refused(async () => await Apply(metadata, signature, neverRead, new Dictionary<string, byte[]>()), "missing public key is rejected");
        Check(neverRead.BytesRead == 0 && Unchanged(), "no trusted key cannot consume or stage a package");
    }
    var largeMetadata = Metadata("0.0.2", candidate, keyId, now.AddMinutes(1).ToUnixTimeSeconds(), ManagedInstallPrototype.MaxPackage + 1);
    var largeSignature = Sign(signer, largeMetadata);
    Check(LinuxSignedRelease.VerifyMetadata(largeMetadata, largeSignature, keys, now, new Version(0, 0, 1)) != null,
        "oversized synthetic metadata has an otherwise valid signature and identity");
    using (var neverRead = new CountingStream(candidate))
    {
        await Refused(async () => await Apply(largeMetadata, largeSignature, neverRead), "signed size above fixture limit is rejected before staging");
        Check(neverRead.BytesRead == 0 && Unchanged(), "oversized signed metadata consumes no download bytes or staging");
    }
    var changedMetadata = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(metadata).Replace("0.0.2", "0.0.3", StringComparison.Ordinal));
    using (var input = new CountingStream(candidate))
    {
        await Refused(async () => await Apply(changedMetadata, signature, input), "modified metadata cannot reuse a valid signature");
        Check(input.BytesRead == 0 && Unchanged(), "metadata manipulation leaves the old installation untouched");
    }
    using (var input = new MemoryStream(candidate, writable: false))
    {
        await Refused(async () => await Apply(metadata, signature, input, time: () => now.AddMinutes(1)), "expired metadata is refused before download");
        Check(input.Position == 0 && Unchanged(), "expired release leaves the previous installation intact");
    }
    int clockCalls = 0;
    using (var input = new MemoryStream(candidate, writable: false))
    {
        await Refused(async () => await Apply(metadata, signature, input, time: () => ++clockCalls == 1 ? now : now.AddMinutes(1)),
            "metadata expiring during download is rejected before install");
        Check(clockCalls == 2 && Unchanged(), "expired staged download is deleted");
    }
    var modified = candidate.ToArray(); modified[modified.Length / 2] ^= 1;
    using (var input = new MemoryStream(modified, writable: false))
    {
        await Refused(async () => await Apply(metadata, signature, input), "same-size package modification is rejected");
        Check(Unchanged(), "digest failure leaves the previous installation intact");
    }
    using (var input = new MemoryStream(candidate[..^1], writable: false))
    {
        await Refused(async () => await Apply(metadata, signature, input), "truncated download is rejected");
        Check(Unchanged(), "truncated staging is removed");
    }
    using (var input = new CountingStream([.. candidate, .. new byte[4096]]))
    {
        await Refused(async () => await Apply(metadata, signature, input), "download larger than signed length is rejected");
        Check(input.BytesRead == candidate.Length + 1 && Unchanged(), "oversized download is bounded and leaves no staged file");
    }
    using (var input = new MemoryStream(candidate, writable: false))
    {
        await Refused(async () => await Apply(metadata, signature, input, after: path => File.WriteAllBytes(path, modified)),
            "changing the staged package after verification is rejected by the installer's second hash");
        Check(Unchanged(), "staged-file modification between the two checks leaves the installation untouched");
    }
    using (var input = new MemoryStream(candidate, writable: false))
    {
        await Refused(async () => await Apply(metadata, signature, input, after: path =>
        {
            var replacement = path + ".replacement";
            File.WriteAllBytes(replacement, modified); File.Move(replacement, path, overwrite: true);
        }), "replacing the staged package after verification is rejected by the installer's second hash");
        Check(Unchanged(), "staged-file replacement between the two checks leaves the installation untouched");
    }
    var foreign = Path.Combine(scratch, "foreign-sentinel"); File.WriteAllText(foreign, "keep");
    using (var input = new MemoryStream(candidate, writable: false))
    {
        await Refused(async () => await Apply(metadata, signature, input, after: path =>
        { File.Delete(path); File.CreateSymbolicLink(path, foreign); }), "a staged package replaced with a symlink is refused");
        Check(File.ReadAllText(foreign) == "keep" && Unchanged(), "refused symlink leaves foreign data untouched");
    }
    var badTar = Encoding.UTF8.GetBytes("signed but not a tar file"); var badMeta = Metadata("0.0.2", badTar, keyId, now.AddMinutes(1).ToUnixTimeSeconds());
    using (var input = new MemoryStream(badTar, writable: false))
    {
        await Refused(async () => await Apply(badMeta, Sign(signer, badMeta), input), "a signed invalid archive is not installed");
        Check(Unchanged(), "archive validation failure preserves the baseline");
    }
    using (var stopped = new CancellationTokenSource())
    using (var input = new MemoryStream(candidate, writable: false))
    {
        stopped.Cancel();
        await Refused(async () => await Apply(metadata, signature, input, token: stopped.Token), "cancelled download is rejected");
        Check(Unchanged(), "cancellation does not replace the baseline");
    }
    // Force a newer signed release between the caller's early state check and the installer's lock.
    var raceRoot = Path.Combine(scratch, "concurrent-race"); Directory.CreateDirectory(raceRoot);
    File.SetUnixFileMode(raceRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    ManagedInstallPrototype.Create(raceRoot);
    var raceBaseline = ManagedInstallPrototype.Install(raceRoot, baselinePath, "0.0.1", Hash(baseline));
    var futureAssembly = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "future-fixture.dll"));
    var future = Package("0.0.3", futureAssembly);
    var futureMetadata = Metadata("0.0.3", future, keyId, now.AddMinutes(1).ToUnixTimeSeconds());
    var futureSignature = Sign(signer, futureMetadata);
    var futurePath = Path.Combine(scratch, "future.tar.gz"); File.WriteAllBytes(futurePath, future);
    var candidatePath = Path.Combine(scratch, "candidate.tar.gz"); File.WriteAllBytes(candidatePath, candidate);
    string ProtectedRoot(string name)
    {
        var path = Path.Combine(scratch, name); Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ManagedInstallPrototype.Create(path, protectHighWater: true);
        return path;
    }
    string? HighWater(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "state.json")));
        return doc.RootElement.GetProperty("HighWater").GetString();
    }
    int Child(string path, string archive, string version, string digest, string phase)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var arg in new[] { Assembly.GetExecutingAssembly().Location, "--high-water-child", path, archive, version, digest, phase }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new Exception("Cannot start fixture child");
        if (!process.WaitForExit(30000)) { process.Kill(true); throw new Exception("Fixture child timed out"); }
        return process.ExitCode;
    }
    var protectedRoot = ProtectedRoot("protected");
    var legacyEmpty = Path.Combine(scratch, "legacy-empty"); Directory.CreateDirectory(legacyEmpty);
    File.SetUnixFileMode(legacyEmpty, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    ManagedInstallPrototype.Create(legacyEmpty);
    var legacyMarker = Path.Combine(legacyEmpty, ".pitcrew-managed"); var oldMarker = File.ReadAllBytes(legacyMarker);
    await Refused(() => { ManagedInstallPrototype.Create(legacyEmpty, protectHighWater: true); return Task.CompletedTask; },
        "empty v1 fixture is not silently migrated to v2");
    Check(File.ReadAllBytes(legacyMarker).SequenceEqual(oldMarker) && !File.Exists(Path.Combine(legacyEmpty, "state.json")),
        "empty v1 marker and absent state are unchanged");
    var legacyStatePath = Path.Combine(root, "state.json"); var legacyState = File.ReadAllBytes(legacyStatePath);
    var legacyRootMarker = File.ReadAllBytes(Path.Combine(root, ".pitcrew-managed"));
    await Refused(() => { ManagedInstallPrototype.Create(root, protectHighWater: true); return Task.CompletedTask; },
        "installed v1 fixture is not silently migrated to v2");
    Check(File.ReadAllBytes(legacyStatePath).SequenceEqual(legacyState) && File.ReadAllBytes(Path.Combine(root, ".pitcrew-managed")).SequenceEqual(legacyRootMarker),
        "installed v1 marker and state remain byte-identical");
    Check(ManagedInstallPrototype.GetState(protectedRoot) == (null, null) && HighWater(protectedRoot) == null,
        "protected fixture has an explicit empty initial state");
    var partialBootstrap = Path.Combine(scratch, "partial-protected-bootstrap"); Directory.CreateDirectory(partialBootstrap);
    File.SetUnixFileMode(partialBootstrap, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var partialState = Path.Combine(partialBootstrap, "state.json"); File.WriteAllText(partialState, "partial bootstrap sentinel");
    await Refused(() => { ManagedInstallPrototype.Create(partialBootstrap, protectHighWater: true); return Task.CompletedTask; },
        "a pre-marker interrupted bootstrap is not adopted");
    Check(File.ReadAllText(partialState) == "partial bootstrap sentinel", "pre-marker data remains untouched");
    var markerBootstrap = Path.Combine(scratch, "marker-protected-bootstrap"); Directory.CreateDirectory(markerBootstrap);
    File.SetUnixFileMode(markerBootstrap, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    await Refused(() => { ManagedInstallPrototype.Create(markerBootstrap, () => throw new IOException("simulated interruption"), protectHighWater: true); return Task.CompletedTask; },
        "bootstrap interruption after protected marker is surfaced");
    ManagedInstallPrototype.Create(markerBootstrap, protectHighWater: true);
    Check(ManagedInstallPrototype.GetState(markerBootstrap) == (null, null), "complete empty protected state resumes after marker interruption");
    var protectedBaseline = ManagedInstallPrototype.Install(protectedRoot, baselinePath, "0.0.1", Hash(baseline));
    using (var heldLock = new FileStream(Path.Combine(protectedRoot, ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Check(Child(protectedRoot, futurePath, "0.0.3", Hash(future), "normal") == 74,
            "a separate process cannot switch while the installation lock is held");
    Check(ManagedInstallPrototype.GetState(protectedRoot).Current == protectedBaseline && HighWater(protectedRoot) == protectedBaseline,
        "lock contention leaves protected state unchanged");
    string protectedFuture;
    using (var input = new MemoryStream(future, writable: false))
        protectedFuture = await ApplyFixture(protectedRoot, futureMetadata, futureSignature, keys, input, () => now);
    Check(HighWater(protectedRoot) == protectedFuture, "signed update records current and high-water together");
    ManagedInstallPrototype.Rollback(protectedRoot, ManagedInstallPrototype.PrepareRollback(protectedRoot));
    Check(ManagedInstallPrototype.GetState(protectedRoot) == (protectedBaseline, protectedFuture) && HighWater(protectedRoot) == protectedFuture,
        "explicit rollback preserves the highest release identity");
    using (var input = new MemoryStream(candidate, writable: false))
        await Refused(async () => await ApplyFixture(protectedRoot, metadata, signature, keys, input, () => now), "signed downgrade after rollback is refused");
    Check(Child(protectedRoot, candidatePath, "0.0.2", Hash(candidate), "normal") == 74 && HighWater(protectedRoot) == protectedFuture,
        "a restarted process refuses the downgrade and retains high-water");
    var conflictingFuture = Package("0.0.3", futureAssembly, " alternative");
    var conflictingMetadata = Metadata("0.0.3", conflictingFuture, keyId, now.AddMinutes(1).ToUnixTimeSeconds());
    var alternativeRoot = Path.Combine(scratch, "unprotected-alternative"); Directory.CreateDirectory(alternativeRoot);
    File.SetUnixFileMode(alternativeRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    ManagedInstallPrototype.Create(alternativeRoot);
    ManagedInstallPrototype.Install(alternativeRoot, baselinePath, "0.0.1", Hash(baseline));
    using (var input = new MemoryStream(conflictingFuture, writable: false))
        Check(await ApplyFixture(alternativeRoot, conflictingMetadata, Sign(signer, conflictingMetadata), keys, input, () => now) == "0.0.3-" + Hash(conflictingFuture),
            "alternative signed same-version archive is otherwise valid and installable");
    using (var input = new MemoryStream(conflictingFuture, writable: false))
        await Refused(async () => await ApplyFixture(protectedRoot, conflictingMetadata, Sign(signer, conflictingMetadata), keys, input, () => now),
            "same highest version with another signed digest is refused");
    var conflictingPath = Path.Combine(scratch, "conflicting.tar.gz"); File.WriteAllBytes(conflictingPath, conflictingFuture);
    Check(Child(protectedRoot, conflictingPath, "0.0.3", Hash(conflictingFuture), "normal") == 74,
        "a restarted process refuses the highest version with a different digest");
    Check(ManagedInstallPrototype.GetState(protectedRoot).Current == protectedBaseline && HighWater(protectedRoot) == protectedFuture,
        "refusals do not change protected state");
    using (var input = new MemoryStream(future, writable: false))
        Check(await ApplyFixture(protectedRoot, futureMetadata, futureSignature, keys, input, () => now) == protectedFuture,
            "the exact highest signed release can be restored after explicit rollback");
    var protectedStatePath = Path.Combine(protectedRoot, "state.json");
    var savedProtectedState = File.ReadAllBytes(protectedStatePath);
    File.Delete(protectedStatePath);
    await Refused(() => { ManagedInstallPrototype.GetState(protectedRoot); return Task.CompletedTask; }, "missing protected state fails closed");
    await Refused(() => { ManagedInstallPrototype.RecoverRollback(protectedRoot); return Task.CompletedTask; }, "recovery refuses missing protected state");
    await Refused(() => { ManagedInstallPrototype.PrepareRollback(protectedRoot); return Task.CompletedTask; }, "rollback refuses missing protected state");
    await Refused(() => { ManagedInstallPrototype.Install(protectedRoot, futurePath, "0.0.3", Hash(future)); return Task.CompletedTask; }, "install refuses missing protected state");
    foreach (var invalid in new[] { "{}", "{\"Current\":null,\"Previous\":null}", "{\"Current\":null,\"Previous\":null,\"HighWater\":null,\"HighWater\":null}" })
    {
        File.WriteAllText(protectedStatePath, invalid);
        await Refused(() => { ManagedInstallPrototype.GetState(protectedRoot); return Task.CompletedTask; }, "malformed protected state fails closed");
    }
    File.WriteAllBytes(protectedStatePath, savedProtectedState);
    foreach (var phase in new[] { "release-published", "state-file-synced", "state-renamed", "state-synced" })
    {
        var crashRoot = ProtectedRoot("protected-crash-" + phase);
        var old = ManagedInstallPrototype.Install(crashRoot, baselinePath, "0.0.1", Hash(baseline));
        Check(Child(crashRoot, futurePath, "0.0.3", Hash(future), phase) == 73, phase + " child stopped at requested protected install phase");
        var expected = phase is "release-published" or "state-file-synced" ? old : protectedFuture;
        Check(ManagedInstallPrototype.GetState(crashRoot).Current == expected && HighWater(crashRoot) == expected,
            phase + " retains matching current and high-water");
        Check(Child(crashRoot, futurePath, "0.0.3", Hash(future), "normal") == 0 && HighWater(crashRoot) == protectedFuture,
            phase + " retry finishes or reconciles the highest release");
        Check(Child(crashRoot, candidatePath, "0.0.2", Hash(candidate), "normal") == 74,
            phase + " subsequent restarted downgrade is refused");
    }
    foreach (var phase in new[] { "journal-synced", "state-renamed", "state-synced" })
    {
        var crashRoot = ProtectedRoot("protected-rollback-" + phase);
        var old = ManagedInstallPrototype.Install(crashRoot, baselinePath, "0.0.1", Hash(baseline));
        ManagedInstallPrototype.Install(crashRoot, futurePath, "0.0.3", Hash(future));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var arg in new[] { Assembly.GetExecutingAssembly().Location, "--high-water-rollback-child", crashRoot, phase }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new Exception("Cannot start rollback fixture child");
        if (!child.WaitForExit(30000)) { child.Kill(true); throw new Exception("Rollback fixture timed out"); }
        Check(child.ExitCode == 73, phase + " rollback child stopped at requested phase");
        await Refused(() => { ManagedInstallPrototype.GetState(crashRoot); return Task.CompletedTask; }, phase + " pending rollback is not startable");
        Check(ManagedInstallPrototype.RecoverRollback(crashRoot) && ManagedInstallPrototype.GetState(crashRoot).Current == old &&
              HighWater(crashRoot) == protectedFuture, phase + " rollback recovery retains high-water");
        Check(Child(crashRoot, candidatePath, "0.0.2", Hash(candidate), "normal") == 74,
            phase + " rollback recovery still rejects a restarted downgrade");
    }
    var syncRoot = ProtectedRoot("protected-sync-error");
    ManagedInstallPrototype.Install(syncRoot, baselinePath, "0.0.1", Hash(baseline));
    LinuxSignedRelease? receipt = null;
    ManagedInstallPrototype.SyncingForTest = path =>
    {
        if (path == syncRoot && HighWater(syncRoot) == protectedFuture) throw new IOException("simulated state directory fsync failure");
    };
    try
    {
        using var input = new MemoryStream(future, writable: false);
        await Refused(async () => await ApplyFixture(syncRoot, futureMetadata, futureSignature, keys, input, () => now,
                verifiedAttempt: verified => receipt = verified),
            "directory fsync failure after state rename is surfaced");
    }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    Check(ManagedInstallPrototype.GetState(syncRoot).Current == protectedFuture && HighWater(syncRoot) == protectedFuture,
        "uncertain switch exposes matching current and high-water");
    Check(receipt != null && ConfirmFixture(syncRoot, receipt), "authenticated attempt is confirmed after an uncertain state rename");
    await Refused(() => { ConfirmFixture(root, receipt!); return Task.CompletedTask; }, "unprotected v1 root cannot confirm an attempt");
    Check(!ConfirmFixture(markerBootstrap, receipt!), "empty protected root cannot confirm an attempt");
    Check(Child(syncRoot, futurePath, "0.0.3", Hash(future), "normal") == 0 && HighWater(syncRoot) == protectedFuture,
        "retry after uncertain switch re-syncs the exact highest release");
    async Task<LinuxSignedRelease> Receipt(byte[] meta, byte[] sig, byte[] bytes, Version baselineVersion)
    {
        var release = LinuxSignedRelease.VerifyMetadata(meta, sig, keys, now, baselineVersion) ?? throw new Exception("Invalid fixture receipt metadata");
        using var input = new MemoryStream(bytes, writable: false);
        if (!await LinuxSignedRelease.VerifyPackageAsync(release, input)) throw new Exception("Invalid fixture receipt package");
        return release;
    }
    var priorReceipt = await Receipt(metadata, signature, candidate, new Version(0, 0, 1));
    var otherHashReceipt = await Receipt(conflictingMetadata, Sign(signer, conflictingMetadata), conflictingFuture, new Version(0, 0, 1));
    Check(!ConfirmFixture(syncRoot, priorReceipt) && !ConfirmFixture(syncRoot, otherHashReceipt),
        "different version and same version with another digest are not confirmed");
    Check(!ConfirmFixture(syncRoot, receipt!, beforeLock: () => ManagedInstallPrototype.Rollback(syncRoot, ManagedInstallPrototype.PrepareRollback(syncRoot))),
        "a rollback before lock acquisition prevents a stale confirmation");
    var baselineMetadata = Metadata("0.0.1", baseline, keyId, now.AddMinutes(1).ToUnixTimeSeconds());
    var baselineReceipt = await Receipt(baselineMetadata, Sign(signer, baselineMetadata), baseline, new Version(0, 0, 0));
    Check(!ConfirmFixture(syncRoot, baselineReceipt), "current identity is not confirmed when it differs from high-water");
    using (var input = new MemoryStream(future, writable: false))
        await ApplyFixture(syncRoot, futureMetadata, futureSignature, keys, input, () => now);
    Check(ConfirmFixture(syncRoot, receipt!, afterMatch: () =>
        Check(Child(syncRoot, futurePath, "0.0.3", Hash(future), "normal") == 74,
            "another process cannot install while confirmation holds the lock")),
        "confirmation succeeds after lock-protected validation and sync");
    var activeFile = Path.Combine(syncRoot, "releases", protectedFuture, "PitCrew", "pitcrew");
    var activeBytes = File.ReadAllBytes(activeFile);
    File.WriteAllText(activeFile, "changed after install");
    await Refused(() => { ConfirmFixture(syncRoot, receipt!); return Task.CompletedTask; }, "changed active release is not confirmed");
    File.WriteAllBytes(activeFile, activeBytes);
    File.Delete(activeFile);
    await Refused(() => { ConfirmFixture(syncRoot, receipt!); return Task.CompletedTask; }, "missing active file is not confirmed");
    File.WriteAllBytes(activeFile, activeBytes);
    File.SetUnixFileMode(activeFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    ManagedInstallPrototype.SyncingForTest = path => { if (path == Path.Combine(syncRoot, "releases")) throw new IOException("simulated reconciliation fsync failure"); };
    try { await Refused(() => { ConfirmFixture(syncRoot, receipt!); return Task.CompletedTask; }, "confirmation fails closed when directory sync fails"); }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    int syncCount = 0;
    ManagedInstallPrototype.SyncingForTest = path => { if (path == syncRoot && ++syncCount == 2) throw new IOException("simulated final root sync failure"); };
    try { await Refused(() => { ConfirmFixture(syncRoot, receipt!); return Task.CompletedTask; }, "confirmation refuses a final root fsync failure"); }
    finally { ManagedInstallPrototype.SyncingForTest = null; }
    ManagedInstallPrototype.RollbackPhaseForTest = phase => { if (phase == "journal-synced") throw new IOException("simulated interruption"); };
    try { await Refused(() => { ManagedInstallPrototype.Rollback(syncRoot, ManagedInstallPrototype.PrepareRollback(syncRoot)); return Task.CompletedTask; }, "rollback interruption leaves a pending journal"); }
    finally { ManagedInstallPrototype.RollbackPhaseForTest = null; }
    await Refused(() => { ConfirmFixture(syncRoot, receipt!); return Task.CompletedTask; }, "pending rollback journal prevents confirmation");
    Check(ManagedInstallPrototype.RecoverRollback(syncRoot) && !ConfirmFixture(syncRoot, receipt!),
        "after rollback recovery the formerly active attempt is no longer confirmed");
    var beforeRoot = ProtectedRoot("protected-before-rename");
    ManagedInstallPrototype.Install(beforeRoot, baselinePath, "0.0.1", Hash(baseline));
    LinuxSignedRelease? beforeReceipt = null;
    ManagedInstallPrototype.InstallPhaseForTest = phase => { if (phase == "state-file-synced") throw new IOException("simulated pre-rename failure"); };
    try
    {
        using var input = new MemoryStream(future, writable: false);
        await Refused(async () => await ApplyFixture(beforeRoot, futureMetadata, futureSignature, keys, input, () => now,
            verifiedAttempt: verified => beforeReceipt = verified), "failure before state rename is surfaced");
    }
    finally { ManagedInstallPrototype.InstallPhaseForTest = null; }
    Check(beforeReceipt != null && !ConfirmFixture(beforeRoot, beforeReceipt), "pre-rename failure does not confirm the unpublished state");
    string? futureId = null;
    using (var input = new MemoryStream(candidate, writable: false))
    {
        await Refused(async () => await ApplyFixture(raceRoot, metadata, signature, keys, input, () => now,
            afterStateCheck: () =>
            {
                using var futureInput = new MemoryStream(future, writable: false);
                futureId = ApplyFixture(raceRoot, futureMetadata, futureSignature, keys, futureInput, () => now).GetAwaiter().GetResult();
            }), "an older verified candidate is refused after a newer signed release switches the fixture");
        Check(futureId != null && futureId.StartsWith("0.0.3-", StringComparison.Ordinal) &&
              ManagedInstallPrototype.GetState(raceRoot) == (futureId, raceBaseline),
            "the newer signed release remains current after the stale candidate is rejected");
    }
    using (var input = new MemoryStream(candidate, writable: false))
    {
        var next = await Apply(metadata, signature, input);
        Check(ManagedInstallPrototype.GetState(root) == (next, baselineId) && next == "0.0.2-" + Hash(candidate),
            "signed exact package switches the fixture while preserving the previous release");
    }
    using (var input = new CountingStream(candidate))
    {
        await Refused(async () => await Apply(metadata, signature, input), "same-version signed replay is rejected");
        Check(input.BytesRead == 0, "same-version replay never reads package bytes");
    }
    Console.WriteLine($"{passed} checks passed; no real key, network, launcher or installation used.");
}
finally { Directory.Delete(scratch, true); }

sealed class CountingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
{
    public int BytesRead { get; private set; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int count = await base.ReadAsync(buffer, cancellationToken);
        BytesRead += count; return count;
    }
}

static class NativeFixture
{
    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int Mkdir(string path, uint mode);
    internal static string PrepareParent(string home)
    {
        var parent = Path.GetFullPath(Path.Combine(home, ".cache", "pitcrew-signed-install-test"));
        for (var directory = new DirectoryInfo(parent); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The fixture path may not traverse a symbolic link");
            if (directory.Exists && (File.GetUnixFileMode(directory.FullName) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new IOException("The fixture path may not traverse a shared writable directory");
        }
        var existed = Directory.Exists(parent);
        Directory.CreateDirectory(parent);
        if (!existed) File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else if ((File.GetUnixFileMode(parent) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("The existing fixture parent must already be private");
        return parent;
    }
    internal static string CreatePrivateDirectory(string parent)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            if (Mkdir(path, 0x1c0) == 0) return path; // 0700, exclusive, no adoption of existing files.
            var error = Marshal.GetLastWin32Error();
            if (error != 17) throw new IOException("Cannot create private fixture directory", new System.ComponentModel.Win32Exception(error));
        }
        throw new IOException("Cannot allocate a unique fixture directory");
    }
}
