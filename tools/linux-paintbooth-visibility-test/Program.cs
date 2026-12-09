using System.Collections.Concurrent;
using System.Text.Json;
using PitCrewSharp.LinuxApp.PaintBooth;

if (args is ["--frame-scripts"])
{
    var origin = new Uri("http://127.0.0.1:4591/");
    Console.WriteLine(JsonSerializer.Serialize(new {
        hidden1 = PaintBoothFrameGate.Script(origin, true, 1),
        visible2 = PaintBoothFrameGate.Script(origin, false, 2),
        hidden3 = PaintBoothFrameGate.Script(origin, true, 3),
        visible4 = PaintBoothFrameGate.Script(origin, false, 4),
    }));
    return;
}

int passed = 0;
void Check(bool value, string name)
{
    if (!value) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
    passed++;
}
async Task Until(Func<bool> condition)
{
    for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(5);
    if (!condition()) throw new TimeoutException("Fixture did not reach expected state");
}

var calls = new ConcurrentQueue<long>();
using (var transient = new PaintBoothVisibilitySync(revision =>
{
    calls.Enqueue(revision);
    return calls.Count == 1 ? Task.FromException<bool>(new IOException("injected script failure")) : Task.FromResult(true);
}, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(10)))
{
    transient.Request();
    await Until(() => calls.Count == 2);
    await Task.Delay(40);
    Check(calls.SequenceEqual(new long[] { 1, 1 }), "a transient exception retries the same latest revision once");
}

int attempts = 0;
using (var neverWorks = new PaintBoothVisibilitySync(_ => { Interlocked.Increment(ref attempts); return Task.FromResult(false); },
    TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(10)))
{
    neverWorks.Request();
    await Until(() => Volatile.Read(ref attempts) == 3);
    await Task.Delay(70);
    Check(attempts == 3, "a false script acknowledgement stops after three attempts");
    neverWorks.Request();
    await Until(() => Volatile.Read(ref attempts) == 6);
    await Task.Delay(40);
    Check(attempts == 6, "a later visibility change may start a new bounded attempt series");
}

var timedOut = new ConcurrentQueue<TaskCompletionSource<bool>>();
using (var stalled = new PaintBoothVisibilitySync(_ =>
{
    var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    timedOut.Enqueue(pending);
    return pending.Task;
}, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(10)))
{
    stalled.Request();
    await Until(() => timedOut.Count == 3);
    await Task.Delay(100);
    Check(timedOut.Count == 3, "timeouts leave at most three pending script calls per unchanged revision");
    foreach (var pending in timedOut) pending.TrySetResult(false);
    await Task.Delay(80);
    Check(timedOut.Count == 3, "late failures do not retry an exhausted revision without a new request");
}

var revisions = new ConcurrentQueue<long>();
var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
using (var changed = new PaintBoothVisibilitySync(revision =>
{
    revisions.Enqueue(revision);
    return revision == 1 ? first.Task : Task.FromResult(true);
}, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(10)))
{
    changed.Request();
    await Until(() => revisions.Count == 1);
    changed.Request(); changed.Request();
    first.SetResult(false);
    await Until(() => revisions.Count == 2);
    await Task.Delay(40);
    Check(revisions.SequenceEqual(new long[] { 1, 3 }), "rapid changes coalesce and apply only the newest revision");
}

int disposedAttempts = 0;
var stopped = new PaintBoothVisibilitySync(_ => { Interlocked.Increment(ref disposedAttempts); return Task.FromResult(false); },
    TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(250));
stopped.Request();
await Until(() => Volatile.Read(ref disposedAttempts) == 1);
stopped.Dispose(); stopped.Request();
await Task.Delay(300);
Check(disposedAttempts == 1, "disposing during backoff cancels retries and refuses later requests");

int pendingAttempts = 0;
var pendingReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var disposedWhilePending = new PaintBoothVisibilitySync(_ => { Interlocked.Increment(ref pendingAttempts); return pendingReply.Task; },
    TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(10));
disposedWhilePending.Request();
await Until(() => Volatile.Read(ref pendingAttempts) == 1);
disposedWhilePending.Dispose();
pendingReply.SetResult(false);
await Task.Delay(120);
Check(pendingAttempts == 1, "disposing while a script is pending prevents retries");

var limitedCalls = new ConcurrentQueue<(long Revision, TaskCompletionSource<bool> Pending)>();
var resumed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
using (var limited = new PaintBoothVisibilitySync(revision =>
{
    if (revision != 1) { resumed.TrySetResult(revision); return Task.FromResult(true); }
    var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    limitedCalls.Enqueue((revision, pending));
    return pending.Task;
}, TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(5)))
{
    limited.Request();
    await Until(() => limitedCalls.Count == 3);
    await Task.Delay(60);
    for (int i = 0; i < 100; i++) limited.Request();
    await Task.Delay(60);
    Check(limitedCalls.Count == 3 && !resumed.Task.IsCompleted, "many requests cannot exceed three genuinely unfinished native calls");
    limitedCalls.First().Pending.SetResult(false);
    Check(await resumed.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 101, "free capacity resumes only the newest coalesced revision");
    foreach (var entry in limitedCalls.Skip(1)) entry.Pending.SetException(new IOException("late native failure"));
    await Task.Delay(60);
    Check(limitedCalls.Count == 3, "late completion of old attempts does not start extra calls");
}

var afterLimit = new ConcurrentQueue<TaskCompletionSource<bool>>();
int afterDisposeAttempts = 0;
var disposeLimited = new PaintBoothVisibilitySync(_ =>
{
    Interlocked.Increment(ref afterDisposeAttempts);
    var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    afterLimit.Enqueue(pending);
    return pending.Task;
}, TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(5));
disposeLimited.Request();
await Until(() => afterLimit.Count == 3);
await Task.Delay(60);
disposeLimited.Request(); disposeLimited.Dispose();
foreach (var pending in afterLimit) pending.SetResult(false);
await Task.Delay(100);
Check(afterDisposeAttempts == 3, "releasing capacity after disposal cannot start a native call");

using var releaseStartingCall = new ManualResetEventSlim(false);
var enteredStartingCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int synchronizedCalls = 0;
var serializedDispose = new PaintBoothVisibilitySync(_ =>
{
    Interlocked.Increment(ref synchronizedCalls);
    enteredStartingCall.SetResult();
    releaseStartingCall.Wait();
    return Task.FromResult(true);
}, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(10));
var starting = Task.Factory.StartNew(serializedDispose.Request, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
await enteredStartingCall.Task.WaitAsync(TimeSpan.FromSeconds(2));
var disposing = Task.Factory.StartNew(serializedDispose.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
try
{
    await Task.Delay(40);
    Check(!disposing.IsCompleted, "dispose waits for an already starting native call to return its task");
}
finally { releaseStartingCall.Set(); }
await Task.WhenAll(starting, disposing).WaitAsync(TimeSpan.FromSeconds(2));
serializedDispose.Request();
await Task.Delay(40);
Check(synchronizedCalls == 1, "no native call starts after dispose returns");
Console.WriteLine($"{passed} passed; synthetic delegates only.");
