using System.Text.Json;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The fastest corners of every driver with this car on this track, joined into one lap by the archive's night
/// (Server/tools/archive/combined_lap.py, 12 November 2026): the same lap as <see cref="CombinedLap"/>, made of all drivers'
/// laps instead of the player's own. Read from %LOCALAPPDATA%\PitCrew\Reference\combined\, beside the reference laps and
/// under the same file names; other players get it from the server with the reference lap (ReferenceFiles.Store).
///
/// It holds no names: drivers are numbers. Coaches use it only when the night calls it 'good' (<see cref="Good"/>): not when
/// a piece has a single pass ('thin'), and not when a quicker lap is known than the pieces add up to ('behind': a lap
/// without telemetry in the archive).
/// </summary>
public sealed class FieldLap
{
    private readonly float[] _dist;      // metres along the lap, rising
    private readonly float[] _speed;     // m/s
    private readonly float _scale;       // from seconds along the points to seconds on the game's clock

    private FieldLap(float lapTime, float bestLapTime, int drivers, int driversUsed, int laps, string trust, float trackLength,
        float[] dist, float[] speed, float scale, IReadOnlyList<FieldPiece> pieces)
    {
        Pieces = pieces;
        LapTime = lapTime;
        BestLapTime = bestLapTime;
        Drivers = drivers;
        DriversUsed = driversUsed;
        Laps = laps;
        Trust = trust;
        TrackLength = trackLength;
        _dist = dist;
        _speed = speed;
        _scale = scale;
    }

    /// <summary>The combined lap (s, the game's clock).</summary>
    public float LapTime { get; }
    /// <summary>The best single lap among the laps it is made of.</summary>
    public float BestLapTime { get; }
    public float Gain => MathF.Max(BestLapTime - LapTime, 0f);
    /// <summary>How many drivers' laps it was chosen from, and how many of them it is made of.</summary>
    public int Drivers { get; }
    public int DriversUsed { get; }
    public int Laps { get; }
    /// <summary>"good", "thin" or "behind" (see the class).</summary>
    public string Trust { get; }
    public bool Good => Trust == "good";
    public float TrackLength { get; }
    public int Points => _dist.Length;
    /// <summary>The pieces the night cut the lap in (its own borders, on the same ten-metre grid as <see cref="GridLap"/>).</summary>
    public IReadOnlyList<FieldPiece> Pieces { get; }

    /// <summary>The night's file for one car and track, or null when it is not one.</summary>
    public static FieldLap? Parse(JsonElement root)
    {
        static float F(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetSingle(out float f) && float.IsFinite(f) ? f : float.NaN;
        if (root.ValueKind != JsonValueKind.Object || F(root, "version") != 1f
            || !root.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array) return null;
        float combined = F(root, "combined_lap"), best = F(root, "best_lap");
        if (!(combined > 0) || !(best > 0) || combined > best * 1.0005f) return null;
        var dist = new List<float>();
        var speed = new List<float>();
        foreach (var p in points.EnumerateArray())
        {
            float d = F(p, "dist"), s = F(p, "speed");
            if (float.IsNaN(d) || !(s > 0) || s > 600 || (dist.Count > 0 && d <= dist[^1])) continue;
            dist.Add(d);
            speed.Add(s / 3.6f);
        }
        if (dist.Count < 50) return null;
        float length = F(root, "track_length");
        // The night's last point lies on the line itself when the track is a whole number of ten metres long
        if (!(length >= dist[^1])) length = dist[^1] + (dist[^1] - dist[0]) / (dist.Count - 1);
        // The pieces are timed on the laps' own clocks; along the points the same lap takes a little longer or shorter (a
        // speed is not a clock). The lap time sets the scale, so a stretch of it reads in the game's seconds.
        double along = 0;
        for (int i = 0; i + 1 < dist.Count; i++) along += (dist[i + 1] - dist[i]) / Math.Max(0.5 * (speed[i] + speed[i + 1]), 1.0);
        along += (length - dist[^1] + dist[0]) / Math.Max(0.5 * (speed[^1] + speed[0]), 1.0);
        float scale = along > 0 ? (float)(combined / along) : 1f;
        if (scale is < 0.9f or > 1.1f) return null;       // the points are not this lap
        string trust = root.TryGetProperty("trust", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        static int N(float f) => float.IsNaN(f) ? 0 : (int)f;
        var pieces = new List<FieldPiece>();
        if (root.TryGetProperty("pieces", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var p in list.EnumerateArray())
            {
                float from = F(p, "from"), to = F(p, "to"), time = F(p, "time"), join = F(p, "join");
                if (float.IsNaN(from) || float.IsNaN(to) || !(time > 0) || from < 0 || to < 0 || pieces.Count >= 200) continue;
                pieces.Add(new FieldPiece(from, to, time + (join > 0 ? join : 0f), N(F(p, "driver"))));
            }
        return new FieldLap(combined, best, N(F(root, "drivers")), N(F(root, "drivers_used")), N(F(root, "laps")), trust, length,
            dist.ToArray(), speed.ToArray(), scale, pieces);
    }

    /// <summary>The speed at a place on the lap (m/s), between the night's points.</summary>
    public float SpeedAt(float lapDistance)
    {
        float d = Wrap(lapDistance);
        if (d <= _dist[0]) return _speed[0];
        if (d >= _dist[^1]) return _speed[^1];
        int hi = Array.BinarySearch(_dist, d);
        if (hi >= 0) return _speed[hi];
        hi = ~hi;
        float share = (d - _dist[hi - 1]) / (_dist[hi] - _dist[hi - 1]);
        return _speed[hi - 1] + (_speed[hi] - _speed[hi - 1]) * share;
    }

    /// <summary>
    /// The seconds the combined lap takes from one place to another (m along the lap), on the game's clock.
    /// <paramref name="to"/> at or before <paramref name="from"/> means across the start line. Walked in steps of five
    /// metres at most.
    /// </summary>
    public float TimeBetween(float from, float to)
    {
        from = Wrap(from);
        to = Wrap(to);
        float span = to - from;
        if (span <= 0) span += TrackLength;
        int steps = Math.Clamp((int)MathF.Ceiling(span / 5f), 1, 20000);
        float step = span / steps;
        double seconds = 0;
        float before = SpeedAt(from);
        for (int i = 1; i <= steps; i++)
        {
            float now = SpeedAt(from + i * step);
            seconds += step / Math.Max(0.5 * (before + now), 1.0);
            before = now;
        }
        return (float)seconds * _scale;
    }

    private float Wrap(float lapDistance)
    {
        if (TrackLength <= 0 || float.IsNaN(lapDistance)) return lapDistance;
        float d = lapDistance % TrackLength;
        return d < 0 ? d + TrackLength : d;
    }
}

/// <summary>
/// One piece of the night's combined lap: from where to where (m along the lap, on the ten-metre grid; <see cref="To"/>
/// before <see cref="From"/> is across the line), the seconds it takes in the combined lap (its pass and what its joins add),
/// and the driver it came from as a number.
/// </summary>
public sealed record FieldPiece(float From, float To, float Time, int Driver);
