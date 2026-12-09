using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.LinuxApp;
using PitCrewSharp.Services.Desktop;

// Child modes only access the parent-created private fixture root.
if (args.Length == 2 && args[0] == "--xdg-mount-worker")
{
    using var fd = FixtureRoot.OpenHandle(args[1]);
    try { using var ignored = LinuxXdgStateBase.OpenExisting(fd, ["mounted"]); Environment.ExitCode = 4; }
    catch (IOException error) when (error.InnerException is System.ComponentModel.Win32Exception native && native.NativeErrorCode == 18)
    { Console.WriteLine("EXDEV"); }
    return;
}
if (args.Length == 1 && args[0] == "--real-archive")
{
    await ArchiveExtractionTests.RunRealArchive();
    return;
}
if (args.Length == 2 && args[0] == "--tar-header-bomb" && args[1].Length == 1)
{
    ArchiveHeaderTests.RunBombChild(args[1][0]);
    return;
}
if (args.Length == 2 && args[0] == "--extract-fsync")
{
    await ArchiveExtractionTests.Run(args[1]);
    return;
}
if (args.Length == 4 && args[0] == "--state-worker")
{
    using var fd = FixtureRoot.OpenHandle(args[1]);
    try
    {
        using var state = LinuxUpdateStateRoot.InitializeExclusive(fd, Guid.ParseExact(args[2], "N"), (phase, pending) =>
        {
            if (phase == args[3]) { Console.WriteLine("PHASE " + phase + " " + pending); Console.Out.Flush(); Console.ReadLine(); }
        });
        Console.WriteLine("COMPLETE");
    }
    catch (StatePublicationUncertainException error)
    { Console.WriteLine("UNCERTAIN " + error.Pending); Environment.ExitCode = 3; }
    return;
}

// All bytes, keys and roots here are synthetic. The executable never opens an app profile or game.
var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
var package = Encoding.UTF8.GetBytes("synthetic handoff package; never executed\n");
using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var publicKey = signer.ExportSubjectPublicKeyInfo();
var keyId = Convert.ToHexStringLower(SHA256.HashData(publicKey));
var keys = new Dictionary<string, byte[]> { [keyId] = publicKey };
var metadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = "0.0.2",
    sha256 = Convert.ToHexStringLower(SHA256.HashData(package)), size = package.Length,
    expires = now.AddMinutes(1).ToUnixTimeSeconds(), keyId });
var signature = signer.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
var offer = LinuxSignedChannelOffer.Verify(metadata, signature, keys, now, new Version(0, 0, 1))
    ?? throw new Exception("Synthetic offer did not verify");

if (args.Length == 1 && args[0] is "--fsync-handoff" or "--fsync-state" or "--fsync-extract-file")
{
    var temp = System.IO.Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
    try
    {
        using var fd = FixtureRoot.OpenHandle(temp.FullName);
        using var testRoot = NativeStore.Root.OpenTrustedRoot(fd);
        try
        {
            if (args[0] == "--fsync-handoff")
            {
                using var stream = new MemoryStream(package, writable: false);
                using var item = await PreparedHandoff.StageAsync(testRoot, offer, stream, () => keys, () => now, () => new Version(0, 0, 1), default);
            }
            else if (args[0] == "--fsync-state")
            { using var state = LinuxUpdateStateRoot.InitializeExclusive(fd, Guid.NewGuid()); }
            else
            {
                using var directory = testRoot.OpenExtractionRoot();
                using var file = directory.CreateExtractionFile("extracted.bin");
                file.WriteByte(1); NativeStore.Root.SyncFileChecked(file);
            }
            throw new Exception("Injected fsync failure did not abort");
        }
        catch (IOException)
        {
            if (System.IO.Directory.EnumerateDirectories(temp.FullName, "ready-*").Any() ||
                System.IO.Directory.Exists(Path.Combine(temp.FullName, "update-state-v1")))
                throw new Exception("Failed fsync unexpectedly published a final entry");
            Console.WriteLine("PASS checked fsync failure stopped before publication");
        }
    }
    finally { temp.Delete(recursive: true); }
    return;
}

if (args.Length == 3 && args[0] == "--worker" && args[2] is "before-rename" or "after-rename")
{
    using var workerRoot = FixtureRoot.Open(args[1]);
    using var source = new MemoryStream(package, writable: false);
    using var handoff = await PreparedHandoff.StageAsync(workerRoot, offer, source, () => keys, () => now,
        () => new Version(0, 0, 1), default);
    var gate = new LinuxUpdatePublicationGate(); if (!gate.TryBegin(out var ticket)) throw new Exception("gate closed");
    Console.WriteLine("NAMES " + handoff.Pending + " " + handoff.Ready); Console.Out.Flush();
    Console.WriteLine("PUBLIC " + Convert.ToBase64String(publicKey)); Console.Out.Flush();
    await handoff.PublishAsync(gate, ticket, action => { action(); return true; }, () => keys, () => now,
        () => new Version(0, 0, 1), default, phase =>
        {
            if (phase == args[2]) { Console.WriteLine("PHASE " + phase); Console.Out.Flush(); Console.ReadLine(); }
        });
    return;
}

int passed = 0;
void Check(bool pass, string name)
{ if (!pass) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
async Task<T> Throws<T>(Func<Task> action, string name) where T : Exception
{
    try { await action(); }
    catch (T e) { Check(true, name); return e; }
    throw new Exception("Expected " + typeof(T).Name + ": " + name);
}

var scratch = System.IO.Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
try
{
    if (Path.GetDirectoryName(scratch.FullName) != "/tmp") throw new IOException("This fixture requires a private /tmp directory");
    using var root = FixtureRoot.Open(scratch.FullName);
    passed += NativeTests.Run(scratch.FullName, root);
    passed += await StateTests.Run();
    passed += await XdgBaseTests.Run();
    passed += StrictGzipTests.Run();
    passed += await ArchiveExtractionTests.Run();
    async Task<PreparedHandoff> Stage(byte[]? bytes = null, CancellationToken token = default)
    {
        using var input = new MemoryStream(bytes ?? package, writable: false);
        return await PreparedHandoff.StageAsync(root, offer, input, () => keys, () => now, () => new Version(0, 0, 1), token);
    }
    static (LinuxUpdatePublicationGate Gate, long Ticket) Gate()
    {
        var gate = new LinuxUpdatePublicationGate(); if (!gate.TryBegin(out var ticket)) throw new Exception("gate closed");
        return (gate, ticket);
    }
    bool Guard(Action action) { action(); return true; }
    bool Exists(string name) => System.IO.Directory.Exists(Path.Combine(scratch.FullName, name));

    using (var item = await Stage())
    {
        using var staged = root.OpenStage(item.Pending); staged.CheckOnlyPair();
        using var file = staged.OpenFile("package.bin"); using var copy = new MemoryStream(); await file.CopyToAsync(copy);
        Check(copy.ToArray().SequenceEqual(package) && !Exists(item.Ready), "authenticated package is staged, not yet published");
        var (gate, ticket) = Gate(); bool insideHost = false, syncOutsideHost = false;
        var ready = await item.PublishAsync(gate, ticket, action =>
        { insideHost = true; try { action(); return true; } finally { insideHost = false; } }, () => keys, () => now,
            () => new Version(0, 0, 1), default, phase => { if (phase == "after-rename") syncOutsideHost = !insideHost; });
        using var stored = root.OpenReady(ready); stored.CheckOnlyPair();
        using var r = stored.OpenFile("receipt.bin"); using var p = stored.OpenFile("package.bin");
        Check(syncOutsideHost && await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now,
            () => new Version(0, 0, 1)) != null, "published receipt and exact package reverify after host guard");
        await Throws<IOException>(async () => { using var ignored = await LinuxSealedUpdatePackage.OpenAsync(root, ready,
            () => keys, () => now, () => new Version(0, 0, 1), package.Length - 1); }, "snapshot rejects package exceeding caller's budget");
        using var snapshot = await LinuxSealedUpdatePackage.OpenAsync(root, ready, () => keys, () => now,
            () => new Version(0, 0, 1), package.Length);
        Check(!snapshot.Package.CanWrite && snapshot.Package.Position == 0 && snapshot.Release.Version == new Version(0, 0, 2),
            "authenticated sealed snapshot is read-only, rewound and bound to release");
        Check(snapshot.Revalidate(keys, now, new Version(0, 0, 1)) &&
            !snapshot.Revalidate(new Dictionary<string, byte[]>(), now, new Version(0, 0, 1)) &&
            !snapshot.Revalidate(keys, now.AddMinutes(2), new Version(0, 0, 1)) &&
            !snapshot.Revalidate(keys, now, new Version(0, 0, 2)), "snapshot metadata revalidates current key, time and version");
        var snapshotFile = (FileStream)snapshot.Package;
        bool openedWritable = false, kernelRefusedWrite = false;
        try
        {
            using var attempt = new FileStream($"/proc/self/fd/{snapshotFile.SafeFileHandle.DangerousGetHandle()}", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            openedWritable = true;
            attempt.WriteByte(0); attempt.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { kernelRefusedWrite = true; }
        Check(openedWritable && kernelRefusedWrite, "kernel seals refuse a write through a separately reopened writable descriptor");
        var actualSeals = SnapshotSealTest.Get(snapshotFile.SafeFileHandle, 1034, 0);
        Check(actualSeals >= 0 && (actualSeals & 15) == 15,
            "kernel reports WRITE, GROW, SHRINK and SEAL flags on the returned descriptor");
        bool openedForGrow = false, kernelRefusedResize = false;
        try
        {
            using var attempt = new FileStream($"/proc/self/fd/{snapshotFile.SafeFileHandle.DangerousGetHandle()}", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            openedForGrow = true;
            attempt.SetLength(package.Length + 1);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { kernelRefusedResize = true; }
        Check(openedForGrow && kernelRefusedResize, "kernel seals refuse a resize through a separately reopened writable descriptor");
        bool openedForShrink = false, kernelRefusedShrink = false;
        try
        {
            using var attempt = new FileStream($"/proc/self/fd/{snapshotFile.SafeFileHandle.DangerousGetHandle()}", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            openedForShrink = true;
            attempt.SetLength(0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { kernelRefusedShrink = true; }
        Check(openedForShrink && kernelRefusedShrink, "kernel seals refuse truncation through a separately reopened writable descriptor");
        using (var alter = stored.OpenFile("package.bin", write: true))
        {
            alter.Position = 0; alter.WriteByte((byte)(package[0] ^ 1)); alter.Flush(true);
        }
        using var snapshotCopy = new MemoryStream(); await snapshot.Package.CopyToAsync(snapshotCopy);
        Check(snapshotCopy.ToArray().SequenceEqual(package), "sealed bytes survive mutation of the published source");
        await Throws<InvalidDataException>(async () => { using var ignored = await LinuxSealedUpdatePackage.OpenAsync(root, ready,
            () => keys, () => now, () => new Version(0, 0, 1), package.Length); }, "new consumer refuses changed source bytes");
        using (var restore = stored.OpenFile("package.bin", write: true))
        { restore.Position = 0; restore.Write(package); restore.Flush(true); }
        await Throws<InvalidDataException>(async () => { using var ignored = await LinuxSealedUpdatePackage.OpenAsync(root, ready,
            () => new Dictionary<string, byte[]>(), () => now, () => new Version(0, 0, 1), package.Length); }, "snapshot refuses revoked key before copying");
        using var stopped = new CancellationTokenSource(); stopped.Cancel();
        await Throws<OperationCanceledException>(async () => { using var ignored = await LinuxSealedUpdatePackage.OpenAsync(root, ready,
            () => keys, () => now, () => new Version(0, 0, 1), package.Length, stopped.Token); }, "snapshot honors cancellation");
        int snapshotsBeforeFailure = SnapshotSealTest.OpenMemfds();
        using var duringCopyCancellation = new CancellationTokenSource();
        int keyCalls = 0; bool sawMemfdBeforeCancel = false;
        await Throws<OperationCanceledException>(async () => { using var ignored = await LinuxSealedUpdatePackage.OpenAsync(root, ready,
            () => { if (++keyCalls == 2) { sawMemfdBeforeCancel = SnapshotSealTest.OpenMemfds() > snapshotsBeforeFailure; duringCopyCancellation.Cancel(); } return keys; },
            () => now, () => new Version(0, 0, 1), package.Length, duringCopyCancellation.Token); }, "cancellation during reauthentication is propagated");
        Check(sawMemfdBeforeCancel && SnapshotSealTest.OpenMemfds() == snapshotsBeforeFailure,
            "cancellation after memfd creation closes the anonymous descriptor");
        keyCalls = 0; bool sawMemfdBeforeFailure = false;
        await Throws<InvalidDataException>(async () => { using var ignored = await LinuxSealedUpdatePackage.OpenAsync(root, ready,
            () => { if (++keyCalls == 2) { sawMemfdBeforeFailure = SnapshotSealTest.OpenMemfds() > snapshotsBeforeFailure; throw new InvalidOperationException("fixture trust failure"); } return keys; },
            () => now, () => new Version(0, 0, 1), package.Length); }, "trust failure during reauthentication rejects the snapshot");
        Check(sawMemfdBeforeFailure && SnapshotSealTest.OpenMemfds() == snapshotsBeforeFailure,
            "trust failure after memfd creation closes the anonymous descriptor");
        var snapshotHandle = snapshotFile.SafeFileHandle;
        snapshot.Dispose();
        Check(snapshotHandle.IsClosed && !snapshot.Package.CanRead && SnapshotSealTest.OpenMemfds() == snapshotsBeforeFailure - 2,
            "disposing the snapshot closes both descriptors immediately");
    }
    var tampered = package.ToArray(); tampered[0] ^= 1;
    await Throws<InvalidDataException>(async () => { using var ignored = await Stage(tampered); }, "changed staged bytes are refused before publication");
    await Throws<InvalidDataException>(async () => { using var ignored = await Stage(package[..^1]); }, "truncated staged package is refused");
    await Throws<InvalidDataException>(async () => { using var ignored = await Stage([.. package, 0]); }, "oversized staged package is refused");
    using (var input = new MemoryStream(package, writable: false))
    {
        string? createdId = null;
        var error = await Throws<StageCreationUncertainException>(async () =>
        {
            using var ignored = await PreparedHandoff.StageAsync(root, offer, input, () => keys, () => now,
                () => new Version(0, 0, 1), default, afterMkdirForTest: pending =>
                { createdId = pending; throw new IOException("synthetic open or fstat failure after mkdir"); });
        }, "failure opening a created staging directory is explicitly uncertain");
        Check(error.Pending == createdId && error.InnerException is IOException && Exists(error.Pending) &&
            !System.IO.Directory.EnumerateFileSystemEntries(Path.Combine(scratch.FullName, error.Pending)).Any(),
            "uncertain create reports its generated id and leaves the directory untouched");
    }
    string? uncleanId = null;
    using (var input = new MemoryStream(package, writable: false))
    {
        var error = await Throws<StagingCleanupException>(async () =>
        {
            using var ignored = await PreparedHandoff.StageAsync(root, offer, input, () => keys, () => now,
                () => new Version(0, 0, 1), default, pending =>
                { uncleanId = pending; File.WriteAllText(Path.Combine(scratch.FullName, pending, "unexpected"), "leave");
                    throw new InvalidDataException("synthetic staging error"); });
        }, "failed staging reports cleanup failure separately");
        var causes = error.InnerException as AggregateException;
        Check(error.Pending == uncleanId && causes?.InnerExceptions.Count == 2 &&
            causes.InnerExceptions[0] is InvalidDataException && causes.InnerExceptions[1] is IOException &&
            File.ReadAllText(Path.Combine(scratch.FullName, error.Pending, "unexpected")) == "leave",
            "cleanup error preserves both causes, generated id and unexpected entry");
    }
    using (var item = await Stage())
    {
        var pending = item.Pending; item.DiscardPending();
        Check(!Exists(pending), "explicit conservative discard removes a known pre-rename stage");
    }
    string? primaryId = null;
    try
    {
        using var item = await Stage(); primaryId = item.Pending;
        File.WriteAllText(Path.Combine(scratch.FullName, primaryId, "unexpected"), "leave");
        throw new InvalidDataException("original fixture error");
    }
    catch (InvalidDataException error) when (error.Message == "original fixture error")
    { Check(primaryId != null && File.ReadAllText(Path.Combine(scratch.FullName, primaryId, "unexpected")) == "leave",
        "disposal never masks the primary failure or blindly removes unexpected data"); }

    using (var item = await Stage())
    {
        var (gate, ticket) = Gate(); keys.Clear();
        await Throws<InvalidDataException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), default), "revoked key is rejected under profile guard");
        Check(!Exists(item.Ready), "revoked key leaves no published pair"); keys[keyId] = publicKey;
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate(); bool insideGuard = false, clockReadUnderGuard = false;
        await Throws<InvalidDataException>(() => item.PublishAsync(gate, ticket, action =>
            { insideGuard = true; try { action(); return true; } finally { insideGuard = false; } },
            () => keys, () => { clockReadUnderGuard = insideGuard; return now.AddMinutes(1); },
            () => new Version(0, 0, 1), default), "expiry reached before guard publication is rejected");
        Check(clockReadUnderGuard && !Exists(item.Ready), "expiry is checked under guard and leaves no final pair");
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate(); bool insideGuard = false, versionReadUnderGuard = false;
        await Throws<InvalidDataException>(() => item.PublishAsync(gate, ticket, action =>
            { insideGuard = true; try { action(); return true; } finally { insideGuard = false; } },
            () => keys, () => now, () => { versionReadUnderGuard = insideGuard; return new Version(0, 0, 2); }, default),
            "already installed version is rejected before publication");
        Check(versionReadUnderGuard && !Exists(item.Ready), "installed version is checked under guard and leaves no final pair");
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate();
        await Throws<OperationCanceledException>(() => item.PublishAsync(gate, ticket, _ => false, () => keys, () => now,
            () => new Version(0, 0, 1), default), "profile guard can refuse publication");
        Check(!Exists(item.Ready), "refused profile leaves no published pair");
    }
    using (var item = await Stage())
    using (var cancelled = new CancellationTokenSource())
    {
        var (gate, ticket) = Gate();
        await Throws<OperationCanceledException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), cancelled.Token, phase => { if (phase == "before-rename") cancelled.Cancel(); }),
            "cancellation just before rename is a clean refusal");
        Check(!Exists(item.Ready), "pre-rename cancellation leaves no published pair");
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate(); await gate.BeginCloseAsync();
        await Throws<OperationCanceledException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), default), "close invalidates an earlier ticket before publication");
        Check(!Exists(item.Ready), "closed gate leaves no published pair");
        gate.ResumeAfterFailedClose();
        await Throws<OperationCanceledException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), default), "failed close does not revive the old ticket");
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate();
        await Throws<PublicationUncertainException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), default, phase => { if (phase == "after-rename") throw new IOException("synthetic sync fault"); }),
            "failure after rename is explicitly uncertain");
        Check(Exists(item.Ready) && !Exists(item.Pending), "uncertain final is retained, not blindly deleted");
    }
    using (var item = await Stage())
    using (var cancelled = new CancellationTokenSource())
    {
        var (gate, ticket) = Gate();
        await Throws<PublicationUncertainException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), cancelled.Token, phase => { if (phase == "after-rename") cancelled.Cancel(); }),
            "cancellation after rename is explicitly uncertain");
        Check(Exists(item.Ready), "post-rename cancellation never deletes the final pair");
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate();
        await Throws<PublicationUncertainException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), default, phase => { if (phase == "after-rename") throw new TimeoutException("synthetic timeout"); }),
            "timeout after rename is explicitly uncertain");
        Check(Exists(item.Ready), "post-rename timeout never deletes the final pair");
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate();
        await Throws<PublicationUncertainException>(() => item.PublishAsync(gate, ticket, action => { action(); return false; },
            () => keys, () => now, () => new Version(0, 0, 1), default), "guard refusing after rename is explicitly uncertain");
        Check(Exists(item.Ready), "inconsistent guard cannot delete a published final");
    }
    using (var item = await Stage())
    {
        var (gate, ticket) = Gate(); var final = Path.Combine(scratch.FullName, item.Ready);
        System.IO.Directory.CreateDirectory(final); File.WriteAllText(Path.Combine(final, "sentinel"), "keep");
        await Throws<PublicationUncertainException>(() => item.PublishAsync(gate, ticket, Guard, () => keys, () => now,
            () => new Version(0, 0, 1), default), "rename collision never overwrites an existing destination");
        Check(File.ReadAllText(Path.Combine(final, "sentinel")) == "keep", "existing destination is unchanged");
    }

    using (var item = await Stage())
    using (var atSync = new ManualResetEventSlim())
    using (var releaseSync = new ManualResetEventSlim())
    {
        var (gate, ticket) = Gate(); bool insideHost = false, outsideHost = false;
        var publication = item.PublishAsync(gate, ticket, action => { insideHost = true; try { action(); return true; } finally { insideHost = false; } },
            () => keys, () => now, () => new Version(0, 0, 1), default, phase =>
            { if (phase == "after-rename") { outsideHost = !insideHost; atSync.Set(); if (!releaseSync.Wait(TimeSpan.FromSeconds(5))) throw new IOException("test timeout"); } });
        try
        {
            Check(atSync.Wait(TimeSpan.FromSeconds(5)), "publication reached simulated parent sync");
            var close = gate.BeginCloseAsync(); Check(!close.IsCompleted && outsideHost, "close waits for parent sync outside the host guard");
            releaseSync.Set(); var ready = await publication; await close.WaitAsync(TimeSpan.FromSeconds(5));
            Check(Exists(ready), "earlier publication completes before close finishes");
        }
        finally { releaseSync.Set(); }
    }
    using (var item = await Stage())
    using (var gateEntered = new ManualResetEventSlim())
    using (var releaseGate = new ManualResetEventSlim())
    using (var cancellation = new CancellationTokenSource())
    {
        var (gate, ticket) = Gate();
        var holder = Task.Run(() => gate.TryPublish(ticket, () => { gateEntered.Set(); return releaseGate.Wait(TimeSpan.FromSeconds(5)); }));
        try
        {
            Check(gateEntered.Wait(TimeSpan.FromSeconds(5)), "a separate publication holds the gate");
            var pending = item.PublishAsync(gate, ticket, Guard, () => keys, () => now, () => new Version(0, 0, 1), cancellation.Token);
            cancellation.Cancel();
            await Throws<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)), "cancelled gate waiter exits while the gate is held");
            Check(!holder.IsCompleted, "cancelling a waiter does not release another publication's gate");
            Check(!Exists(item.Ready), "cancelled gate waiter never publishes");
            releaseGate.Set(); await holder;
        }
        finally { releaseGate.Set(); }
    }

    // An independently valid alternate receipt with the same package/version is not the
    // original offer. Publication must bind the staged envelope to all of its signed bytes.
    var alternateMetadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = "0.0.2",
        sha256 = Convert.ToHexStringLower(SHA256.HashData(package)), size = package.Length,
        expires = now.AddSeconds(45).ToUnixTimeSeconds(), keyId });
    var alternateSignature = signer.SignData(alternateMetadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    var alternate = LinuxSignedChannelOffer.Verify(alternateMetadata, alternateSignature, keys, now, new Version(0, 0, 1))
        ?? throw new Exception("alternate signed offer invalid");
    var alternateReceipt = LinuxSignedUpdateReceipt.Export(alternate);
    using (var r = new MemoryStream(alternateReceipt))
    using (var p = new MemoryStream(package))
        Check(await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => new Version(0, 0, 1)) != null,
            "alternate signed receipt with equal version and hash is independently valid");
    using (var source = new MemoryStream(package, writable: false))
        await Throws<InvalidDataException>(async () =>
        {
            using var ignored = await PreparedHandoff.StageAsync(root, offer, source, () => keys, () => now,
                () => new Version(0, 0, 1), default, stagedForTest: pending =>
                    File.WriteAllBytes(Path.Combine(scratch.FullName, pending, "receipt.bin"), alternateReceipt));
        }, "alternate valid signed receipt cannot replace original offer metadata");

    using (var unread = new FailOnReadStream())
    {
        await Throws<InvalidDataException>(async () =>
        {
            using var ignored = await PreparedHandoff.StageAsync(root, offer, unread, () => new Dictionary<string, byte[]>(),
                () => now, () => new Version(0, 0, 1), default);
        }, "revoked offer is refused before source I/O");
        Check(!unread.WasRead, "revoked offer did not read the source");
    }
    using (var cancel = new CancellationTokenSource())
    using (var source = new CancelAtEofStream(package, cancel))
        await Throws<OperationCanceledException>(async () =>
        {
            using var ignored = await PreparedHandoff.StageAsync(root, offer, source, () => keys, () => now,
                () => new Version(0, 0, 1), cancel.Token);
        }, "cancellation from a noncooperative EOF read refuses staging");

    using (var separateRoot = FixtureRoot.Open(scratch.FullName))
    {
        using var source = new MemoryStream(package, writable: false);
        using var item = await PreparedHandoff.StageAsync(separateRoot, offer, source, () => keys, () => now, () => new Version(0, 0, 1), default);
        separateRoot.Dispose();
        var (gate, ticket) = Gate();
        var name = await item.PublishAsync(gate, ticket, Guard, () => keys, () => now, () => new Version(0, 0, 1), default);
        Check(Exists(name), "prepared handoff owns its root after caller closes original");
    }
    using (var item = await Stage())
    {
        Func<bool>? saved = null;
        await Throws<OperationCanceledException>(() => item.PublishAsync(callback => { saved = callback; return false; }, Guard,
            () => keys, () => now, () => new Version(0, 0, 1), default), "outer guard may refuse without invoking callback");
        bool refused = false; try { saved!(); } catch (InvalidOperationException) { refused = true; }
        Check(refused && !Exists(item.Ready), "late outer callback is refused and cannot publish");
    }
    using (var item = await Stage())
    {
        Action? saved = null;
        await Throws<OperationCanceledException>(() => item.PublishAsync(callback => callback(), action => { saved = action; return false; },
            () => keys, () => now, () => new Version(0, 0, 1), default), "inner guard may refuse without invoking callback");
        bool refused = false; try { saved!(); } catch (InvalidOperationException) { refused = true; }
        Check(refused && !Exists(item.Ready), "late inner callback is refused and cannot publish");
    }
    using (var item = await Stage())
    {
        await Throws<InvalidOperationException>(() => item.PublishAsync(callback =>
        {
            var thread = new Thread(() => { try { callback(); } catch (InvalidOperationException) { } });
            thread.Start(); if (!thread.Join(TimeSpan.FromSeconds(5))) throw new IOException("test thread timeout");
            return false;
        }, Guard, () => keys, () => now, () => new Version(0, 0, 1), default), "cross-thread outer callback is refused even if guard swallows failure");
        Check(!Exists(item.Ready), "cross-thread outer callback cannot publish");
    }
    using (var item = await Stage())
    {
        await Throws<InvalidOperationException>(() => item.PublishAsync(callback => callback(), action =>
        {
            var thread = new Thread(() => { try { action(); } catch (InvalidOperationException) { } });
            thread.Start(); if (!thread.Join(TimeSpan.FromSeconds(5))) throw new IOException("test thread timeout");
            return false;
        }, () => keys, () => now, () => new Version(0, 0, 1), default), "cross-thread inner callback is refused even if guard swallows failure");
        Check(!Exists(item.Ready), "cross-thread inner callback cannot publish");
    }
    using (var item = await Stage())
    {
        await Throws<PublicationUncertainException>(() => item.PublishAsync(callback =>
        {
            callback(); try { callback(); } catch (InvalidOperationException) { } return true;
        }, Guard, () => keys, () => now, () => new Version(0, 0, 1), default), "swallowed duplicate outer callback after rename is uncertain");
        Check(Exists(item.Ready), "duplicate outer callback preserves published final");
    }
    using (var item = await Stage())
    {
        await Throws<PublicationUncertainException>(() => item.PublishAsync(callback => callback(), action =>
        {
            action(); try { action(); } catch (InvalidOperationException) { } return true;
        }, () => keys, () => now, () => new Version(0, 0, 1), default), "swallowed duplicate inner callback after rename is uncertain");
        Check(Exists(item.Ready), "duplicate inner callback preserves published final");
    }
    using (var item = await Stage())
    using (var entered = new ManualResetEventSlim())
    using (var release = new ManualResetEventSlim())
    {
        var publication = item.PublishAsync(callback => callback(), Guard, () => keys, () => now, () => new Version(0, 0, 1), default,
            phase => { if (phase == "before-rename") { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("timeout"); } });
        try
        {
            Check(entered.Wait(TimeSpan.FromSeconds(5)), "concurrent-operation test reached publication");
            bool disposeRefused = false; try { item.Dispose(); } catch (InvalidOperationException) { disposeRefused = true; }
            Check(disposeRefused, "dispose is refused during publication");
            bool discardRefused = false; try { item.DiscardPending(); } catch (InvalidOperationException) { discardRefused = true; }
            Check(discardRefused, "discard is refused during publication");
            await Throws<InvalidOperationException>(() => item.PublishAsync(callback => callback(), Guard, () => keys, () => now,
                () => new Version(0, 0, 1), default), "second publication is refused during publication");
            release.Set(); Check(Exists(await publication), "original publication completes after competing operations are refused");
        }
        finally { release.Set(); }
    }

    // Parent sends a real SIGKILL to only its own worker at deterministic pre/post-rename points.
    foreach (var phase in new[] { "before-rename", "after-rename" })
    {
        using var child = Process.Start(new ProcessStartInfo("dotnet") { ArgumentList = { typeof(Program).Assembly.Location,
            "--worker", scratch.FullName, phase }, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            var names = (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))?.Split(' ');
            var pubLine = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var marker = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (names is not { Length: 3 } || names[0] != "NAMES" || pubLine == null || !pubLine.StartsWith("PUBLIC ") || marker != "PHASE " + phase)
                throw new Exception("Worker did not reach the expected phase");
            var workerPin = Convert.FromBase64String(pubLine[7..]); var workerId = Convert.ToHexStringLower(SHA256.HashData(workerPin));
            child.Kill(entireProcessTree: true); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(child.ExitCode != 0, "own worker is killed at " + phase);
            if (phase == "before-rename") Check(!Exists(names[2]) && Exists(names[1]), "killed pre-rename worker exposes no final directory");
            else
            {
                using var ready = root.OpenReady(names[2]); ready.CheckOnlyPair();
                using var r = ready.OpenFile("receipt.bin"); using var p = ready.OpenFile("package.bin");
                Check(await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p,
                    () => new Dictionary<string, byte[]> { [workerId] = workerPin }, () => now, () => new Version(0, 0, 1)) != null,
                    "post-rename visible pair independently reverifies after worker kill");
            }
        }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
    }
    Console.WriteLine($"{passed} passed; isolated synthetic handoff only");
}
finally { scratch.Delete(recursive: true); }

static class SnapshotSealTest
{
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    internal static extern int Get(Microsoft.Win32.SafeHandles.SafeFileHandle fd, int command, int argument);
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "lseek", SetLastError = true)]
    internal static extern long Seek(Microsoft.Win32.SafeHandles.SafeFileHandle fd, long offset, int origin);

    internal static int OpenMemfds()
    {
        int count = 0;
        foreach (var path in Directory.EnumerateFiles("/proc/self/fd"))
        {
            try { if (new FileInfo(path).LinkTarget?.Contains("memfd:pitcrew-update", StringComparison.Ordinal) == true) count++; }
            catch (IOException) { } // Enumeration can include its own already-closed directory FD.
        }
        return count;
    }
}
