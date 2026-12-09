using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using PitCrewSharp.Services;

if (args.Length >= 2 && args[0] == "--fake-native-host") return await FakeNativeHost.Run(args[1]);
if (args.Length >= 2 && args[0] == "--real-native-probe") return await RealNativeProbe.Run(args[1]);
if (args.Length >= 3 && args[0] == "--installed-user-probe") return await InstalledUserProbe.Run(args[1], args[2]);
if (args.Length >= 4 && args[0] == "--upgrade-user-probe") return await UpgradeUserProbe.Run(args[1], args[2], args[3]);
if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PITCREW_LINUX_VR_TEST") != "1")
    throw new InvalidOperationException("Run only in the isolated Linux test container with PITCREW_LINUX_VR_TEST=1.");
// These are explicitly managed contract/lifecycle tests using a fake compositor backend.
// They do not prove that SteamVR, a compositor, a GPU or a physical headset is working.
var results = new List<object>();
int failures = 0;
void Check(string name, bool okay, string? detail = null)
{
    Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}{(detail == null ? "" : ": " + detail)}");
    results.Add(new { name, passed = okay, detail }); if (!okay) failures++;
}
async Task Run(string name, Func<Task> action)
{
    try { await action(); }
    catch (Exception error) { Check(name, false, error.ToString()); }
}
await Run("native VR preferences", () => { VrPreferencesTests.Run(Check); return Task.CompletedTask; });
await Run("actual owned child and mock pipe protocol", () => NativePipeTests.Run(Check));
await Run("bounded frame queue", async () =>
{
    var backend = new FakeBackend();
    await using var service = new LinuxVrOverlayService(backend);
    Check("An inactive VR service rejects frames without contacting a compositor", !service.UpdateHudTexture(new byte[4], 1, 1) && backend.StartCalls == 0);
    await service.ApplyOptionsAsync(new() { HudWidthMeters = float.NaN, HudDistance = float.PositiveInfinity, HudAlpha = -1, DashboardWidthMeters = 100 });
    Check("Starting the real service invokes its backend once", await service.StartAsync() && await service.StartAsync() && backend.StartCalls == 1);
    Check("Invalid UI options reach the backend only as finite bounded values", backend.StartOptions is { HudWidthMeters: .8f, HudDistance: 2f, HudAlpha: 0f, DashboardWidthMeters: 5f });
    await Until(() => backend.PollCalls > 0);
    long generation = service.ContentGeneration;
    service.UpdateHudTexture([1, 2, 3, 4], 1, 1, generation);
    byte[] last = [9, 8, 7, 6];
    service.UpdateHudTexture(last, 1, 1, generation); last[0] = 99;
    service.UpdateDashboardTexture([5, 4, 3, 2], 1, 1, generation);
    Check("Bad texture dimensions, truncated RGBA and stale frames are rejected before native IO",
        !service.UpdateHudTexture([1], 4096, 4096, generation)
        && !service.UpdateHudTexture([1], 1, 1, generation)
        && !service.UpdateHudTexture(new byte[4], 1, 1, generation - 1));
    backend.Push(Events());
    await Until(() => backend.Frames.Count == 2);
    var frames = backend.Frames.ToArray();
    Check("Latest-only HUD submission owns its pixel copy and keeps the independent dashboard frame",
        frames.Length == 2 && frames.Single(frame => !frame.Dashboard).Pixels.SequenceEqual(new byte[] { 9, 8, 7, 6 })
        && frames.Single(frame => frame.Dashboard).Pixels.SequenceEqual(new byte[] { 5, 4, 3, 2 }));
    await service.RecenterAsync();
    Check("Recenter reaches an active backend", backend.RecenterCalls == 1);
    await service.StopAsync();
    Check("Stopping invalidates content and rejects later texture work", !service.IsSessionActive && service.ContentGeneration > generation && !service.UpdateHudTexture(new byte[4], 1, 1));
});
await Run("pooled frame ownership", async () =>
{
    var backend = new FakeBackend(); var pool = new TrackingFramePool();
    await using var service = new LinuxVrOverlayService(backend, pool);
    await service.StartAsync(); await Until(() => backend.PollCalls > 0);
    service.UpdateHudTexture([1, 2, 3, 4], 1, 1);
    service.UpdateHudTexture([5, 6, 7, 8], 1, 1);
    Check("Coalescing returns the retired pooled frame exactly once with clearing requested", pool.Returned == 1 && pool.Outstanding == 1 && pool.AllReturnsCleared && !pool.DoubleReturn);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    byte[]? borrowed = null;
    backend.SubmitOverride = async (_, pixels) => { borrowed = pixels; entered.TrySetResult(); await release.Task; };
    backend.Push(Events()); await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check("An in-flight submission borrows an outstanding pool buffer with unused canary slack", borrowed != null && borrowed.Length > 4 && borrowed[4] == 0xcd && pool.Contains(borrowed));
    service.UpdateDashboardTexture([9, 10, 11, 12], 1, 1);
    await service.ClearContentAsync();
    Check("Privacy clearing returns queued frames while retaining a buffer still borrowed by native IO", pool.Outstanding == 1 && borrowed != null && pool.Contains(borrowed) && borrowed[0] == 5);
    release.TrySetResult(); await Until(() => pool.Outstanding == 0);
    Check("After native IO completes every retired frame is returned once and zeroed", pool.Rented == pool.Returned && pool.AllReturnsCleared && pool.AllReturnedBytesZero && !pool.DoubleReturn);
    Check("The backend fixture records only logical RGBA bytes and excludes pooled slack", backend.Frames.Single().Pixels.SequenceEqual(new byte[] { 5, 6, 7, 8 }));
});
await Run("dashboard acknowledgement fences", async () =>
{
    var backend = new FakeBackend();
    await using var service = new LinuxVrOverlayService(backend);
    var acknowledgements = new ConcurrentQueue<LinuxVrDashboardFrameSubmitted>(); service.DashboardFrameSubmitted += acknowledgements.Enqueue;
    await service.StartAsync(); await Until(() => backend.PollCalls > 0);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    backend.SubmitOverride = async (_, _) => { entered.TrySetResult(); await release.Task; };
    service.UpdateDashboardTexture([1, 2, 3, 4], 1, 1, service.ContentGeneration, 21);
    service.UpdateDashboardTexture([5, 6, 7, 8], 1, 1, service.ContentGeneration, 22); backend.Push(Events());
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check("A held native dashboard submission emits no early layout acknowledgement", acknowledgements.IsEmpty);
    release.TrySetResult(); await Until(() => acknowledgements.Count == 1);
    Check("Only the newest coalesced dashboard layout is acknowledged after native acceptance", acknowledgements.Single().LayoutRevision == 22);
    await Until(() => backend.PollCalls >= 2);
    entered = new(TaskCreationOptions.RunContinuationsAsynchronously); release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    service.UpdateDashboardTexture([9, 8, 7, 6], 1, 1, service.ContentGeneration, 23); backend.Push(Events());
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); await service.ClearContentAsync();
    release.TrySetResult(); await Until(() => backend.PollCalls >= 3);
    Check("A held old-generation dashboard frame cannot acknowledge a layout after privacy clear", acknowledgements.Count == 1);
    int attempts = 0; backend.SubmitOverride = (_, _) => Interlocked.Increment(ref attempts) == 1
        ? Task.FromException(new LinuxVrException(LinuxVrStatusKind.Active, -108, "controlled GPU busy")) : Task.CompletedTask;
    service.UpdateDashboardTexture([3, 4, 5, 6], 1, 1, service.ContentGeneration, 24); backend.Push(Events());
    await Until(() => backend.PollCalls >= 4);
    Check("GPU backpressure emits no layout acknowledgement before the retry succeeds", acknowledgements.Count == 1);
    backend.Push(Events()); await Until(() => acknowledgements.Count == 2);
    Check("The successful GPU retry acknowledges its retained current layout exactly once", acknowledgements.Last().LayoutRevision == 24 && attempts == 2);
    await Until(() => backend.PollCalls >= 5);
    backend.SubmitOverride = (_, _) => Task.FromException(new LinuxVrException(LinuxVrStatusKind.Active, -107, "controlled stale generation"));
    service.UpdateDashboardTexture([7, 8, 9, 10], 1, 1, service.ContentGeneration, 25); backend.Push(Events());
    await Until(() => backend.PollCalls >= 6);
    Check("A native stale-frame skip acknowledges no layout and keeps the service active", acknowledgements.Count == 2 && service.IsSessionActive);
});
await Run("content and input privacy barrier", async () =>
{
    var backend = new FakeBackend();
    await using var service = new LinuxVrOverlayService(backend);
    int inputs = 0, keyboards = 0;
    string? lastKeyboardText = null;
    service.DashboardInput += _ => throw new InvalidOperationException("controlled UI callback failure");
    service.DashboardInput += _ => Interlocked.Increment(ref inputs);
    service.KeyboardResult += result => { lastKeyboardText = result.Text; Interlocked.Increment(ref keyboards); };
    await service.StartAsync(); await Until(() => backend.PollCalls > 0);
    long old = service.ContentGeneration;
    service.UpdateHudTexture([1, 2, 3, 4], 1, 1, old);
    await service.ClearContentAsync();
    long current = service.ContentGeneration;
    Check("Profile clearing advances the native generation and drops queued old textures", current > old && backend.ClearGenerations.Last() == current);
    await service.ShowKeyboardAsync("ignored", false, false, 20, old);
    await service.ShowKeyboardAsync("fixture", true, false, 20, current);
    Check("Keyboard requests retain password mode and reject a stale UI generation", backend.Keyboards.Count == 1 && backend.Keyboards.Single() is { Password: true, Generation: var value } && value == current);
    backend.Push(Events(input: [new(LinuxVrDashboardInputKind.Down, 1, 1, 0, old)], keyboard: [new("old-profile", old, false)]));
    await Until(() => backend.PollCalls >= 2);
    Check("A late compositor reply cannot deliver the old profile's input, text or queued pixels", inputs == 0 && keyboards == 0 && backend.Frames.IsEmpty);
    backend.Push(Events(input: [new(LinuxVrDashboardInputKind.Up, 1, 1, 0, current)], keyboard: [new("current", current, false, backend.Keyboards.Single().RequestId)]));
    await Until(() => inputs == 1 && keyboards == 1);
    Check("Current input survives a failing subscriber without stopping the VR session", service.IsSessionActive && inputs == 1 && keyboards == 1);
    await service.ShowKeyboardAsync("first field", false, false, 30, current, requestId: 101);
    await service.ShowKeyboardAsync("second field", false, false, 30, current, requestId: 102);
    int beforeOldRequest = backend.Keyboards.Count;
    await service.ShowKeyboardAsync("late first field request", false, false, 30, current, requestId: 101);
    Check("A reordered older keyboard request cannot reopen the previous field", backend.Keyboards.Count == beforeOldRequest);
    backend.Push(Events(keyboard: [new("wrong field", current, false, 101), new("right field", current, false, 102)]));
    await Until(() => keyboards >= 2);
    Check("A late keyboard result from the same profile cannot overwrite a newer field request", keyboards == 2 && lastKeyboardText == "right field");
    await service.ShowKeyboardAsync("third field", false, false, 30, current, requestId: 103);
    backend.Push(Events(keyboard: [new("", current, true, 102), new("third field", current, false, 103)]));
    await Until(() => keyboards == 3);
    Check("A stale keyboard cancellation cannot cancel the current field", lastKeyboardText == "third field");
    await service.ShowKeyboardAsync("cancel on disable", false, false, 30, current, requestId: 104);
    int keyboardRequests = backend.Keyboards.Count;
    await service.ApplyOptionsAsync(new() { DashboardEnabled = false });
    Check("Disabling an outstanding dashboard keyboard emits one empty cancellation", keyboards == 4 && lastKeyboardText == "");
    await service.ShowKeyboardAsync("ignored", false, false, 20, current);
    Check("Disabling the dashboard prevents further dashboard textures and keyboard requests",
        !service.UpdateDashboardTexture(new byte[4], 1, 1, current) && backend.Keyboards.Count == keyboardRequests && backend.AppliedOptions?.DashboardEnabled == false);
});
await Run("GPU backpressure and keyboard retirement", async () =>
{
    var backend = new FakeBackend();
    await using var service = new LinuxVrOverlayService(backend);
    await service.StartAsync(); await Until(() => backend.PollCalls > 0);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int attempts = 0;
    backend.SubmitOverride = async (_, _) =>
    {
        if (Interlocked.Increment(ref attempts) == 1)
        {
            entered.TrySetResult(); await release.Task;
            throw new LinuxVrException(LinuxVrStatusKind.Active, -108, "controlled GPU backpressure");
        }
    };
    service.UpdateHudTexture([1, 2, 3, 4], 1, 1); backend.Push(Events());
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    service.UpdateHudTexture([9, 8, 7, 6], 1, 1); release.TrySetResult();
    await Until(() => backend.PollCalls >= 2); backend.Push(Events());
    await Until(() => backend.Frames.Count == 1);
    Check("A busy GPU cannot requeue an old frame over a newer queued frame", backend.Frames.Single().Pixels.SequenceEqual(new byte[] { 9, 8, 7, 6 }));
    attempts = 0; backend.SubmitOverride = (_, _) =>
        Interlocked.Increment(ref attempts) == 1 ? Task.FromException(new LinuxVrException(LinuxVrStatusKind.Active, -108, "controlled GPU backpressure")) : Task.CompletedTask;
    await Until(() => backend.PollCalls >= 3);
    service.UpdateHudTexture([5, 6, 7, 8], 1, 1); backend.Push(Events());
    await Until(() => backend.PollCalls >= 4); backend.Push(Events());
    await Until(() => backend.Frames.Count == 2);
    Check("A busy GPU retries the latest retained frame when no replacement exists", attempts == 2 && backend.Frames.Last().Pixels.SequenceEqual(new byte[] { 5, 6, 7, 8 }) && service.IsSessionActive);
    LinuxVrKeyboardResult? result = null; service.KeyboardResult += value => result = value;
    backend.KeyboardError = new LinuxVrException(LinuxVrStatusKind.Active, -107, "controlled keyboard retirement");
    await service.ShowKeyboardAsync("fixture", false, false, 30, service.ContentGeneration, requestId: 301);
    Check("A retired native keyboard request completes as a typed cancellation", result is { Canceled: true, Text: "", RequestId: 301 } && service.IsSessionActive);
});
await Run("stop versus startup and queued restart", async () =>
{
    var backend = new FakeBackend { BlockStartup = true };
    await using var service = new LinuxVrOverlayService(backend);
    var states = new ConcurrentQueue<LinuxVrStatusKind>(); service.StatusChanged += status => states.Enqueue(status.Kind);
    var first = service.StartAsync(); await backend.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var queued = service.StartAsync();
    var elapsed = Stopwatch.StartNew(); await service.StopAsync();
    Check("Stop retires a blocked external startup within its bounded abort window", elapsed.Elapsed < TimeSpan.FromSeconds(4.5) && backend.Aborts > 0);
    Check("A queued old Start cannot resurrect VR after Stop", !await first && !await queued && !service.IsSessionActive && !states.Contains(LinuxVrStatusKind.Active) && backend.StartCalls == 1);
    backend.BlockStartup = false;
    Check("An explicit new Start can recover after the stopped startup", await service.StartAsync() && backend.StartCalls == 2);
});
await Run("owned keyboard cancellation", async () =>
{
    var backend = new FakeBackend(); await using var service = new LinuxVrOverlayService(backend);
    var results = new ConcurrentQueue<LinuxVrKeyboardResult>(); service.KeyboardResult += results.Enqueue;
    await service.StartAsync(); await Until(() => backend.PollCalls > 0);
    long generation = service.ContentGeneration;
    await service.ShowKeyboardAsync("field A", false, false, 30, generation, 401);
    await service.CancelKeyboardAsync(generation, 401);
    Check("Canceling the current owned keyboard closes its backend dialog and emits the matching cancellation", backend.OwnedKeyboard == null
        && results.Count == 1 && results.Single() is { Canceled: true, RequestId: 401, Text: "" });
    await service.ShowKeyboardAsync("field A again", false, false, 30, generation, 402);
    await service.ShowKeyboardAsync("field B", false, false, 30, generation, 403);
    await service.CancelKeyboardAsync(generation, 402);
    backend.Push(Events(keyboard: [new("B result", generation, false, 403)]));
    await Until(() => results.Count == 2);
    Check("A late cancellation for A leaves B's dialog and matching result intact", backend.OwnedKeyboard == (generation, 403) && results.Last() is { Canceled: false, RequestId: 403, Text: "B result" });
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    backend.ShowOverride = async () => { entered.TrySetResult(); await release.Task; };
    var showing = service.ShowKeyboardAsync("held field", false, false, 30, generation, 404);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var canceling = service.CancelKeyboardAsync(generation, 404);
    Check("Cancel cannot overtake a held Show before its owned native request is issued", !canceling.IsCompleted && backend.OwnedKeyboard == (generation, 403));
    release.TrySetResult(); await Task.WhenAll(showing, canceling).WaitAsync(TimeSpan.FromSeconds(2));
    Check("A canceled held Show cannot reopen its dialog after cancellation completes", backend.OwnedKeyboard == null && backend.CancelKeyboards.Last() == (generation, 404)
        && results.Last() is { Canceled: true, RequestId: 404 });
});
await Run("failure status and runtime quit", async () =>
{
    var backend = new FakeBackend { StartupError = new LinuxVrException(LinuxVrStatusKind.RuntimeUnavailable, 110, "controlled missing runtime") };
    await using var service = new LinuxVrOverlayService(backend);
    Check("A missing runtime remains an explicit unavailable status rather than a working overlay", !await service.StartAsync() && service.Status.Kind == LinuxVrStatusKind.RuntimeUnavailable && service.Status.NativeError == 110 && !service.IsOverlayActive);
    backend.StartupError = null;
    Check("A corrected runtime can be retried without recreating the UI service", await service.StartAsync());
    backend.Push(Events(quit: true));
    await Until(() => service.QuitRequested && !service.IsSessionActive && service.Status.Kind == LinuxVrStatusKind.Stopped);
    int starts = backend.StartCalls; await Task.Delay(70);
    Check("A compositor quit retires the session and does not automatically reopen it", backend.StartCalls == starts && backend.StopCalls > 0 && !service.UpdateHudTexture(new byte[4], 1, 1));
});
await Run("clear during startup and pending native retirement", async () =>
{
    var startupBackend = new FakeBackend { BlockStartup = true };
    await using (var service = new LinuxVrOverlayService(startupBackend))
    {
        int activeStates = 0; service.StatusChanged += status => { if (status.Kind == LinuxVrStatusKind.Active) activeStates++; };
        var starting = service.StartAsync(); await startupBackend.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        long previous = service.ContentGeneration;
        await service.ClearContentAsync(); startupBackend.ReleaseStartup();
        Check("Clearing an inactive in-flight startup retires that revision before it can become active",
            !await starting.WaitAsync(TimeSpan.FromSeconds(2)) && startupBackend.Aborts > 0 && activeStates == 0 && service.ContentGeneration > previous);
    }
    var backend = new FakeBackend();
    await using (var service = new LinuxVrOverlayService(backend))
    {
        await service.StartAsync(); service.UpdateHudTexture([1, 2, 3, 4], 1, 1); backend.Push(Events());
        await Until(() => backend.Frames.Count == 1 && backend.PollCalls >= 2);
        backend.BlockStop = true; backend.PollError = new IOException("controlled failure before native retirement"); backend.Push(Events());
        await backend.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check("The privacy fixture really retains fake native content while graceful stop is pending", !service.IsSessionActive && backend.NativeHasContent);
        await service.ClearContentAsync();
        Check("Clearing during inactive native retirement aborts retained content before returning", !backend.NativeHasContent && backend.Aborts > 0);
    }
});
await Run("native clear failure and disposal", async () =>
{
    var backend = new FakeBackend();
    var service = new LinuxVrOverlayService(backend);
    await service.StartAsync(); await Until(() => backend.PollCalls > 0);
    backend.ClearError = new IOException("controlled native clear failure");
    await service.ClearContentAsync();
    Check("Failure to erase compositor content aborts only the owned backend before returning", backend.Aborts > 0 && !service.IsSessionActive && !service.UpdateHudTexture(new byte[4], 1, 1));
    await service.DisposeAsync(); await service.DisposeAsync();
    bool disposed = false;
    try { await service.StartAsync(); } catch (ObjectDisposedException) { disposed = true; }
    Check("Disposal retires pending polling, disposes once and prevents a later Start", disposed && backend.Disposals == 1 && backend.PendingPolls == 0);
});
var output = args.FirstOrDefault() ?? "/artifacts/managed-vr-tests.json";
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
File.WriteAllText(output, JsonSerializer.Serialize(new { scope = "Managed service tests with an explicit fake compositor backend; no headset/compositor claim", passed = results.Count - failures, failed = failures, cases = results }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Managed VR contracts: {results.Count - failures} passed, {failures} failed");
return failures == 0 ? 0 : 1;

static LinuxVrBackendEvents Events(bool quit = false, LinuxVrDashboardInput[]? input = null, LinuxVrKeyboardResult[]? keyboard = null)
    => new(true, true, true, quit, input ?? [], keyboard ?? []);
static async Task Until(Func<bool> predicate)
{
    var elapsed = Stopwatch.StartNew();
    while (!predicate() && elapsed.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(5);
    if (!predicate()) throw new TimeoutException("Controlled managed VR condition did not arrive");
}

internal sealed class FakeBackend : ILinuxVrBackend
{
    private Channel<LinuxVrBackendEvents> _events = Channel.CreateUnbounded<LinuxVrBackendEvents>();
    private CancellationTokenSource _session = new();
    private TaskCompletionSource _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string ClientLibraryPath => "/explicit-fake/libopenvr_api.so";
    public bool BlockStartup, BlockStop;
    public bool NativeHasContent;
    public Exception? StartupError, ClearError, PollError, KeyboardError;
    public Func<bool, byte[], Task>? SubmitOverride;
    public Func<Task>? ShowOverride;
    public (long Generation, long Request)? OwnedKeyboard;
    public ConcurrentQueue<(long Generation, long Request)> CancelKeyboards { get; } = new();
    private TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int StartCalls, PollCalls, PendingPolls, StopCalls, Aborts, Disposals, RecenterCalls;
    public LinuxVrOverlayOptions? StartOptions, AppliedOptions;
    public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<long> ClearGenerations { get; } = new();
    public ConcurrentQueue<SubmittedFrame> Frames { get; } = new();
    public ConcurrentQueue<KeyboardRequest> Keyboards { get; } = new();
    public async Task StartAsync(LinuxVrOverlayOptions options, long generation, CancellationToken token)
    {
        Interlocked.Increment(ref StartCalls); StartOptions = options;
        _events = Channel.CreateUnbounded<LinuxVrBackendEvents>();
        _session.Dispose(); _session = new(); _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StartEntered.TrySetResult();
        if (StartupError is { } error) throw error;
        if (BlockStartup) await _startup.Task.WaitAsync(token);
    }
    public Task ApplyOptionsAsync(LinuxVrOverlayOptions options, CancellationToken token) { AppliedOptions = options; return Task.CompletedTask; }
    public Task RecenterAsync(CancellationToken token) { Interlocked.Increment(ref RecenterCalls); return Task.CompletedTask; }
    public Task ClearContentAsync(long generation, CancellationToken token)
    {
        if (ClearError is { } error) throw error;
        NativeHasContent = false; ClearGenerations.Enqueue(generation); return Task.CompletedTask;
    }
    public async Task SubmitFrameAsync(bool dashboard, byte[] rgba, int width, int height, long generation, CancellationToken token)
    { if (SubmitOverride != null) await SubmitOverride(dashboard, rgba); NativeHasContent = true; Frames.Enqueue(new(dashboard, rgba.AsSpan(0, checked(width * height * 4)).ToArray(), width, height, generation)); }
    public async Task ShowKeyboardAsync(string initial, bool password, bool multiline, int maxLength, long generation, CancellationToken token, long requestId = 0)
    { if (KeyboardError is { } error) throw error; if (ShowOverride != null) await ShowOverride(); Keyboards.Enqueue(new(initial, password, multiline, maxLength, generation, requestId)); OwnedKeyboard = (generation, requestId); }
    public Task CancelKeyboardAsync(long generation, long requestId, CancellationToken token)
    { CancelKeyboards.Enqueue((generation, requestId)); if (OwnedKeyboard == (generation, requestId)) OwnedKeyboard = null; return Task.CompletedTask; }
    public void Push(LinuxVrBackendEvents events) => _events.Writer.TryWrite(events);
    public async Task<LinuxVrBackendEvents> PollAsync(CancellationToken token)
    {
        var events = _events.Reader; var session = _session.Token;
        Interlocked.Increment(ref PollCalls); Interlocked.Increment(ref PendingPolls);
        try { var value = await events.ReadAsync(session); if (PollError is { } error) throw error; return value; }
        finally { Interlocked.Decrement(ref PendingPolls); }
    }
    public async Task StopAsync(CancellationToken token) { Interlocked.Increment(ref StopCalls); StopEntered.TrySetResult(); if (BlockStop) await _stopping.Task.WaitAsync(token); Abort(); }
    public void ReleaseStartup() => _startup.TrySetResult();
    public void Abort() { Interlocked.Increment(ref Aborts); NativeHasContent = false; _session.Cancel(); _startup.TrySetResult(); _stopping.TrySetResult(); }
    public ValueTask DisposeAsync() { Interlocked.Increment(ref Disposals); Abort(); _session.Dispose(); return ValueTask.CompletedTask; }
    public sealed record SubmittedFrame(bool Dashboard, byte[] Pixels, int Width, int Height, long Generation);
    public sealed record KeyboardRequest(string Initial, bool Password, bool Multiline, int MaxLength, long Generation, long RequestId);
}

internal sealed class TrackingFramePool : ArrayPool<byte>
{
    private readonly ConcurrentDictionary<byte[], byte> _outstanding = new();
    private readonly ConcurrentBag<byte[]> _returned = new();
    public int Rented, Returned;
    public bool AllReturnsCleared = true, DoubleReturn;
    public int Outstanding => _outstanding.Count;
    public bool Contains(byte[] pixels) => _outstanding.ContainsKey(pixels);
    public bool AllReturnedBytesZero => _returned.All(array => array.All(value => value == 0));
    public override byte[] Rent(int minimumLength)
    {
        var pixels = new byte[minimumLength + 17]; Array.Fill(pixels, (byte)0xcd);
        _outstanding.TryAdd(pixels, 0); Interlocked.Increment(ref Rented); return pixels;
    }
    public override void Return(byte[] array, bool clearArray = false)
    {
        if (!_outstanding.TryRemove(array, out _)) DoubleReturn = true;
        if (!clearArray) AllReturnsCleared = false;
        if (clearArray) Array.Clear(array);
        _returned.Add(array); Interlocked.Increment(ref Returned);
    }
}
