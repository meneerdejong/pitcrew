using System.Text.Json;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What this car can do on this track: the lap its measured limits allow on the line of the quick laps (the archive's night,
/// Server/tools/archive/ideal_lap.py, 11 November 2026). The night drives a point mass along the reference lap's line with
/// the cornering grip, braking and acceleration measured for the car over every driver's telemetry, and never slower than
/// the quick laps themselves went. So it is one step past the reference lap: not what the quick drivers do, but what the car
/// holds where they drive.
///
/// Read from %LOCALAPPDATA%\PitCrew\Reference\ideal\, beside the reference laps and under the same file names. Coaches use
/// it only when the night calls it 'good' (<see cref="Good"/>): not when the car is measured thinly, and not when a lap was
/// driven that the model can not explain (a banked oval).
/// </summary>
public sealed class IdealLap
{
    private readonly float[] _dist;      // metres along the lap, rising
    private readonly float[] _speed;     // m/s

    private IdealLap(float lapTime, float quickLapTime, float level, string trust, float trackLength,
        IReadOnlyList<IdealCorner> corners, float[] dist, float[] speed)
    {
        LapTime = lapTime;
        QuickLapTime = quickLapTime;
        Level = level;
        Trust = trust;
        TrackLength = trackLength;
        Corners = corners;
        _dist = dist;
        _speed = speed;
    }

    /// <summary>The lap the car's limits allow, in seconds on the game's own clock.</summary>
    public float LapTime { get; }
    /// <summary>The quick laps it is laid beside (the reference lap), same clock.</summary>
    public float QuickLapTime { get; }
    /// <summary>How much more than its measured limit the car showed on this track (1 or a little more).</summary>
    public float Level { get; }
    /// <summary>"good", "thin" (the car is measured thinly) or "refuted" (someone drove faster than the model can explain).</summary>
    public string Trust { get; }
    public bool Good => Trust == "good";
    public float TrackLength { get; }
    public IReadOnlyList<IdealCorner> Corners { get; }
    public int Points => _dist.Length;

    /// <summary>
    /// The night's file for one car and track, or null when it is not one (another version, too few points, no lap time).
    /// The night times both laps along the line; the quick laps' own clock sets the scale, so the times read as lap times
    /// of the game.
    /// </summary>
    public static IdealLap? Parse(JsonElement root)
    {
        static float F(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetSingle(out float f) && float.IsFinite(f) ? f : float.NaN;
        if (root.ValueKind != JsonValueKind.Object || F(root, "version") != 1f
            || !root.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array) return null;
        float ideal = F(root, "ideal_lap"), driven = F(root, "driven_lap"), clock = F(root, "reference_lap");
        if (!(ideal > 0) || !(driven > 0) || ideal > driven * 1.0005f) return null;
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
        var corners = new List<IdealCorner>();
        if (root.TryGetProperty("corners", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var c in list.EnumerateArray())
            {
                float at = F(c, "dist"), car = F(c, "car"), fast = F(c, "fast");
                if (float.IsNaN(at) || !(car > 0) || !(fast > 0)) continue;
                float gain = F(c, "gain"), gainIn = F(c, "gain_in"), gainOut = F(c, "gain_out");
                corners.Add(new IdealCorner(at, F(c, "from"), F(c, "to"), car, fast,
                    float.IsNaN(gain) ? 0 : gain, float.IsNaN(gainIn) ? 0 : gainIn, float.IsNaN(gainOut) ? 0 : gainOut));
            }
        float scale = clock > 0 ? clock / driven : 1f;
        if (scale is < 0.95f or > 1.05f) scale = 1f;      // two clocks that far apart are not the same lap
        float level = F(root, "level");
        string trust = root.TryGetProperty("trust", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        float length = F(root, "track_length");
        return new IdealLap(ideal * scale, driven * scale, float.IsNaN(level) ? 1f : level, trust,
            length > 0 ? length : dist[^1] + (dist[^1] - dist[0]) / (dist.Count - 1) / 2f, corners, dist.ToArray(), speed.ToArray());
    }

    /// <summary>The speed the car can carry at a place on the lap (m/s), between the night's points.</summary>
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
    /// The slowest the car has to go between two places on the lap (m/s): its speed through a corner that lies there.
    /// <paramref name="to"/> before <paramref name="from"/> means across the start line.
    /// </summary>
    public float SlowestBetween(float from, float to)
    {
        from = Wrap(from);
        to = Wrap(to);
        float slowest = MathF.Min(SpeedAt(from), SpeedAt(to));
        for (int i = 0; i < _dist.Length; i++)
        {
            bool inside = from <= to ? _dist[i] >= from && _dist[i] <= to : _dist[i] >= from || _dist[i] <= to;
            if (inside && _speed[i] < slowest) slowest = _speed[i];
        }
        return slowest;
    }

    private float Wrap(float lapDistance)
    {
        if (TrackLength <= 0 || float.IsNaN(lapDistance)) return lapDistance;
        float d = lapDistance % TrackLength;
        return d < 0 ? d + TrackLength : d;
    }
}

/// <summary>
/// One corner of the ideal lap: where its slowest point lies (m along the lap) and the stretch that belongs to it, the
/// speed the car can hold and the speed the quick laps carry (km/h), and the time the quick laps leave to the car there
/// (s), split in the way in and the way out.
/// </summary>
public sealed record IdealCorner(float Dist, float From, float To, float CarKph, float FastKph, float Gain, float GainIn, float GainOut);
