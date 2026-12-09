using System.Net;
using System.Security.Cryptography;
using System.Text;
using PitCrewSharp.LinuxApp;
using PitCrewSharp.Services.Desktop;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
int passed = 0;
void Check(bool pass, string name)
{ if (!pass) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
var gate = new LinuxUpdatePublicationGate();
Check(gate.TryBegin(out var old) && gate.IsCurrent(old), "new update receives a current ticket");
var enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var finish = new ManualResetEventSlim();
var priorMove = Task.Run(() => gate.TryPublish(old, () =>
{
    enter.TrySetResult();
    if (!finish.Wait(TimeSpan.FromSeconds(3))) throw new Exception("fixture publication timeout");
    return true;
}));
await enter.Task.WaitAsync(TimeSpan.FromSeconds(2));
var close = gate.BeginCloseAsync();
Check(!close.IsCompleted && !gate.TryBegin(out _) && !gate.IsCurrent(old), "close intent invalidates old tickets before asynchronously waiting for prior move");
finish.Set();
Check(await priorMove && await Completed(close), "publication already holding gate completes before close drains");
gate.ResumeAfterFailedClose();
Check(!gate.IsCurrent(old) && !gate.TryPublish(old, () => true), "failed edit flush cannot revive an old download ticket");
Check(gate.TryBegin(out var fresh) && gate.IsCurrent(fresh) && gate.TryPublish(fresh, () => true), "failed close reopens publication for a fresh update");

using (var entered = new ManualResetEventSlim())
using (var release = new ManualResetEventSlim())
using (var cancellation = new CancellationTokenSource())
{
    var guarded = new LinuxUpdatePublicationGate();
    Check(guarded.TryBegin(out var ticket), "publication wait test receives a ticket");
    var holder = Task.Run(() => guarded.TryPublish(ticket, () =>
    {
        entered.Set();
        if (!release.Wait(TimeSpan.FromSeconds(5))) throw new Exception("fixture publication timeout");
        return true;
    }));
    try
    {
        Check(entered.Wait(TimeSpan.FromSeconds(3)), "publication holds gate for cancellation test");
        var invoked = 0;
        var waiter = Task.Run(() => guarded.TryPublish(ticket, () => { Interlocked.Increment(ref invoked); return true; }, cancellation.Token));
        cancellation.Cancel();
        try { await waiter.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("cancelled gate wait succeeded"); }
        catch (OperationCanceledException) { Check(true, "cancelled wait exits before another publication releases the gate"); }
        Check(!holder.IsCompleted && invoked == 0, "cancelled waiter neither publishes nor releases another publisher's gate");
        var drain = guarded.BeginCloseAsync();
        Check(!drain.IsCompleted, "close still waits for the original publication");
        release.Set();
        Check(await holder && await Completed(drain), "original publication and close complete in order after cancellation");
        guarded.ResumeAfterFailedClose();
        Check(guarded.TryBegin(out var next) && guarded.TryPublish(next, () => true), "gate remains usable after cancelled wait");
    }
    finally { release.Set(); }
}

using (var profile = new CancellationTokenSource())
using (var lifetime = new CancellationTokenSource())
{
    var scope = new LinuxUpdateCancellationScope(profile.Token, lifetime.Token);
    var captured = scope.Token;
    var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var callbackDone = new ManualResetEventSlim();
    using var registration = captured.Register(() => { callbackStarted.TrySetResult(); callbackDone.Wait(TimeSpan.FromSeconds(3)); });
    scope.Cancel();
    await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var disposal = scope.DisposeAsync().AsTask();
    Check(captured.IsCancellationRequested && !profile.IsCancellationRequested && !lifetime.IsCancellationRequested && !disposal.IsCompleted,
        "close cancels only update scope and waits to dispose until cancellation callback finishes");
    callbackDone.Set(); await disposal;
    Check(!profile.IsCancellationRequested && !lifetime.IsCancellationRequested, "edit/profile lifetime stays valid after failed close");
}

var directory = Directory.CreateTempSubdirectory("pitcrew-update-lifetime-test-").FullName;
try
{
    var bytes = Encoding.UTF8.GetBytes("Synthetic download; no executable content.");
    var hash = Convert.ToHexString(SHA256.HashData(bytes));
    var release = new LinuxUpdateResult(LinuxUpdateState.Available, "0.8.7", "https://pit.pitcrewdrive.nl/downloads/PitCrew-0.8.7-linux-x64.tar.gz", hash);
    using (var holding = new ManualResetEventSlim())
    using (var free = new ManualResetEventSlim())
    using (var cancelWait = new CancellationTokenSource())
    {
        var gated = new LinuxUpdatePublicationGate();
        Check(gated.TryBegin(out var ticket), "real download receives a publication ticket");
        var holder = Task.Run(() => gated.TryPublish(ticket, () =>
        {
            holding.Set();
            if (!free.Wait(TimeSpan.FromSeconds(5))) throw new Exception("fixture publication timeout");
            return true;
        }));
        try
        {
            Check(holding.Wait(TimeSpan.FromSeconds(3)), "another publication holds gate before real download");
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = Task.Run(() => LinuxUpdateCheck.DownloadAsync(release, directory, new Wire(bytes), move =>
            {
                waiting.TrySetResult();
                return gated.TryPublish(ticket, () => { cancelWait.Token.ThrowIfCancellationRequested(); move(); return true; }, cancelWait.Token);
            }, cancellationToken: cancelWait.Token));
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancelWait.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("cancelled download published"); }
            catch (OperationCanceledException) { Check(true, "real download exits on cancellation while gate remains held"); }
            Check(!holder.IsCompleted && !Directory.EnumerateFileSystemEntries(directory).Any(),
                "cancelled real download removes staging without releasing the other publication");
        }
        finally { free.Set(); }
        await holder;
    }
    using var profile = new CancellationTokenSource(); using var life = new CancellationTokenSource();
    var currentGate = new LinuxUpdatePublicationGate();
    Check(currentGate.TryBegin(out var pendingTicket), "in-flight download captures ticket");
    var scope = new LinuxUpdateCancellationScope(profile.Token, life.Token); var token = scope.Token;
    var blocked = new SlowWire(bytes);
    var task = LinuxUpdateCheck.DownloadAsync(release, directory, blocked,
        move => currentGate.TryPublish(pendingTicket, () => { token.ThrowIfCancellationRequested(); move(); return true; }), cancellationToken: token);
    await blocked.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var drain = currentGate.BeginCloseAsync(); scope.Cancel(); await drain;
    try { await task; throw new Exception("in-flight cancelled download succeeded"); }
    catch (OperationCanceledException) { Check(true, "closing cancels a real in-flight checksum download"); }
    await scope.DisposeAsync();
    Check(!Directory.EnumerateFileSystemEntries(directory).Any() && !profile.IsCancellationRequested,
        "cancelled in-flight download leaves no file and does not cancel the edit/profile token");
    currentGate.ResumeAfterFailedClose();
    Check(!currentGate.TryPublish(pendingTicket, () => true), "download from a failed close cannot publish later");
    Check(currentGate.TryBegin(out var nextTicket), "new download allowed after a failed close");
    var nextScope = new LinuxUpdateCancellationScope(profile.Token, life.Token);
    var result = await LinuxUpdateCheck.DownloadAsync(release, directory, new Wire(bytes),
        move => currentGate.TryPublish(nextTicket, () => { nextScope.Token.ThrowIfCancellationRequested(); move(); return true; }),
        cancellationToken: nextScope.Token);
    Check(File.ReadAllBytes(result).SequenceEqual(bytes), "fresh download works after failed close and retains exact bytes");
    await nextScope.DisposeAsync();
}
finally { Directory.Delete(directory, true); }
Console.WriteLine($"{passed} passed; synthetic transport and private temporary files only");

static async Task<bool> Completed(Task task) { await task; return true; }
sealed class Wire(byte[] bytes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(bytes) });
}
sealed class SlowWire(byte[] bytes) : HttpMessageHandler
{
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StreamContent(new SlowStream(bytes, Waiting)) });
}
sealed class SlowStream(byte[] bytes, TaskCompletionSource waiting) : Stream
{
    private bool _first = true;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_first) { _first = false; bytes.AsMemory().CopyTo(buffer); return bytes.Length; }
        waiting.TrySetResult(); await Task.Delay(Timeout.Infinite, cancellationToken); return 0;
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
