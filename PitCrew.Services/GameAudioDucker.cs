using System.Diagnostics;
using System.Text.Json;
#if WINDOWS
using NAudio.CoreAudioApi;
#endif

namespace PitCrewSharp.Services;

/// <summary>
/// The game's own sound lower while a coach speaks (the owner, 26 October 2026: "make it an option to turn the game sound down
/// automatically; it has to be very smooth"). It moves the game's slider in the Windows volume mixer (its audio sessions, on
/// every output), never PitCrew's own: the coaches and voice chat are another process. Down over <see cref="DownSeconds"/>
/// as a coach starts, held through the gaps between sentences and lines (<see cref="HoldSeconds"/>), back up over
/// <see cref="UpSeconds"/>; the steps are 20 ms apart and follow an S-curve in decibels, so neither end has a corner.
///
/// Windows remembers an app's slider across restarts: a game left low would stay low. The game's own level is written to
/// game_volume.json before the first step down and put back from it at the next start, should PitCrew stop while the game
/// was down. A slider the driver moves between two coach lines is the new level.
/// </summary>
public sealed partial class GameAudioDucker : IDisposable
{
    public const float DownSeconds = 0.35f, UpSeconds = 1.2f, HoldSeconds = 0.6f;

    /// <summary>Switched on in the sound settings.</summary>
    public bool Enabled { get; set; }

    /// <summary>How much lower at most, 0..0.9 (0.5: half as loud as the game's own level).</summary>
    public float Depth { get; set; } = 0.5f;

    /// <summary>Is a coach audible now (the queue's line or a cue clip)? Asked every step, from the ducker's thread.</summary>
    public Func<bool> CoachAudible { get; set; } = () => false;

    /// <summary>The process names of the game being played (without .exe), asked about once a second.</summary>
    public Func<IReadOnlyCollection<string>> GameProcesses { get; set; } = () => Array.Empty<string>();

    public event Action<string>? OnDiagnostic;

    private readonly string _statePath;
    private readonly Thread? _thread;
    private volatile bool _stop;
    private float _amount;          // 0 = the game's own level, 1 = Depth lower
    private double _audibleUntil;   // seconds on the step clock

    /// <param name="statePath">Where the levels to put back are kept while the game is down (game_volume.json).</param>
    public GameAudioDucker(string statePath)
    {
        _statePath = statePath;
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "PitCrew game ducking", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>The volume factor for a duck amount: an S-curve between 0 dB and the depth, in decibels.</summary>
    public static float Factor(float amount, float depth)
    {
        float k = Math.Clamp(amount, 0f, 1f);
        k = k * k * (3 - 2 * k);
        float floorDb = 20f * MathF.Log10(Math.Max(0.05f, 1f - Math.Clamp(depth, 0f, 0.95f)));
        return MathF.Pow(10f, k * floorDb / 20f);
    }

    /// <summary>One step of the amount: towards 1 while a coach is heard (or was, within the hold), else towards 0.</summary>
    public static float Step(float amount, bool down, float dt) =>
        down ? Math.Min(1f, amount + dt / DownSeconds) : Math.Max(0f, amount - dt / UpSeconds);

    private void Run()
    {
#if WINDOWS
        var sessions = new Dictionary<string, Session>();
        var pending = LoadPending();
        var clock = Stopwatch.StartNew();
        double last = 0, lastScan = -10;
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            while (!_stop)
            {
                Thread.Sleep(20);
                double now = clock.Elapsed.TotalSeconds;
                float dt = (float)Math.Min(0.1, now - last);
                last = now;

                bool audible = Enabled && SafeAudible();
                if (audible) _audibleUntil = now + HoldSeconds;
                bool down = Enabled && now < _audibleUntil;
                float before = _amount;
                _amount = Step(_amount, down, dt);

                if (now - lastScan >= (_amount > 0 ? 1.0 : 2.0))
                {
                    lastScan = now;
                    Scan(enumerator, sessions, pending);
                }
                if (_amount > 0 && before == 0) SavePending(sessions);
                float factor = Factor(_amount, Depth);
                foreach (var s in sessions.Values) s.Apply(factor);
                if (_amount == 0 && before > 0) ClearPending();
            }
        }
        catch (Exception ex)
        {
            OnDiagnostic?.Invoke($"GameDuck: stopped: {ex.Message}");
        }
        finally
        {
            foreach (var s in sessions.Values) s.Apply(1f);
            if (sessions.Count > 0 || _amount > 0) ClearPending();
            enumerator?.Dispose();
        }
#else
        if (OperatingSystem.IsLinux()) RunLinux();
#endif
    }

    private bool SafeAudible()
    {
        try { return CoachAudible(); }
        catch { return false; }
    }

#if WINDOWS
    /// <summary>A game's audio session: its volume slider, and the level the driver set it to.</summary>
    private sealed class Session(SimpleAudioVolume volume, string process, float own)
    {
        public string Process { get; } = process;
        public float Own { get; set; } = own;
        public SimpleAudioVolume Volume { get; } = volume;
        private float _set = own;

        public void Apply(float factor)
        {
            float target = Own * factor;
            if (Math.Abs(target - _set) < 0.002f) return;
            try { Volume.Volume = target; _set = target; }
            catch { }
        }

        /// <summary>The driver moved the slider while we were not holding it down: that is the game's level now.</summary>
        public void Refresh()
        {
            try
            {
                float now = Volume.Volume;
                if (Math.Abs(now - _set) > 0.01f) Own = now;
                _set = now;
            }
            catch { }
        }
    }

    private void Scan(MMDeviceEnumerator enumerator, Dictionary<string, Session> sessions, Dictionary<string, float> pending)
    {
        var games = new HashSet<string>(GameProcesses(), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>();
        if (games.Count > 0)
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var manager = device.AudioSessionManager;
                    manager.RefreshSessions();
                    var list = manager.Sessions;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var control = list[i];
                        int pid = (int)control.GetProcessID;
                        if (pid == 0 || pid == Environment.ProcessId) continue;
                        string name = ProcessName(pid);
                        if (!games.Contains(name)) continue;
                        string key = device.ID + "|" + control.GetSessionInstanceIdentifier;
                        seen.Add(key);
                        if (sessions.TryGetValue(key, out var known))
                        {
                            if (_amount == 0) known.Refresh();
                            continue;
                        }
                        float own = control.SimpleAudioVolume.Volume;
                        // PitCrew stopped last time while this game was down: its own level comes back first
                        if (pending.TryGetValue(name, out var saved))
                        {
                            own = saved;
                            control.SimpleAudioVolume.Volume = own;
                            pending.Remove(name);
                            OnDiagnostic?.Invoke($"GameDuck: {name} put back to {own:P0} (left lower when PitCrew stopped)");
                            if (pending.Count == 0) ClearPending();
                        }
                        sessions[key] = new Session(control.SimpleAudioVolume, name, own);
                        OnDiagnostic?.Invoke($"GameDuck: {name} found on {device.FriendlyName} at {own:P0}");
                        if (_amount > 0) SavePending(sessions);   // found while a coach speaks: its level kept too
                    }
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException or ArgumentException)
                {
                }
            }
        }
        // A game that went away, or another game now: its slider back where it was
        foreach (var key in sessions.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            sessions[key].Apply(1f);
            sessions.Remove(key);
        }
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch { return ""; }
    }

    private void SavePending(Dictionary<string, Session> sessions)
    {
        try
        {
            var levels = sessions.Values.GroupBy(s => s.Process, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Max(s => s.Own));
            if (levels.Count > 0) File.WriteAllText(_statePath, JsonSerializer.Serialize(levels));
        }
        catch (Exception ex) { OnDiagnostic?.Invoke($"GameDuck: {ex.Message}"); }
    }
#endif

    private Dictionary<string, float> LoadPending()
    {
        try
        {
            if (File.Exists(_statePath))
                return JsonSerializer.Deserialize<Dictionary<string, float>>(File.ReadAllText(_statePath))
                       ?.Where(kv => kv.Value is > 0 and <= 1)
                       .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                       ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private void ClearPending()
    {
        try { if (File.Exists(_statePath)) File.Delete(_statePath); }
        catch { }
    }

    /// <summary>The game's slider back where it was, now (PitCrew closing).</summary>
    public void Dispose()
    {
        _stop = true;
        _thread?.Join(1000);
    }
}
