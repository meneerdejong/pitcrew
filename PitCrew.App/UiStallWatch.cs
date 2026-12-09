using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;

namespace PitCrewSharp.App;

/// <summary>
/// Notices when the UI thread stops answering and writes it to sync.log ("UiStall: 1840 ms from 11:30:02.114"). Everything
/// the HUD shows, the telemetry tick and the recording run on that thread; the coaches' voices do not, which is how the app
/// could be heard while its window had stopped drawing (2 October 2026). Without this a freeze left no trace in any log.
/// A thread of its own asks the dispatcher for a moment every 200 ms and measures how long the answer takes.
/// </summary>
internal sealed class UiStallWatch : IDisposable
{
    /// <summary>A wait longer than this is a stall worth a line (a tick at 20 Hz is 50 ms).</summary>
    public const int ThresholdMs = 250;

    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _log;
    private readonly Thread _thread;
    private volatile bool _stop;

    public UiStallWatch(Dispatcher dispatcher, Action<string> log)
    {
        _dispatcher = dispatcher;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "UiStallWatch", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private void Run()
    {
        while (!_stop)
        {
            using var answered = new ManualResetEventSlim();
            var started = DateTime.Now;
            var sw = Stopwatch.StartNew();
            try
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(answered.Set));
            }
            catch (Exception)
            {
                return;   // the dispatcher is shutting down
            }
            if (!answered.Wait(ThresholdMs))
            {
                // Stalled: wait for the end (or give up after a minute; the app is closing or truly hung)
                answered.Wait(60_000);
                if (_stop) return;
                _log($"UiStall: {sw.ElapsedMilliseconds} ms from {started:HH:mm:ss.fff}");
            }
            Thread.Sleep(200);
        }
    }

    public void Dispose() => _stop = true;
}
