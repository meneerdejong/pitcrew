using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services.Desktop;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
var parent = FixtureIO.PrepareParent();
const long TestNow = 1_800_000_000;

if (args.Length > 0)
{
    // Child processes accept only generated GUID names under the private fixture parent.
    try
    {
        if (args.Length == 4 && args[0] == "--commit" && args[3] is "before-link" or "after-link" or "after-sync")
        {
            var scratchRoot = FixtureIO.ChildScratch(parent, args[1]);
            var handoff = FixtureIO.ChildPath(Path.Combine(scratchRoot, "handoffs"), args[2]);
            FixtureIO.Commit(handoff, args[3]);
            throw new InvalidOperationException("Requested interruption was not reached");
        }
        if (args.Length == 7 && args[0] == "--consume" && args[4] is "fresh" or "expired" &&
            args[5] is "trusted" or "revoked" && args[6] is "normal" or "barrier" or "sync-error")
        {
            var scratchRoot = FixtureIO.ChildScratch(parent, args[1]);
            var handoff = FixtureIO.ChildPath(Path.Combine(scratchRoot, "handoffs"), args[2]);
            var installation = FixtureIO.ChildPath(Path.Combine(scratchRoot, "installations"), args[3]);
            if (!FixtureIO.Read(Path.Combine(handoff, "committed"), 128).SequenceEqual(FixtureIO.Committed))
                throw new InvalidDataException("Handoff is not committed");
            var metadata = FixtureIO.Read(Path.Combine(handoff, "metadata.bin"), LinuxSignedRelease.MaximumMetadataBytes);
            var signature = FixtureIO.Read(Path.Combine(handoff, "signature.bin"), 64);
            var publicKey = FixtureIO.Read(Path.Combine(scratchRoot, "trusted-public.der"), 1024);
            var keyId = Convert.ToHexStringLower(SHA256.HashData(publicKey));
            var keys = args[5] == "trusted" ? new Dictionary<string, byte[]> { [keyId] = publicKey } : new Dictionary<string, byte[]>();
            var state = ManagedInstallPrototype.GetState(installation);
            var current = state.Current ?? throw new InvalidDataException("Missing fixture baseline");
            var version = Version.Parse(current[..current.IndexOf('-')]);
            var now = DateTimeOffset.FromUnixTimeSeconds(args[4] == "fresh" ? TestNow : TestNow + 3600);
            var verified = LinuxSignedRelease.VerifyMetadata(metadata, signature, keys, now, version)
                ?? throw new InvalidDataException("Signed metadata rejected");
            var package = Path.Combine(handoff, $"PitCrew-{verified.Version.ToString(3)}-linux-x64.tar.gz");
            if (new FileInfo(package).LinkTarget != null) throw new InvalidDataException("Linked package rejected");
            await using (var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read))
                if (!await LinuxSignedRelease.VerifyPackageAsync(verified, stream)) throw new InvalidDataException("Package does not match signature");
            if (LinuxSignedRelease.VerifyMetadata(metadata, signature, keys, now, version) == null)
                throw new InvalidDataException("Signed metadata no longer valid");
            // Reconcile an observed post-link/unknown outcome before consuming. A sync failure
            // remains unconfirmed, even when the marker and signed bytes happen to be visible.
            if (args[6] == "sync-error") throw new IOException("Simulated handoff directory sync failure");
            FixtureIO.Sync(handoff);
            if (args[6] == "barrier")
            {
                var control = Path.Combine(scratchRoot, "control");
                FixtureIO.Write(Path.Combine(control, "ready-" + Environment.ProcessId), "ready"u8.ToArray());
                var until = DateTime.UtcNow.AddSeconds(10);
                while (!File.Exists(Path.Combine(control, "release")) && DateTime.UtcNow < until) await Task.Delay(10);
                if (!File.Exists(Path.Combine(control, "release"))) throw new IOException("Fixture barrier timeout");
            }
            // Prototype acquires its own lock, repeats the expected-current check and hashes the
            // exact sealed memfd used for extraction. It does not revalidate trust/expiry under
            // that lock, so this fixture does not claim that future product requirement is solved.
            var id = ManagedInstallPrototype.Install(installation, package, verified.Version.ToString(3), verified.Sha256, expectedCurrent: current);
            Console.WriteLine("CHILD_APPLIED " + id); return;
        }
        throw new ArgumentException("Invalid fixture command");
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
    { Console.WriteLine("CHILD_REFUSED " + error.GetType().Name); Environment.ExitCode = 74; return; }
}

var scratch = FixtureIO.NewDirectory(parent); FixtureIO.MarkScratch(scratch);
Directory.CreateDirectory(Path.Combine(scratch, "handoffs"));
Directory.CreateDirectory(Path.Combine(scratch, "installations"));
Directory.CreateDirectory(Path.Combine(scratch, "control"));
foreach (var name in new[] { "handoffs", "installations", "control" })
    File.SetUnixFileMode(Path.Combine(scratch, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
FixtureIO.Sync(scratch);
int checks = 0;
void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); checks++; }
byte[] Package(string version, byte[] assembly)
{
    using var output = new MemoryStream();
    using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
    using (var tar = new TarWriter(gzip))
        foreach (var name in new[] { "pitcrew", "PitCrew.Linux", "PitCrew.Linux.dll", "PitCrew.Linux.deps.json", "PitCrew.Linux.runtimeconfig.json", "libcoreclr.so", "libhostpolicy.so", "release-manifest.json" })
        {
            var data = name switch
            {
                "PitCrew.Linux.dll" => assembly,
                "PitCrew.Linux" => new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x3e, 0 },
                "release-manifest.json" => JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version }),
                _ => Encoding.UTF8.GetBytes("synthetic " + version + " " + name)
            };
            using var input = new MemoryStream(data, writable: false);
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/" + name) { DataStream = input, ModificationTime = DateTimeOffset.UnixEpoch,
                Mode = name is "pitcrew" or "PitCrew.Linux" ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserWrite });
        }
    return output.ToArray();
}
string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
try
{
    var baseline = Package("0.0.1", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "baseline-fixture.dll")));
    var package = Package("0.0.2", File.ReadAllBytes(Assembly.GetExecutingAssembly().Location));
    var baselinePath = Path.Combine(scratch, "baseline.tar.gz"); FixtureIO.Write(baselinePath, baseline);
    using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var publicKey = signer.ExportSubjectPublicKeyInfo(); FixtureIO.Write(Path.Combine(scratch, "trusted-public.der"), publicKey);
    var keys = new Dictionary<string, byte[]> { [Hash(publicKey)] = publicKey };
    var metadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = "0.0.2",
        sha256 = Hash(package), size = package.Length, expires = TestNow + 3600, keyId = Hash(publicKey) });
    var signature = signer.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    var envelope = JsonSerializer.SerializeToUtf8Bytes(new { metadata = Convert.ToBase64String(metadata), signature = Convert.ToBase64String(signature) });
    using var client = new HttpClient(new FixtureWire(envelope));
    var offer = await LinuxSignedChannel.CheckAsync(client, keys, new Version(0, 0, 1), () => DateTimeOffset.FromUnixTimeSeconds(TestNow), TimeSpan.FromSeconds(3), default)
        ?? throw new Exception("Synthetic signed channel rejected");
    string NewInstallation()
    {
        var root = FixtureIO.NewDirectory(Path.Combine(scratch, "installations"));
        ManagedInstallPrototype.Create(root, protectHighWater: true);
        ManagedInstallPrototype.Install(root, baselinePath, "0.0.1", Hash(baseline));
        return root;
    }
    async Task<string> Stage()
    {
        var dir = FixtureIO.NewDirectory(Path.Combine(scratch, "handoffs"));
        FixtureIO.Sync(Path.Combine(scratch, "handoffs"));
        // Preserve the exact signed byte strings received from the channel, not JSON reserialization.
        using var json = JsonDocument.Parse(envelope);
        FixtureIO.Write(Path.Combine(dir, "metadata.bin"), Convert.FromBase64String(json.RootElement.GetProperty("metadata").GetString()!));
        FixtureIO.Write(Path.Combine(dir, "signature.bin"), Convert.FromBase64String(json.RootElement.GetProperty("signature").GetString()!));
        using var wire = new HttpClient(new FixtureWire(package));
        var result = await LinuxSignedPackageDownload.DownloadAsync(offer, dir, () => keys, () => DateTimeOffset.FromUnixTimeSeconds(TestNow),
            () => new Version(0, 0, 1), action => { action(); return true; }, wire,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        if (!File.ReadAllBytes(result).SequenceEqual(package)) throw new Exception("Synthetic package changed during download");
        FixtureIO.Sync(dir);
        return dir;
    }
    string Clone(string original)
    {
        var copy = FixtureIO.NewDirectory(Path.Combine(scratch, "handoffs"));
        foreach (var file in Directory.EnumerateFiles(original)) File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        return copy;
    }
    Process Spawn(params string[] command)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var part in command) info.ArgumentList.Add(part);
        return Process.Start(info) ?? throw new IOException("Cannot start fixture child");
    }
    async Task<int> Exit(Process process)
    {
        using (process)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
            var stdout = await process.StandardOutput.ReadToEndAsync(); var stderr = await process.StandardError.ReadToEndAsync();
            if (process.ExitCode is not (0 or 73 or 74)) throw new Exception("Unexpected child exit " + process.ExitCode + ": " + stdout + stderr);
            return process.ExitCode;
        }
    }
    Task<int> Consume(string dir, string root, string age = "fresh", string trust = "trusted", string mode = "normal") =>
        Exit(Spawn("--consume", Path.GetFileName(scratch), Path.GetFileName(dir), Path.GetFileName(root), age, trust, mode));
    Task<int> CrashCommit(string dir, string phase) => Exit(Spawn("--commit", Path.GetFileName(scratch), Path.GetFileName(dir), phase));
    bool Baseline(string install) => ManagedInstallPrototype.GetState(install).Current == "0.0.1-" + Hash(baseline);

    var interrupted = FixtureIO.NewDirectory(Path.Combine(scratch, "handoffs"));
    FixtureIO.Write(Path.Combine(interrupted, "metadata.bin"), metadata);
    FixtureIO.Write(Path.Combine(interrupted, "signature.bin"), signature);
    var interruptedWire = new InterruptWire(package);
    bool interruptedFailed = false;
    using (var wire = new HttpClient(interruptedWire))
    {
        try
        {
            await LinuxSignedPackageDownload.DownloadAsync(offer, interrupted, () => keys, () => DateTimeOffset.FromUnixTimeSeconds(TestNow),
                () => new Version(0, 0, 1), action => { action(); return true; }, wire,
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        }
        catch (IOException) { interruptedFailed = true; }
    }
    Check(interruptedFailed && interruptedWire.BytesRead > 0 && !File.Exists(Path.Combine(interrupted, "committed")) &&
          !File.Exists(Path.Combine(interrupted, "PitCrew-0.0.2-linux-x64.tar.gz")) &&
          !Directory.EnumerateFiles(interrupted, ".pitcrew-signed-download-*").Any(),
        "interrupted actual signed download removes its partial file and publishes no marker");
    var install = NewInstallation();
    Check(await Consume(interrupted, install) == 74 && Baseline(install), "interrupted stream handoff is refused by a new process");

    var incomplete = await Stage(); install = NewInstallation();
    Check(await Consume(incomplete, install) == 74 && Baseline(install), "uncommitted partial handoff cannot be consumed after process restart");
    var beforeLink = await Stage();
    Check(await CrashCommit(beforeLink, "before-link") == 73 && await Consume(beforeLink, NewInstallation()) == 74,
        "process termination before marker link leaves a refused partial handoff");
    var afterLink = await Stage();
    Check(await CrashCommit(afterLink, "after-link") == 73, "process terminated after marker publication before directory sync");
    var afterInstall = NewInstallation();
    Check(await Consume(afterLink, afterInstall) == 0 && ManagedInstallPrototype.GetState(afterInstall).Current == "0.0.2-" + Hash(package),
        "uncertain post-link result is reconciled by fresh signature and package verification");
    var afterSync = await Stage();
    Check(await CrashCommit(afterSync, "after-sync") == 73 && await Consume(afterSync, NewInstallation()) == 0,
        "process termination after marker sync permits reverified consumption");

    var good = await Stage(); FixtureIO.Commit(good, "normal");
    try { FixtureIO.Commit(good, "normal"); throw new Exception("Existing marker replaced"); }
    catch (IOException) { Check(FixtureIO.Read(Path.Combine(good, "committed"), 128).SequenceEqual(FixtureIO.Committed) &&
        !Directory.EnumerateFiles(good, ".commit-*").Any(), "existing commit marker is never replaced and failed temporary marker is removed"); }
    var markerLink = await Stage(); var markerSentinel = Path.Combine(scratch, "marker-sentinel"); File.WriteAllText(markerSentinel, "keep");
    File.CreateSymbolicLink(Path.Combine(markerLink, "committed"), markerSentinel);
    try { FixtureIO.Commit(markerLink, "normal"); throw new Exception("Marker symlink replaced"); }
    catch (IOException) { Check(File.ReadAllText(markerSentinel) == "keep" && !Directory.EnumerateFiles(markerLink, ".commit-*").Any(),
        "existing commit-marker symlink and its target are preserved"); }
    var goodInstall = NewInstallation();
    Check(await Consume(good, goodInstall) == 0 && ManagedInstallPrototype.GetState(goodInstall).Current == "0.0.2-" + Hash(package),
        "signed download and receipt survive restart and install exact synthetic package");
    var missingMeta = Clone(good); File.Delete(Path.Combine(missingMeta, "metadata.bin")); install = NewInstallation();
    Check(await Consume(missingMeta, install) == 74 && Baseline(install), "missing metadata cannot modify installation");
    var badMarker = Clone(good); File.WriteAllText(Path.Combine(badMarker, "committed"), "partial"); install = NewInstallation();
    Check(await Consume(badMarker, install) == 74 && Baseline(install), "partial commit marker cannot modify installation");
    var badSig = Clone(good); File.WriteAllBytes(Path.Combine(badSig, "signature.bin"), new byte[64]); install = NewInstallation();
    Check(await Consume(badSig, install) == 74 && Baseline(install), "altered signature cannot modify installation");
    var badMeta = Clone(good); var changedMetadata = File.ReadAllBytes(Path.Combine(badMeta, "metadata.bin"));
    var changedText = Encoding.UTF8.GetString(changedMetadata).Replace($"\"expires\":{TestNow + 3600}", $"\"expires\":{TestNow + 3601}", StringComparison.Ordinal);
    if (changedText == Encoding.UTF8.GetString(changedMetadata)) throw new Exception("Fixture expiry not found");
    File.WriteAllText(Path.Combine(badMeta, "metadata.bin"), changedText); install = NewInstallation();
    Check(await Consume(badMeta, install) == 74 && Baseline(install), "structurally valid altered metadata with old signature cannot modify installation");
    var badPackage = Clone(good); var packagePath = Path.Combine(badPackage, "PitCrew-0.0.2-linux-x64.tar.gz");
    var altered = File.ReadAllBytes(packagePath); altered[altered.Length / 2] ^= 1; File.WriteAllBytes(packagePath, altered); install = NewInstallation();
    Check(await Consume(badPackage, install) == 74 && Baseline(install), "package changed after publication cannot modify installation");
    var linked = Clone(good); var linkedPath = Path.Combine(linked, "PitCrew-0.0.2-linux-x64.tar.gz"); File.Delete(linkedPath);
    var sentinel = Path.Combine(scratch, "sentinel"); File.WriteAllText(sentinel, "keep"); File.CreateSymbolicLink(linkedPath, sentinel); install = NewInstallation();
    Check(await Consume(linked, install) == 74 && Baseline(install) && File.ReadAllText(sentinel) == "keep", "linked package is refused without modifying its target");
    install = NewInstallation();
    Check(await Consume(good, install, age: "expired") == 74 && Baseline(install), "expired signed receipt is refused after restart");
    Check(await Consume(good, install, trust: "revoked") == 74 && Baseline(install), "revoked trust key is refused after restart");
    Check(await Consume(good, install, mode: "sync-error") == 74 && Baseline(install) && File.Exists(Path.Combine(good, "committed")),
        "handoff sync failure is unconfirmed and preserves both baseline and visible marker");
    Check(await Consume(good, goodInstall) == 74 && ManagedInstallPrototype.GetState(goodInstall).Current == "0.0.2-" + Hash(package),
        "same-version replay after restart is refused");

    var race = NewInstallation();
    var control = Path.Combine(scratch, "control");
    var first = Spawn("--consume", Path.GetFileName(scratch), Path.GetFileName(good), Path.GetFileName(race), "fresh", "trusted", "barrier");
    Process? second = null;
    try
    {
        // GetState uses a nonblocking exclusive file lock. Start the second verifier only after
        // the first has released that lock and reached the barrier, then race the actual switch.
        var waitUntil = DateTime.UtcNow.AddSeconds(10);
        while (Directory.GetFiles(control, "ready-*").Length < 1 && !first.HasExited && DateTime.UtcNow < waitUntil) await Task.Delay(10);
        Check(Directory.GetFiles(control, "ready-*").Length == 1, "first process authenticated the baseline before the race");
        second = Spawn("--consume", Path.GetFileName(scratch), Path.GetFileName(good), Path.GetFileName(race), "fresh", "trusted", "barrier");
        waitUntil = DateTime.UtcNow.AddSeconds(10);
        while (Directory.GetFiles(control, "ready-*").Length < 2 && !second.HasExited && DateTime.UtcNow < waitUntil) await Task.Delay(10);
        Check(Directory.GetFiles(control, "ready-*").Length == 2, "both processes authenticated the same baseline before the installation race");
        FixtureIO.Write(Path.Combine(control, "release"), "go"u8.ToArray());
        var outcomes = await Task.WhenAll(Exit(first), Exit(second));
        Check(outcomes.Count(x => x == 0) == 1 && outcomes.Count(x => x == 74) == 1 &&
              ManagedInstallPrototype.GetState(race).Current == "0.0.2-" + Hash(package),
            "concurrent consumers cannot both switch the same protected installation");
    }
    finally
    {
        // Stop only children started by this fixture if a barrier or assertion fails.
        foreach (var child in new[] { first, second })
            if (child != null) try { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } } catch (InvalidOperationException) { }
    }
    Console.WriteLine($"{checks} passed; synthetic restart fixture only, no real key, network, application or installation");
}
finally { Directory.Delete(scratch, true); }

sealed class InterruptWire(byte[] bytes) : HttpMessageHandler
{
    public int BytesRead;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var content = new StreamContent(new InterruptStream(bytes, count => BytesRead += count));
        content.Headers.ContentLength = bytes.Length;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
    }
}
sealed class InterruptStream(byte[] bytes, Action<int> observed) : Stream
{
    private bool _sent;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_sent) throw new IOException("Simulated interrupted synthetic stream");
        _sent = true; int count = Math.Min(buffer.Length, Math.Max(1, bytes.Length / 2));
        bytes.AsMemory(0, count).CopyTo(buffer); observed(count); return ValueTask.FromResult(count);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class FixtureWire(byte[] bytes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(bytes) });
}
