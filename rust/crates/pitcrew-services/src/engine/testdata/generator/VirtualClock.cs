// The clock and the timers of the C# engine, made deterministic for the replay against the Rust port.
//
// rewrite_clock.py copies PitCrew.Core and PitCrew.Services out of the repository, puts this file into the copy of
// PitCrew.Core and replaces, by text, every read of the wall clock and every timer of the engine with a call to the class
// below (the full list of what it replaced is written beside the copy as substitutions.txt). Nothing else in the sources
// changes. Time only moves when the generator sets it; timers and Task.Run work only run when the generator pumps, as the
// Rust engine's `pump` does at the start of every call into the engine.
//
// Besides the clock, two calls are sandboxed (they are not time, but a run must neither read the player's folders nor open
// a sound device): Environment.GetFolderPath gives a folder inside the run's scratch folder (here), and
// AudioDevices.CreateOutput and CreateInput throw as when there is no sound device (VirtualAudio.cs, in the copy of
// PitCrew.Services; the cue player catches that and stays "not ready").
using System.Runtime.CompilerServices;

public static class VirtualClock
{
    /// <summary>The virtual "now" in DateTime ticks. Now and UtcNow are the same instant: the Rust port has one clock.</summary>
    public static long Ticks { get; set; } = new DateTime(2026, 11, 20, 10, 0, 0).Ticks;

    public static DateTime Now => new(Ticks, DateTimeKind.Local);
    public static DateTime UtcNow => new(Ticks, DateTimeKind.Utc);
    public static DateTime Today => new(Ticks - Ticks % TimeSpan.TicksPerDay, DateTimeKind.Local);
    public static DateTimeOffset OffsetNow => new(Ticks, TimeSpan.Zero);
    public static DateTimeOffset OffsetUtcNow => new(Ticks, TimeSpan.Zero);

    /// <summary>Environment.TickCount64: milliseconds, starting at an arbitrary uptime.</summary>
    public static long TickCount64 => 3_600_000L + (Ticks - new DateTime(2026, 1, 1).Ticks) / TimeSpan.TicksPerMillisecond;
    public static int TickCount => unchecked((int)TickCount64);

    // ── The sandbox ──

    /// <summary>Where Environment.GetFolderPath points: a folder per special folder inside the run's scratch folder.</summary>
    public static string FolderRoot { get; set; } = Path.Combine(Path.GetTempPath(), "engine-golden-sandbox");

    public static string GetFolderPath(Environment.SpecialFolder folder) => Path.Combine(FolderRoot, folder.ToString());

    public static string GetFolderPath(Environment.SpecialFolder folder, Environment.SpecialFolderOption _) => GetFolderPath(folder);

    // ── The timers ──

    private sealed record Item(long Due, long Seq, Action Run);

    private static readonly List<Item> Queue = new();
    private static long _seq;

    /// <summary>What a timer or a Task.Run threw (the real ones swallow it in their task): the generator writes it out.</summary>
    public static readonly List<string> Faults = new();

    public static int Waiting => Queue.Count;

    internal static void Schedule(long due, Action run) => Queue.Add(new Item(due, ++_seq, run));

    /// <summary>Forget every waiting timer (between sessions of the generator, which make a new engine).</summary>
    public static void Clear() => Queue.Clear();

    /// <summary>Runs every timer that is due, in the order of (due, scheduled), as the Rust engine's pump. Bounded.</summary>
    public static int Pump()
    {
        int ran = 0;
        for (; ran < 4096; ran++)
        {
            Item? next = null;
            foreach (var item in Queue)
                if (item.Due <= Ticks && (next == null || item.Due < next.Due || item.Due == next.Due && item.Seq < next.Seq))
                    next = item;
            if (next == null) return ran;
            Queue.Remove(next);
            try { next.Run(); }
            catch (Exception ex) { Faults.Add(ex.GetType().Name + ": " + ex.Message); }
        }
        throw new InvalidOperationException("a timer keeps putting itself back without time passing");
    }

    /// <summary>Task.Delay(ms): a delay that starts now and ends when the clock has moved past it and it is pumped.</summary>
    public static VirtualDelay Delay(int milliseconds) => new(Ticks + milliseconds * TimeSpan.TicksPerMillisecond, default);

    public static VirtualDelay Delay(int milliseconds, CancellationToken token) =>
        new(Ticks + milliseconds * TimeSpan.TicksPerMillisecond, token);

    public static VirtualDelay Delay(TimeSpan span) => new(Ticks + span.Ticks, default);

    public static VirtualDelay Delay(TimeSpan span, CancellationToken token) => new(Ticks + span.Ticks, token);

    /// <summary>Task.Run(work): the work runs at the next pump.</summary>
    public static Task Run(Func<Task> work)
    {
        Schedule(Ticks, () =>
        {
            var task = work();
            if (task.IsFaulted) Faults.Add("Task.Run: " + task.Exception?.GetBaseException().Message);
        });
        return Task.CompletedTask;
    }

    public static Task Run(Action work)
    {
        Schedule(Ticks, work);
        return Task.CompletedTask;
    }
}

/// <summary>What VirtualClock.Delay gives: continued with ContinueWith or awaited.</summary>
public readonly struct VirtualDelay
{
    private readonly long _due;
    private readonly CancellationToken _token;

    public VirtualDelay(long due, CancellationToken token)
    {
        _due = due;
        _token = token;
    }

    private Task Outcome() => _token.IsCancellationRequested ? Task.FromCanceled(_token) : Task.CompletedTask;

    public Task ContinueWith(Action<Task> then)
    {
        var self = this;
        VirtualClock.Schedule(_due, () => then(self.Outcome()));
        return Task.CompletedTask;
    }

    public Task ContinueWith(Action<Task> then, TaskScheduler _) => ContinueWith(then);

    public Task ContinueWith<T>(Func<Task, T> then)
    {
        var self = this;
        VirtualClock.Schedule(_due, () => then(self.Outcome()));
        return Task.CompletedTask;
    }

    public Awaiter GetAwaiter() => new(_due);

    public readonly struct Awaiter : ICriticalNotifyCompletion
    {
        private readonly long _due;
        public Awaiter(long due) => _due = due;
        public bool IsCompleted => false;
        public void GetResult() { }
        public void OnCompleted(Action continuation) => VirtualClock.Schedule(_due, continuation);
        public void UnsafeOnCompleted(Action continuation) => VirtualClock.Schedule(_due, continuation);
    }
}

/// <summary>System.Diagnostics.Stopwatch on the virtual clock.</summary>
public sealed class VirtualStopwatch
{
    public static readonly long Frequency = TimeSpan.TicksPerSecond;
    public static readonly bool IsHighResolution = true;

    private long _started;
    private long _elapsed;

    public bool IsRunning { get; private set; }

    public static VirtualStopwatch StartNew()
    {
        var watch = new VirtualStopwatch();
        watch.Start();
        return watch;
    }

    public static long GetTimestamp() => VirtualClock.Ticks;

    public static TimeSpan GetElapsedTime(long startingTimestamp) => new(VirtualClock.Ticks - startingTimestamp);

    public static TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp) => new(endingTimestamp - startingTimestamp);

    public void Start()
    {
        if (IsRunning) return;
        _started = VirtualClock.Ticks;
        IsRunning = true;
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _elapsed += VirtualClock.Ticks - _started;
        IsRunning = false;
    }

    public void Reset()
    {
        _elapsed = 0;
        IsRunning = false;
    }

    public void Restart()
    {
        _elapsed = 0;
        _started = VirtualClock.Ticks;
        IsRunning = true;
    }

    public long ElapsedTicks => _elapsed + (IsRunning ? VirtualClock.Ticks - _started : 0);
    public TimeSpan Elapsed => new(ElapsedTicks);
    public long ElapsedMilliseconds => ElapsedTicks / TimeSpan.TicksPerMillisecond;
}
