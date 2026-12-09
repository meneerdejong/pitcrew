#if !WINDOWS
using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>Linux: the same ducking as the Windows mixer sessions, on the game's own PipeWire stream (<see cref="PulseMixer"/>).</summary>
public sealed partial class GameAudioDucker
{
    /// <summary>A game's stream: the level the driver set it to, per channel, and what was last written.</summary>
    private sealed class LinuxStream(uint index, string process, uint[] own)
    {
        public uint Index { get; } = index;
        public string Process { get; } = process;
        public uint[] Own { get; set; } = own;
        private uint[] _set = own;

        public void Apply(PulseMixer mixer, float factor)
        {
            var target = Own.Select(level => PulseMixer.Scale(level, factor)).ToArray();
            if (target.SequenceEqual(_set)) return;
            if (mixer.SetVolume(Index, target)) _set = target;
        }

        /// <summary>The driver moved the slider while we were not holding it down: that is the game's level now.</summary>
        public void Refresh(uint[] now)
        {
            if (now.Length == _set.Length && !now.SequenceEqual(_set)) Own = now;
            _set = now;
        }
    }

    private void RunLinux()
    {
        var streams = new Dictionary<uint, LinuxStream>();
        var pending = LoadPending();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double last = 0, lastScan = -10;
        using var mixer = new PulseMixer(message => OnDiagnostic?.Invoke("GameDuck: " + message));
        try
        {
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

                // Switched off, with nothing left to put back, the app does not talk to the sound server at all
                if ((Enabled || pending.Count > 0 || streams.Count > 0) && now - lastScan >= (_amount > 0 ? 1.0 : 2.0))
                {
                    lastScan = now;
                    ScanLinux(mixer, streams, pending);
                }
                if (_amount > 0 && before == 0) SavePendingLinux(streams);
                float factor = Factor(_amount, Depth);
                foreach (var stream in streams.Values) stream.Apply(mixer, factor);
                if (_amount == 0 && before > 0) ClearPending();
            }
        }
        catch (Exception ex)
        {
            // No client library, say: the game keeps its own level, and everything else goes on
            OnDiagnostic?.Invoke($"GameDuck: stopped: {ex.Message}");
        }
        try
        {
            foreach (var stream in streams.Values) stream.Apply(mixer, 1f);
            mixer.Finish();
            if (streams.Count > 0 || _amount > 0) ClearPending();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    private void ScanLinux(PulseMixer mixer, Dictionary<uint, LinuxStream> streams, Dictionary<string, float> pending)
    {
        var games = new HashSet<string>(GameProcesses(), StringComparer.OrdinalIgnoreCase);
        var found = games.Count > 0 ? mixer.Streams() : null;
        if (found == null && mixer.Connected) found = [];
        if (found == null) return; // no answer: a slow server is not a game that left
        var seen = new HashSet<uint>();
        foreach (var stream in found)
        {
            if (stream.Pid == Environment.ProcessId || stream.Names.FirstOrDefault(games.Contains) is not { } name) continue;
            seen.Add(stream.Index);
            if (streams.TryGetValue(stream.Index, out var known))
            {
                if (_amount == 0) known.Refresh(stream.Volume);
                continue;
            }
            var own = stream.Volume;
            // PitCrew stopped last time while this game was down: its own level comes back first
            if (pending.TryGetValue(name, out var saved))
            {
                own = Enumerable.Repeat(PulseMixer.FromLinear(saved), own.Length).ToArray();
                mixer.SetVolume(stream.Index, own);
                pending.Remove(name);
                OnDiagnostic?.Invoke($"GameDuck: {name} put back to {saved:P0} (left lower when PitCrew stopped)");
                if (pending.Count == 0) ClearPending();
            }
            streams[stream.Index] = new LinuxStream(stream.Index, name, own);
            OnDiagnostic?.Invoke($"GameDuck: {name} found at {PulseMixer.ToLinear(own.Max()):P0}");
            if (_amount > 0) SavePendingLinux(streams);   // found while a coach speaks: its level kept too
        }
        // A game that went away, or another game now: its slider back where it was
        foreach (var key in streams.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            streams[key].Apply(mixer, 1f);
            streams.Remove(key);
        }
    }

    private void SavePendingLinux(Dictionary<uint, LinuxStream> streams)
    {
        try
        {
            var levels = streams.Values.GroupBy(s => s.Process, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Math.Min(1f, g.Max(s => PulseMixer.ToLinear(s.Own.Max()))));
            if (levels.Count > 0) File.WriteAllText(_statePath, JsonSerializer.Serialize(levels));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { OnDiagnostic?.Invoke($"GameDuck: {ex.Message}"); }
    }
}
#endif
