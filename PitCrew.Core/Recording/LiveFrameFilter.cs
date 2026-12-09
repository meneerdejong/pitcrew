using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Recording;

/// <summary>
/// Which of the game's frames are the player's own driving, and so may be recorded, finish a lap or feed the corner data.
///
/// The recorder took every frame outside the main menu: the pause screen, menus, restarts, replays (at any speed), another car on
/// screen, and the same frozen frame over and over while the game loaded: 2,944 identical rows in a row before the Spa race of
/// 27 September 2026, and the car "driving" 2 km in 4 seconds through a camera fly-by. What all drivers send is what the coaches
/// learn from, so only live driving counts.
/// </summary>
public sealed class LiveFrameFilter
{
    /// <summary>The player drives: the game runs the session with the player's own car on screen.</summary>
    public bool Live { get; private set; }

    /// <summary>A new frame of the game, not the previous one again (a paused or frozen feed repeats itself).</summary>
    public bool Fresh { get; private set; }

    /// <summary>The car got further in the last second than its speed allows: a reset, a jump in the feed, a camera fly-by.</summary>
    public bool Teleport { get; private set; }

    /// <summary>A replay or another car on screen: nothing in the frame is the player's driving.</summary>
    public bool NotPlayer { get; private set; }

    /// <summary>Live, new and continuous: a frame to record.</summary>
    public bool Recordable => Live && Fresh && !Teleport;

    private uint _lastSequence;
    private (float, float, float, float, float, float, float, float)? _lastSignature;
    private readonly Queue<(DateTime At, float X, float Y, float Z, float Speed)> _recent = new();

    public void Classify(TelemetryData t, DateTime nowUtc, bool replayViewing = false)
    {
        NotPlayer = replayViewing || t.Replay?.Active == true || t.GameState is GameState.IngameReplay or GameState.FrontEndReplay || t.ViewingOtherCar;
        Live = t.GameState == GameState.IngamePlaying && !NotPlayer;

        // The sequence number where the game has one (AMS2, AC, LMU), and the frame itself: BeamNG keeps counting while paused.
        var pos = t.WorldPosition ?? Array.Empty<float>();
        float px = pos.Length > 0 ? pos[0] : 0f, py = pos.Length > 1 ? pos[1] : 0f, pz = pos.Length > 2 ? pos[2] : 0f;
        var signature = (px, py, pz, t.Speed, t.RPM, t.Throttle, t.Brake, t.CurrentLapTime);
        bool newSequence = t.SequenceNumber == 0 || t.SequenceNumber != _lastSequence;
        Fresh = newSequence && signature != _lastSignature;
        _lastSequence = t.SequenceNumber;
        _lastSignature = signature;

        // Where the car was about a second ago against how fast it went since. Frame to frame the app's clock jitters too much
        // (25 m in 0.07 s at 84 m/s is a late tick, not a jump); over a second a car cannot cover twice its speed. The recorded
        // drives of September 2026 give no false alarm in 157 laps, and the fly-by before the Spa race is caught.
        Teleport = false;
        if (Live && Fresh)
        {
            while (_recent.Count > 0 && (nowUtc - _recent.Peek().At).TotalSeconds > 1.5) _recent.Dequeue();
            (DateTime At, float X, float Y, float Z, float Speed)? then = null;
            float fastest = t.Speed;
            foreach (var f in _recent)
            {
                fastest = MathF.Max(fastest, f.Speed);
                if ((nowUtc - f.At).TotalSeconds >= 0.8) then = f;
            }
            if (then is { } a)
            {
                float dx = px - a.X, dy = py - a.Y, dz = pz - a.Z;
                float elapsed = (float)(nowUtc - a.At).TotalSeconds;
                Teleport = MathF.Sqrt(dx * dx + dy * dy + dz * dz) > fastest * elapsed * 2f + 30f;
            }
            _recent.Enqueue((nowUtc, px, py, pz, t.Speed));
        }
        else if (!Live)
        {
            // After a pause, a menu or a replay the car may have been put elsewhere (the pits, a restart): no comparison.
            _recent.Clear();
        }
    }

    /// <summary>Why the frame is not recorded, in a few words; "live" if it is.</summary>
    public string Reason(TelemetryData t) =>
        NotPlayer ? (t.ViewingOtherCar ? "another car on screen" : "replay")
        : !Live ? t.GameState.ToString()
        : !Fresh ? "repeated frame"
        : Teleport ? "car jumped"
        : "live";
}
