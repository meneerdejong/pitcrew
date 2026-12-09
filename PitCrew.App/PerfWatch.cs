using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PitCrewSharp.App;

/// <summary>
/// What the app costs the PC while a game is running, once a minute in sync.log ("Perf: ..."). Two players (a 7800X3D and
/// the owner's 12400F) had frame drops in AMS2 only with PitCrew running (14 October 2026); this puts numbers next to a
/// PresentMon capture of the same drive: the app's CPU (all threads, and the UI thread that runs the telemetry tick and
/// the HUD), its memory, its threads and the full garbage collections. Construct it on the UI thread.
/// </summary>
internal sealed class PerfWatch : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private readonly int _uiThreadId;
    private readonly Func<bool> _gameRunning;
    private readonly Action<string> _log;
    private readonly Timer _timer;
    private TimeSpan _lastProcessCpu, _lastUiCpu;
    private long _lastAt;
    private int _lastGen2;

    public PerfWatch(Func<bool> gameRunning, Action<string> log)
    {
        _uiThreadId = (int)GetCurrentThreadId();
        _gameRunning = gameRunning;
        _log = log;
        Sample(out _lastProcessCpu, out _lastUiCpu);
        _lastAt = Environment.TickCount64;
        _lastGen2 = GC.CollectionCount(2);
        _timer = new Timer(_ => Measure(), null, Interval, Interval);
    }

    private void Sample(out TimeSpan processCpu, out TimeSpan uiCpu)
    {
        using var p = Process.GetCurrentProcess();
        processCpu = p.TotalProcessorTime;
        uiCpu = TimeSpan.Zero;
        foreach (ProcessThread t in p.Threads)
        {
            if (t.Id != _uiThreadId) continue;
            try { uiCpu = t.TotalProcessorTime; } catch { }
            break;
        }
    }

    private void Measure()
    {
        try
        {
            Sample(out var processCpu, out var uiCpu);
            long now = Environment.TickCount64;
            double wallMs = Math.Max(1, now - _lastAt);
            double processCore = (processCpu - _lastProcessCpu).TotalMilliseconds / wallMs * 100;
            double uiCore = (uiCpu - _lastUiCpu).TotalMilliseconds / wallMs * 100;
            int gen2 = GC.CollectionCount(2);
            int fullGcs = gen2 - _lastGen2;
            _lastProcessCpu = processCpu;
            _lastUiCpu = uiCpu;
            _lastAt = now;
            _lastGen2 = gen2;
            if (!_gameRunning()) return;

            using var p = Process.GetCurrentProcess();
            _log($"Perf: {processCore:F0}% of a core ({processCore / Environment.ProcessorCount:F1}% of the PC), " +
                 $"UI thread {uiCore:F0}% of a core, {p.WorkingSet64 / (1024 * 1024)} MB, {p.Threads.Count} threads, " +
                 $"{fullGcs} full GCs");
        }
        catch (Exception)
        {
            // a measurement, never a reason to crash
        }
    }

    public void Dispose() => _timer.Dispose();
}
