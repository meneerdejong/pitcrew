using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.LinuxApp;
using PitCrewSharp.Services.Desktop;

int passed = 0;
void Check(bool value, string name)
{ if (!value) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
async Task Refused(Func<Task> action, string name)
{
    try { await action(); throw new Exception("Accepted: " + name); }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException or ArgumentException)
    { Check(true, name); }
}
if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
var root = Directory.CreateTempSubdirectory("pitcrew-signed-download-test-").FullName;
var package = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("synthetic package content; ", 8)));
var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
var expires = now.AddMinutes(1);
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var publicKey = key.ExportSubjectPublicKeyInfo();
var keyId = Convert.ToHexStringLower(SHA256.HashData(publicKey));
var originalKeys = new Dictionary<string, byte[]> { [keyId] = publicKey };
var metadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = "0.8.7",
    sha256 = Convert.ToHexStringLower(SHA256.HashData(package)), size = package.Length, expires = expires.ToUnixTimeSeconds(), keyId });
var signature = key.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
var envelope = JsonSerializer.SerializeToUtf8Bytes(new { metadata = Convert.ToBase64String(metadata), signature = Convert.ToBase64String(signature) });
using var channelClient = new HttpClient(new EnvelopeWire(envelope));
var offer = await LinuxSignedChannel.CheckAsync(channelClient, originalKeys, new Version(0, 8, 6), () => now, TimeSpan.FromSeconds(2), default)
    ?? throw new Exception("Could not construct a real signed test offer");
Func<Action, bool> publish = action => { action(); return true; };
Func<IReadOnlyDictionary<string, byte[]>> keys = () => originalKeys;
Func<Version> installed = () => new Version(0, 8, 6);
Func<DateTimeOffset> clock = () => now;
int serial = 0;
string NewDir() { var path = Path.Combine(root, (++serial).ToString()); Directory.CreateDirectory(path); return path; }
static bool Empty(string directory) => !Directory.EnumerateFileSystemEntries(directory).Any();
async Task<string> Download(string directory, Wire wire, Func<Action, bool>? guard = null,
    Func<IReadOnlyDictionary<string, byte[]>>? trust = null, Func<DateTimeOffset>? time = null, Func<Version>? current = null,
    IProgress<int>? progress = null, CancellationToken token = default, TimeSpan? total = null, TimeSpan? header = null, TimeSpan? read = null)
{
    using var client = new HttpClient(wire) { Timeout = Timeout.InfiniteTimeSpan };
    return await LinuxSignedPackageDownload.DownloadAsync(offer, directory, trust ?? keys, time ?? clock, current ?? installed,
        guard ?? publish, client, total ?? TimeSpan.FromSeconds(3), header ?? TimeSpan.FromSeconds(2), read ?? TimeSpan.FromSeconds(2), progress, token);
}
if (args.Length == 1 && args[0] == "--fsync-fault")
{
    try
    {
        var dir = NewDir();
        try { await Download(dir, new Wire(package)); throw new Exception("Injected fsync error did not abort download"); }
        catch (IOException)
        {
            if (!Empty(dir)) throw new Exception("Failed signed download left a file");
            Console.WriteLine("PASS signed download refuses fsync error and removes temporary file");
        }
    }
    finally { Directory.Delete(root, recursive: true); }
    return;
}
try
{
    var dir = NewDir(); var wire = new Wire(package); var progress = new Values();
    var file = await Download(dir, wire, progress: progress);
    Check(File.ReadAllBytes(file).SequenceEqual(package) && Path.GetFileName(file) == "PitCrew-0.8.7-linux-x64.tar.gz", "signed exact bytes publish under derived filename");
    Check(wire.Count == 1 && wire.Uri == offer.DownloadUri.AbsoluteUri && wire.Authorization == null, "package request is anonymous and uses only the derived URL");
    Check(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "download is private to its owner");
    Check(progress.Items.Count > 0 && progress.Items[^1] == 100 && progress.Items.All(v => v is >= 0 and <= 100), "progress derives from the signed size");
    Check(Directory.EnumerateFiles(dir).Count() == 1, "successful publication leaves no temporary file");
    wire = new Wire(package);
    await Refused(async () => await Download(dir, wire), "existing destination cannot be overwritten");
    Check(wire.Count == 0 && File.ReadAllBytes(file).SequenceEqual(package), "existing file is preserved before network access");

    dir = NewDir(); wire = new Wire(package);
    await Refused(async () => await Download(dir, wire, trust: () => new Dictionary<string, byte[]>()), "revoked key refuses before network");
    Check(wire.Count == 0 && Empty(dir), "revoked offer creates no file");
    wire = new Wire(package);
    await Refused(async () => await Download(dir, wire, time: () => expires), "expired offer refuses before network");
    Check(wire.Count == 0 && Empty(dir), "expired offer creates no file");
    wire = new Wire(package);
    await Refused(async () => await Download(dir, wire, current: () => new Version(0, 8, 7)), "same installed version refuses before network");
    Check(wire.Count == 0 && Empty(dir), "installed version change creates no file");
    using (var cts = new CancellationTokenSource())
    {
        cts.Cancel(); wire = new Wire(package);
        await Refused(async () => await Download(dir, wire, token: cts.Token), "pre-cancelled request is refused");
        Check(wire.Count == 0 && Empty(dir), "pre-cancelled request performs no network or write");
    }

    foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.PartialContent, HttpStatusCode.NotFound })
    {
        dir = NewDir(); wire = new Wire(package) { Status = status };
        await Refused(async () => await Download(dir, wire), "HTTP " + (int)status + " is refused");
        Check(wire.Count == 1 && Empty(dir), "unexpected status leaves no files");
    }
    dir = NewDir(); wire = new Wire(package) { FinalUri = "https://other.invalid/file" };
    await Refused(async () => await Download(dir, wire), "unexpected response URL is refused");
    Check(Empty(dir), "unexpected response URL leaves no files");
    dir = NewDir(); wire = new Wire(package) { AdvertisedLength = package.Length + 1 };
    await Refused(async () => await Download(dir, wire), "wrong advertised size is refused");
    Check(wire.BytesRead == 0 && Empty(dir), "wrong advertised size is refused before staging");
    dir = NewDir(); wire = new Wire(package) { UnknownLength = true };
    file = await Download(dir, wire);
    Check(File.ReadAllBytes(file).SequenceEqual(package), "missing content-length uses signed size and succeeds");
    dir = NewDir(); wire = new Wire(package[..^1]) { UnknownLength = true };
    await Refused(async () => await Download(dir, wire), "truncated response is refused");
    Check(Empty(dir), "truncated response removes staging");
    dir = NewDir(); wire = new Wire([.. package, .. new byte[2048]]) { UnknownLength = true };
    await Refused(async () => await Download(dir, wire), "response longer than signed size is refused");
    Check(wire.BytesRead == package.Length + 1 && Empty(dir), "overlong response is bounded to signed size plus one");
    dir = NewDir(); var wrong = package.ToArray(); wrong[0] ^= 1; wire = new Wire(wrong);
    await Refused(async () => await Download(dir, wire), "modified package hash is refused");
    Check(Empty(dir), "hash mismatch removes staging");

    dir = NewDir(); var target = Path.Combine(dir, "sentinel"); File.WriteAllText(target, "keep");
    var link = Path.Combine(dir, "PitCrew-0.8.7-linux-x64.tar.gz"); File.CreateSymbolicLink(link, target);
    wire = new Wire(package);
    await Refused(async () => await Download(dir, wire), "existing symlink is refused");
    Check(wire.Count == 0 && File.ReadAllText(target) == "keep", "existing symlink target is untouched");
    dir = NewDir(); link = Path.Combine(dir, "PitCrew-0.8.7-linux-x64.tar.gz"); File.CreateSymbolicLink(link, Path.Combine(dir, "missing"));
    wire = new Wire(package);
    await Refused(async () => await Download(dir, wire), "dangling destination symlink is refused");
    Check(wire.Count == 0 && new FileInfo(link).LinkTarget != null, "dangling symlink is preserved");
    dir = NewDir(); wire = new Wire(package); var raceTarget = Path.Combine(dir, "PitCrew-0.8.7-linux-x64.tar.gz");
    await Refused(async () => await Download(dir, wire, guard: action => { File.WriteAllText(raceTarget, "foreign"); action(); return true; }),
        "destination created during download is not overwritten");
    Check(File.ReadAllText(raceTarget) == "foreign" && Directory.EnumerateFiles(dir).Count() == 1, "publication race preserves foreign file and removes staging");

    wire = new Wire(package);
    await Refused(async () => await Download("relative", wire), "relative destination is refused");
    Check(wire.Count == 0, "relative destination cannot reach the network");

    dir = NewDir(); wire = new Wire(package); int clockReads = 0, publishCalls = 0;
    await Refused(async () => await Download(dir, wire, time: () => ++clockReads == 1 ? now : expires,
        guard: action => { publishCalls++; action(); return true; }), "offer expiring during download is rejected before publication guard");
    Check(clockReads == 2 && publishCalls == 0 && Empty(dir), "post-download revalidation refuses an expired offer");

    dir = NewDir(); wire = new Wire(package);
    await Refused(async () => await Download(dir, wire, guard: _ => false), "profile publication refusal is honored");
    Check(Empty(dir), "profile refusal removes staging");
    dir = NewDir(); wire = new Wire(package);
    await Refused(async () => await Download(dir, wire, guard: _ => true), "guard claiming success without publishing is rejected");
    Check(Empty(dir), "empty guard cannot publish staging");

    async Task BrokenGuard(Func<Action, bool> guard, string name)
    {
        var directory = NewDir(); var source = new Wire(package);
        try { await Download(directory, source, guard: guard); throw new Exception("Inconsistent guard accepted: " + name); }
        catch (LinuxSignedPublicationUncertainException) { Check(true, name + " reports an uncertain published outcome"); }
        var final = Path.Combine(directory, "PitCrew-0.8.7-linux-x64.tar.gz");
        Check(File.ReadAllBytes(final).SequenceEqual(package) && Directory.EnumerateFiles(directory).Count() == 1,
            name + " preserves the published destination and leaves no temporary file");
    }
    await BrokenGuard(action => { action(); return false; }, "guard returns false after move");
    await BrokenGuard(action => { action(); throw new InvalidOperationException("fixture"); }, "guard throws after move");
    await BrokenGuard(action => { action(); action(); return true; }, "guard calls action twice");
    dir = NewDir(); wire = new Wire(package); var swallowedKeys = new Dictionary<string, byte[]> { [keyId] = publicKey };
    await Refused(async () => await Download(dir, wire, trust: () => swallowedKeys,
        guard: action => { swallowedKeys.Clear(); try { action(); } catch (InvalidDataException) { } return true; }),
        "guard cannot claim success after swallowing failed validation");
    Check(Empty(dir), "swallowed validation failure leaves no package or staging");

    async Task GuardRace(string name, Action change, Func<IReadOnlyDictionary<string, byte[]>>? trust = null,
        Func<DateTimeOffset>? time = null, Func<Version>? version = null, CancellationToken token = default)
    {
        var directory = NewDir(); var source = new Wire(package);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var pending = Task.Run(async () => await Download(directory, source, guard: action =>
        { entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(3))) throw new IOException("fixture timeout"); action(); return true; },
            trust: trust, time: time, current: version, token: token));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); change(); release.Set();
        await Refused(async () => await pending, name);
        Check(Empty(directory), name + " leaves no final or temporary file");
    }
    var liveKeys = new Dictionary<string, byte[]> { [keyId] = publicKey };
    await GuardRace("key revoked while publication guard waits", () => liveKeys.Clear(), trust: () => liveKeys);
    var liveTime = now;
    await GuardRace("offer expires while publication guard waits", () => liveTime = expires, time: () => liveTime);
    var liveVersion = new Version(0, 8, 6);
    await GuardRace("installed version changes while publication guard waits", () => liveVersion = new Version(0, 8, 7), version: () => liveVersion);
    using (var cts = new CancellationTokenSource())
        await GuardRace("cancellation while publication guard waits", () => cts.Cancel(), token: cts.Token);

    // Exercise the actual UI gate, the signed downloader's own total deadline, and the original
    // cancellation token independently. The unrelated holder must retain the gate throughout.
    dir = NewDir();
    using (var held = new ManualResetEventSlim())
    using (var release = new ManualResetEventSlim())
    using (var original = new CancellationTokenSource())
    using (var client = new HttpClient(new Wire(package)) { Timeout = Timeout.InfiniteTimeSpan })
    {
        var gate = new LinuxUpdatePublicationGate();
        Check(gate.TryBegin(out var ticket), "deadline guard captures a gate ticket");
        var holder = Task.Run(() => gate.TryPublish(ticket, () =>
        { held.Set(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new IOException("fixture timeout"); return true; }));
        try
        {
            Check(held.Wait(TimeSpan.FromSeconds(2)), "another publication holds the actual UI gate");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = Task.Run(() => LinuxSignedPackageDownload.DownloadAsync(offer, dir, keys, clock, installed,
                (action, deadline) => { entered.TrySetResult(); return gate.TryPublish(ticket, () => { action(); return true; }, deadline); },
                client, TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500), cancellationToken: original.Token));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Refused(async () => await result.WaitAsync(TimeSpan.FromSeconds(3)), "total deadline cancels actual gate wait");
            Check(!original.IsCancellationRequested && !holder.IsCompleted && Empty(dir),
                "total deadline removes staging without cancelling caller or releasing holder");

            var callerDir = NewDir();
            using var secondClient = new HttpClient(new Wire(package)) { Timeout = Timeout.InfiniteTimeSpan };
            var callerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callerResult = Task.Run(() => LinuxSignedPackageDownload.DownloadAsync(offer, callerDir, keys, clock, installed,
                (action, deadline) => { callerEntered.TrySetResult(); return gate.TryPublish(ticket, () => { action(); return true; }, deadline); },
                secondClient, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), cancellationToken: original.Token));
            await callerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            original.Cancel();
            await Refused(async () => await callerResult.WaitAsync(TimeSpan.FromSeconds(2)), "caller cancellation reaches actual signed gate wait");
            Check(!holder.IsCompleted && Empty(callerDir), "caller cancellation removes signed staging without releasing holder");
        }
        finally { release.Set(); }
        await holder;
    }

    // If a guard publishes and then fails on a deadline, preserve the final file and explicitly
    // report uncertainty rather than treating the operation as a safely aborted download.
    dir = NewDir();
    using (var client = new HttpClient(new Wire(package)) { Timeout = Timeout.InfiniteTimeSpan })
    {
        try
        {
            await Task.Run(() => LinuxSignedPackageDownload.DownloadAsync(offer, dir, keys, clock, installed,
                (action, deadline) => { action(); if (!deadline.WaitHandle.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("fixture timeout"); deadline.ThrowIfCancellationRequested(); return true; },
                client, TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500)));
            throw new Exception("late deadline unexpectedly succeeded");
        }
        catch (LinuxSignedPublicationUncertainException) { Check(true, "deadline after move reports uncertain publication"); }
        var files = Directory.GetFiles(dir);
        Check(files.Length == 1 && File.ReadAllBytes(files[0]).SequenceEqual(package), "late deadline preserves published bytes without staging");
    }

    dir = NewDir(); wire = new Wire(package) { StallHeaders = true };
    await Refused(async () => await Download(dir, wire, total: TimeSpan.FromMilliseconds(500), header: TimeSpan.FromMilliseconds(100), read: TimeSpan.FromMilliseconds(100)), "stalled headers reach their deadline");
    Check(Empty(dir), "header timeout leaves no file");
    dir = NewDir(); wire = new Wire(package) { StallBody = true };
    await Refused(async () => await Download(dir, wire, total: TimeSpan.FromMilliseconds(500), header: TimeSpan.FromMilliseconds(100), read: TimeSpan.FromMilliseconds(100)), "stalled body reaches its read deadline");
    Check(Empty(dir), "read timeout removes staging");
    dir = NewDir(); wire = new Wire(package) { Trickle = true };
    await Refused(async () => await Download(dir, wire, total: TimeSpan.FromMilliseconds(220), header: TimeSpan.FromMilliseconds(100), read: TimeSpan.FromMilliseconds(100)), "total deadline limits a continuously trickling body");
    Check(Empty(dir), "total timeout removes staging");
    Console.WriteLine($"{passed} passed; synthetic transport, in-memory keys and private test files only");
}
finally { Directory.Delete(root, true); }

sealed class Values : IProgress<int>
{
    public List<int> Items { get; } = [];
    public void Report(int value) => Items.Add(value);
}
sealed class EnvelopeWire(byte[] bytes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(bytes) });
}
sealed class Wire(byte[] bytes) : HttpMessageHandler
{
    public int Count, BytesRead;
    public bool UnknownLength, StallHeaders, StallBody, Trickle;
    public long? AdvertisedLength;
    public string? FinalUri, Uri, Authorization;
    public HttpStatusCode Status = HttpStatusCode.OK;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Count++; Uri = request.RequestUri?.AbsoluteUri; Authorization = request.Headers.Authorization?.ToString();
        if (StallHeaders) await Task.Delay(Timeout.Infinite, token);
        var content = new StreamContent(new DataStream(bytes, n => BytesRead += n, StallBody, Trickle));
        if (!UnknownLength) content.Headers.ContentLength = AdvertisedLength ?? bytes.Length;
        return new HttpResponseMessage(Status) { RequestMessage = FinalUri == null ? request : new HttpRequestMessage(HttpMethod.Get, FinalUri), Content = content };
    }
}
sealed class DataStream(byte[] bytes, Action<int> read, bool stall, bool trickle) : Stream
{
    private int _offset;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (stall) await Task.Delay(Timeout.Infinite, cancellationToken);
        if (trickle) await Task.Delay(20, cancellationToken);
        int count = Math.Min(buffer.Length, bytes.Length - _offset);
        if (trickle) count = Math.Min(count, 1);
        bytes.AsMemory(_offset, count).CopyTo(buffer); _offset += count; read(count); return count;
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
