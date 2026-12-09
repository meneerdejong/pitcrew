using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using PitCrewSharp.Services.Replay;

namespace PitCrewSharp.App;

/// <summary>
/// PitCrew.exe --replay &lt;telemetry.db&gt; &lt;session id&gt;[,&lt;session id&gt;...] (debug builds): recorded sessions instead
/// of a game, through the whole app (RecordedSessionReader), and the app closes when they're done. Made to check that moving
/// the session handling out of this window (Docs/LINUX-SUPPORT.md, stage 1) changes nothing: tools/session-replay runs it
/// in a profile of its own and compares what the app saved and what the coaches said.
///
/// A replay only runs with PITCREW_REPLAY_PROFILE=1 in the environment, the sign of a throwaway profile (USERPROFILE,
/// LOCALAPPDATA and APPDATA elsewhere): the app saves the replayed sessions as new ones, which doesn't belong in a real
/// profile. And it leaves the world alone: no login (so no sync), no update check, no mods updated in the games, no
/// server AI drivers written into AMS2, no PaintBooth helper, no voice-note button, no voices loaded (the coaches' lines
/// still come, as text: coaching.log), not on top, minimised. The coaches' randomness is seeded and their clocks run with
/// the replay (50 ms a frame), so a run says the same as the last one.
/// </summary>
public partial class MainWindow
{
    private RecordedSessionReader? _replay;
    private DateTime _replayEpoch;
    private bool _replayClosing;

    private bool Replaying => _replay != null;

    /// <summary>In the constructor, before the services are made: the coaches' Random is seeded as they're created.</summary>
    private void PrepareReplayIfAsked()
    {
#if DEBUG
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "--replay");
        if (i < 0 || i + 2 >= args.Length) return;
        if (Environment.GetEnvironmentVariable("PITCREW_REPLAY_PROFILE") != "1")
        {
            App.StartupLog("  --replay ignored: PITCREW_REPLAY_PROFILE=1 is not set (a replay belongs in a throwaway profile)");
            return;
        }
        string db = args[i + 1];
        var ids = args[i + 2].Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out var n) ? n : 0).Where(n => n > 0).ToList();
        if (!File.Exists(db) || ids.Count == 0)
        {
            App.StartupLog($"  --replay ignored: no database at {db} or no session ids");
            return;
        }
        ReplayMode.Start();
        _replay = new RecordedSessionReader(db, ids);
        _replayEpoch = DateTime.Now;
        _currentGameType = GameTypeFor(_replay.GameName);
        App.StartupLog($"  Replay: sessions {string.Join(",", _replay.SessionIds)}, {_replay.TotalFrames} frames, {_replay.GameName}");
#endif
    }

    /// <summary>Once the coaching engine exists: its clocks run with the replay, not with the wall.</summary>
    private void UseReplayClocks()
    {
        if (_replay is not { } replay) return;
        _coachingEngine.SpeechClock = () => _replayEpoch.AddMilliseconds(replay.FramesRead * 50);
        _coachingEngine.CornerClock = () => replay.FramesRead * 0.05f;
    }

    /// <summary>After the saved window settings: out of the way of whatever else is on screen.</summary>
    private void ApplyReplayWindow()
    {
        if (!Replaying) return;
        Topmost = false;
        WindowState = WindowState.Minimized;
        LogAction("Replay", $"sessions {string.Join(",", _replay!.SessionIds)}, {_replay.TotalFrames} frames");
    }

    /// <summary>Every tick: when the last session and its menu are done, a line in sync.log and the app closes.</summary>
    private void ReplayTick()
    {
        if (_replay is not { Finished: true } || _replayClosing) return;
        _replayClosing = true;
        LogAction("Replay", $"done after {_replay.FramesRead} frames");
        _ = Task.Delay(2000).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(Close)));
    }

    private static string GameTypeFor(string gameName) => gameName switch
    {
        var g when g.Contains("Le Mans", StringComparison.OrdinalIgnoreCase) => "LMU",
        var g when g.Contains("BeamNG", StringComparison.OrdinalIgnoreCase) => "BNG",
        var g when g.Contains("DiRT", StringComparison.OrdinalIgnoreCase) => "DR2",
        var g when g.Contains("Richard Burns", StringComparison.OrdinalIgnoreCase) => "RBR",
        var g when g.Contains("EVO", StringComparison.OrdinalIgnoreCase) => "ACE",
        var g when g.Contains("Rally", StringComparison.OrdinalIgnoreCase) => "ACR",
        var g when g.Contains("Assetto", StringComparison.OrdinalIgnoreCase) => "AC",
        _ => "AMS2",
    };
}
