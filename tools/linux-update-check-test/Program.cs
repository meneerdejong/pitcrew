using System.Net;
using System.Text.Json;
using System.Security.Cryptography;
using PitCrewSharp.Services.Desktop;

if (args.Length == 1 && args[0] == "--fsync-fault")
{
    var temp = Directory.CreateTempSubdirectory("pitcrew-download-fsync-");
    try
    {
        var bytes = "synthetic checksum download"u8.ToArray();
        var release = new LinuxUpdateResult(LinuxUpdateState.Available, "0.8.7", "https://pit.pitcrewdrive.nl/downloads/PitCrew-0.8.7-linux-x64.tar.gz", Convert.ToHexString(SHA256.HashData(bytes)));
        try
        {
            await LinuxUpdateCheck.DownloadAsync(release, temp.FullName, new PackageServer(bytes), move => { move(); return true; });
            throw new Exception("Injected fsync error did not abort download");
        }
        catch (IOException)
        {
            if (Directory.EnumerateFileSystemEntries(temp.FullName).Any()) throw new Exception("Failed download left a file");
            Console.WriteLine("PASS checksum download refuses fsync error and removes temporary file");
        }
    }
    finally { temp.Delete(recursive: true); }
    return;
}

var handler = new FakeServer();
using var client = new HttpClient(handler);
const string current = "0.8.6";
var passed = 0;
void Check(bool value, string name) { if (!value) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
string Payload(string version = "0.8.7", string platform = "linux-x64", string? url = null, string? sha = null) =>
    JsonSerializer.Serialize(new { success = true, platform, available = true, version,
        download_url = url ?? $"https://pit.pitcrewdrive.nl/downloads/PitCrew-{version}-linux-x64.tar.gz", sha256 = sha ?? new string('a', 64) });
async Task<LinuxUpdateResult> Run(string body, HttpStatusCode status = HttpStatusCode.OK)
{ handler.Body = body; handler.Status = status; return await LinuxUpdateCheck.CheckAsync(client, "https://api.example", current, CancellationToken.None); }
Check((await Run(Payload())).State == LinuxUpdateState.Available, "newer verified Linux release is reported");
Check(handler.Method == HttpMethod.Get && handler.Path == "/api/update/linux-x64" && handler.Authorization == null, "only an anonymous metadata GET is made");
Check((await Run(Payload("0.8.6"))).State == LinuxUpdateState.Current, "matching version is current");
Check((await Run(Payload("0.8.5"))).State == LinuxUpdateState.Current, "newer installed version is current");
Check((await Run("{}", HttpStatusCode.NotFound)).State == LinuxUpdateState.Unknown, "old server without Linux channel stays unknown");
Check((await Run("{\"success\":true,\"platform\":\"linux-x64\",\"available\":false}")).State == LinuxUpdateState.Unknown, "unconfigured channel stays unknown");
Check((await Run(Payload(platform: "windows"))).State == LinuxUpdateState.Unknown, "Windows metadata cannot claim Linux support");
Check((await Run(Payload(url: "https://pit.pitcrewdrive.nl/downloads/PitCrew-0.8.7-Setup.msi"))).State == LinuxUpdateState.Unknown, "Windows installer is refused");
Check((await Run(Payload(url: "https://evil.example/downloads/PitCrew-0.8.7-linux-x64.tar.gz"))).State == LinuxUpdateState.Unknown, "untrusted download host is refused");
Check((await Run(Payload(url: "https://pit.pitcrewdrive.nl/downloads/PitCrew-0.8.7-linux-x64.tar.gz?x=1"))).State == LinuxUpdateState.Unknown, "unexpected download query is refused");
Check((await Run(Payload(sha: "not-a-sha256"))).State == LinuxUpdateState.Unknown, "invalid SHA-256 is refused");
Check((await Run(Payload(version: "0.8.7-rc1"))).State == LinuxUpdateState.Unknown, "unsupported prerelease remains unknown");
Check((await Run(Payload(version: "0.08.7"))).State == LinuxUpdateState.Unknown, "version components with leading zeros are refused");
Check((await Run(Payload(version: "1000000000.2.3"))).State == LinuxUpdateState.Unknown, "version components longer than nine digits are refused");
Check((await Run(Payload(version: "999999999.999999999.999999999"))).State == LinuxUpdateState.Available, "the largest supported version components are accepted");
Check((await Run("{broken")).State == LinuxUpdateState.Unknown, "malformed JSON remains unknown");
Check((await Run(Payload().Replace("\"available\":true", "\"available\":false,\"available\":true"))).State == LinuxUpdateState.Unknown,
    "duplicate metadata fields are refused even if the last value is valid");
Check((await Run(Payload().Replace("\"success\":true", "\"success\":true,\"extra\":1,\"extra\":2"))).State == LinuxUpdateState.Unknown,
    "duplicate extension fields are refused");
var boundary = Payload() + new string(' ', 16 * 1024 - System.Text.Encoding.UTF8.GetByteCount(Payload()));
Check((await Run(boundary)).State == LinuxUpdateState.Available, "metadata at exactly the byte limit is accepted");
Check((await Run(boundary + " ")).State == LinuxUpdateState.Unknown, "metadata one byte beyond the limit is refused");
var excessive = new ProbeMetadata(new byte[24 * 1024]);
using (var excessiveClient = new HttpClient(excessive))
    Check((await LinuxUpdateCheck.CheckAsync(excessiveClient, "https://api.example", current, CancellationToken.None)).State == LinuxUpdateState.Unknown
          && excessive.BytesRead <= 16 * 1024 + 1, "unbounded chunked metadata is stopped at the byte limit");
var advertised = new ProbeMetadata(new byte[24 * 1024], advertise: true);
using (var advertisedClient = new HttpClient(advertised))
    Check((await LinuxUpdateCheck.CheckAsync(advertisedClient, "https://api.example", current, CancellationToken.None)).State == LinuxUpdateState.Unknown
          && advertised.BytesRead == 0, "an oversized content length is rejected before reading");
var delayedMetadata = new SlowPackage("{"u8.ToArray());
using (var slowClient = new HttpClient(delayedMetadata) { Timeout = Timeout.InfiniteTimeSpan })
    Check((await LinuxUpdateCheck.CheckAsync(slowClient, "https://api.example", current, TimeSpan.FromMilliseconds(100), CancellationToken.None)).State == LinuxUpdateState.Unknown,
          "the metadata deadline also covers stalled response bodies");
var interruptedMetadata = new SlowPackage("{"u8.ToArray());
using (var slowClient = new HttpClient(interruptedMetadata) { Timeout = Timeout.InfiniteTimeSpan })
using (var interrupt = new CancellationTokenSource())
{
    var operation = LinuxUpdateCheck.CheckAsync(slowClient, "https://api.example", current, interrupt.Token);
    await interruptedMetadata.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
    interrupt.Cancel();
    try { await operation; throw new Exception("metadata stream cancellation ignored"); }
    catch (OperationCanceledException) { Check(true, "profile cancellation interrupts a stalled metadata body"); }
}
using var canceled = new CancellationTokenSource(); canceled.Cancel();
try { await LinuxUpdateCheck.CheckAsync(client, "https://api.example", current, canceled.Token); throw new Exception("cancellation ignored"); }
catch (OperationCanceledException) { Check(true, "profile cancellation stops the check"); }
var order = new LinuxUpdateCheckOrder(); var oldCheck = order.Begin();
var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var applied = false;
var late = Task.Run(async () => { await gate.Task; if (order.IsCurrent(oldCheck)) applied = true; });
order.Invalidate(); // The user started a download before this response completed.
gate.SetResult(); await late;
Check(!applied, "late metadata cannot replace download progress");
var ui = new LinuxUpdateInteraction();
Check(ui.TryBeginCheck(out var checking) && !ui.CanCheck, "a pending check disables another check");
Check(ui.TryBeginDownload() && !ui.CanCheck && !ui.CanApplyCheck(checking), "starting folder selection invalidates the old check");
ui.EndCheck();
Check(!ui.CanCheck && !ui.TryBeginCheck(out _) && !ui.TryBeginDownload(),
    "a late check cannot re-enable checks or a second download while the download is active");
ui.EndDownload();
var freshStarted = ui.TryBeginCheck(out var fresh);
Check(freshStarted && ui.CanApplyCheck(fresh), "a check is possible again after the download ends");
ui.Invalidate();
Check(!ui.CanApplyCheck(fresh), "switching profiles rejects a late answer");
ui.EndCheck();

var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var directory = Path.Combine(home, ".cache", "pitcrew-linux-update-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var bytes = System.Text.Encoding.UTF8.GetBytes("Synthetic package; no executable content.");
    var digest = Convert.ToHexString(SHA256.HashData(bytes));
    var release = new LinuxUpdateResult(LinuxUpdateState.Available, "0.8.7", "https://pit.pitcrewdrive.nl/downloads/PitCrew-0.8.7-linux-x64.tar.gz", digest);
    var destination = Path.Combine(directory, "PitCrew-0.8.7-linux-x64.tar.gz");
    static bool Publish(Action action) { action(); return true; }
    var wire = new PackageServer(bytes);
    var saved = await LinuxUpdateCheck.DownloadAsync(release, directory, wire, Publish);
    Check(saved == destination && File.ReadAllBytes(saved).SequenceEqual(bytes), "verified package appears in the chosen folder");
    Check(wire.Path == "/downloads/PitCrew-0.8.7-linux-x64.tar.gz" && wire.Authorization == null, "download does not send account authorization");
    Check(OperatingSystem.IsLinux() && File.GetUnixFileMode(saved) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "downloaded package has private permissions");
    try { await LinuxUpdateCheck.DownloadAsync(release, directory, new PackageServer(bytes), Publish); throw new Exception("overwrite accepted"); }
    catch (IOException) { Check(File.ReadAllBytes(destination).SequenceEqual(bytes), "an existing file is never overwritten"); }
    File.Delete(destination);
    try { await LinuxUpdateCheck.DownloadAsync(release with { Sha256 = new string('0', 64) }, directory, new PackageServer(bytes), Publish); throw new Exception("bad checksum accepted"); }
    catch (IOException) { Check(!File.Exists(destination) && !Directory.EnumerateFiles(directory).Any(), "checksum failure leaves no package or partial file"); }
    try { await LinuxUpdateCheck.DownloadAsync(release, directory, new PackageServer(bytes) { Status = HttpStatusCode.Redirect }, Publish); throw new Exception("redirect accepted"); }
    catch (IOException) { Check(!Directory.EnumerateFiles(directory).Any(), "redirects do not publish a file"); }
    try { await LinuxUpdateCheck.DownloadAsync(release, directory, new PackageServer(bytes) { ClaimedSize = bytes.Length + 1 }, Publish); throw new Exception("truncated package accepted"); }
    catch (IOException) { Check(!Directory.EnumerateFiles(directory).Any(), "a truncated response is removed"); }
    try { await LinuxUpdateCheck.DownloadAsync(release, directory, new PackageServer(bytes) { ClaimedSize = 1536L * 1024 * 1024 + 1 }, Publish); throw new Exception("oversized package accepted"); }
    catch (IOException) { Check(!Directory.EnumerateFiles(directory).Any(), "oversized packages are refused"); }
    var badWire = new PackageServer(bytes);
    try { await LinuxUpdateCheck.DownloadAsync(release with { DownloadUrl = "https://evil.example/file" }, directory, badWire, Publish); throw new Exception("untrusted metadata accepted"); }
    catch (ArgumentException) { Check(badWire.Path == null, "untrusted release metadata never reaches the network"); }
    using var stop = new CancellationTokenSource(); stop.Cancel();
    try { await LinuxUpdateCheck.DownloadAsync(release, directory, new PackageServer(bytes), Publish, cancellationToken: stop.Token); throw new Exception("cancel ignored"); }
    catch (OperationCanceledException) { Check(!Directory.EnumerateFiles(directory).Any(), "cancellation leaves no partial package"); }
    try { await LinuxUpdateCheck.DownloadAsync(release, directory, new PackageServer(bytes), _ => false); throw new Exception("profile change ignored"); }
    catch (OperationCanceledException) { Check(!Directory.EnumerateFiles(directory).Any(), "a profile switch immediately before publication prevents the final file"); }
    using var interrupted = new CancellationTokenSource();
    var slow = new SlowPackage(bytes);
    var pending = LinuxUpdateCheck.DownloadAsync(release, directory, slow, Publish, cancellationToken: interrupted.Token);
    await slow.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(!File.Exists(destination) && Directory.EnumerateFiles(directory).Count() == 1, "an incomplete download is never visible under its final name");
    interrupted.Cancel();
    try { await pending; throw new Exception("stream cancellation ignored"); }
    catch (OperationCanceledException) { Check(!Directory.EnumerateFiles(directory).Any(), "cancelling an active stream deletes its partial file"); }
}
finally { Directory.Delete(directory, true); }
Console.WriteLine($"{passed} passed");

internal sealed class FakeServer : HttpMessageHandler
{
    public string Body = "{}";
    public HttpStatusCode Status = HttpStatusCode.OK;
    public HttpMethod? Method;
    public string? Path, Authorization;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Method = request.Method; Path = request.RequestUri?.AbsolutePath;
        Authorization = request.Headers.Authorization?.ToString();
        return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
    }
}

internal sealed class PackageServer(byte[] bytes) : HttpMessageHandler
{
    public HttpStatusCode Status = HttpStatusCode.OK;
    public long? ClaimedSize;
    public string? Path, Authorization;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Path = request.RequestUri?.AbsolutePath;
        Authorization = request.Headers.Authorization?.ToString();
        var content = new ByteArrayContent(bytes);
        if (ClaimedSize.HasValue) content.Headers.ContentLength = ClaimedSize;
        return Task.FromResult(new HttpResponseMessage(Status) { RequestMessage = request, Content = content });
    }
}

internal sealed class SlowPackage(byte[] bytes) : HttpMessageHandler
{
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StreamContent(new SlowStream(bytes, Waiting)) });
}

internal sealed class ProbeMetadata(byte[] bytes, bool advertise = false) : HttpMessageHandler
{
    public int BytesRead;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var stream = new CountingStream(bytes, count => BytesRead += count);
        var content = new StreamContent(stream);
        if (advertise) content.Headers.ContentLength = bytes.Length;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
    }
}

internal sealed class CountingStream(byte[] bytes, Action<int> observed) : Stream
{
    private int _position;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var count = Math.Min(buffer.Length, bytes.Length - _position);
        bytes.AsMemory(_position, count).CopyTo(buffer);
        _position += count; observed(count);
        return ValueTask.FromResult(count);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class SlowStream(byte[] bytes, TaskCompletionSource waiting) : Stream
{
    private bool _first = true;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (_first) { _first = false; bytes.AsMemory().CopyTo(buffer); return bytes.Length; }
        waiting.TrySetResult();
        await Task.Delay(Timeout.Infinite, token);
        return 0;
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
