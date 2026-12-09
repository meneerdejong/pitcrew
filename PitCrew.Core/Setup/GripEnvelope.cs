namespace PitCrewSharp.Core.Setup;

/// <summary>Where on the lap the grip is measured: corners by speed, and braking.</summary>
public enum GripBand { Slow, Medium, Fast, Braking }

/// <summary>A difference in grip between two stints that is bigger than their noise.</summary>
/// <param name="Percent">More (positive) or less grip after, in percent of before.</param>
/// <param name="Noise">What the two stints' spread and the change between stints allow (percent): the difference is at least twice this.</param>
public readonly record struct GripShift(GripBand Band, float Percent, float Noise);

/// <summary>
/// How much grip the car shows over a stint: per lap the 90th percentile of the cornering force in slow (under 100 km/h),
/// medium and fast (over 160 km/h) corners and of the deceleration under braking, from the car's own accelerations (the
/// g-g diagram). The car at its limit as it is driven, lap by lap, so two stints can be compared with their own noise.
///
/// Measured on recorded laps (26 October 2026): from lap to lap this moves 1-2% in ACC and RaceRoom, 2-4% in AMS2 and LMU
/// (fast corners in AMS2 7%), braking 2-8%. Between two stints it also moves by itself (<see cref="StintFloor"/>). A setup
/// step that changes the grip by less than that cannot be seen in a stint or two, so a stint comparison only names what is
/// clearly bigger (<see cref="Compare"/>).
/// </summary>
public sealed class GripEnvelope
{
    private const int Bands = 4;
    /// <summary>Below this much cornering (m/s²) the car is not in a corner.</summary>
    private const float CorneringFrom = 4f;
    /// <summary>More than this (m/s², 6 g) is a crash or a broken frame.</summary>
    private const float MaxAccel = 60f;
    /// <summary>A lap's value needs this many samples in the band.</summary>
    private const int MinSamples = 20;
    /// <summary>A stint needs this many laps with a value to be compared.</summary>
    public const int MinLaps = 4;

    /// <summary>
    /// What the grip moves between two stints by itself (percent, one standard deviation), on top of the lap-to-lap noise:
    /// tyres, fuel, track temperature, the driver warming up and learning. Measured on 30 October 2026 with tools/experiment-sim
    /// on 43 AMS2 sessions split where nothing on the car changed (halves; the middle third against the outer thirds): 2.1-2.3%
    /// in the corners, 2.0% braking. Over those splits and half a session against the next 4 or 6 laps (136 in all), the
    /// lap-to-lap noise alone called a clear shift in 23% (corners) and 35% (with braking); with this floor in 3% and 7%.
    /// Braking gets more because its outliers are bigger (with 2% it was 10%): it is mostly how hard the driver dares to
    /// brake, and that climbs lap after lap (16.5 to 21.8 m/s² over a ten-lap stint). Only AMS2 has enough recordings with
    /// the car's accelerations to measure it; the other games get the same floor until they do (experiment-sim prints it).
    /// </summary>
    public static float StintFloor(GripBand band) => band == GripBand.Braking ? 3f : 2f;

    private readonly List<float>[] _lap = Enumerable.Range(0, Bands).Select(_ => new List<float>()).ToArray();
    private readonly List<float>[] _laps = Enumerable.Range(0, Bands).Select(_ => new List<float>()).ToArray();
    private int _lapNo = int.MinValue;

    /// <param name="lap">Laps completed: a new number closes the lap before.</param>
    /// <param name="speed">m/s.</param>
    /// <param name="lateral">m/s² across the car (either sign).</param>
    /// <param name="longitudinal">m/s² along the car, positive braking.</param>
    public void Add(int lap, float speed, float lateral, float longitudinal, float brake)
    {
        if (lap != _lapNo)
        {
            CloseLap();
            _lapNo = lap;
        }
        if (float.IsNaN(lateral) || float.IsNaN(longitudinal) || MathF.Abs(lateral) > MaxAccel || MathF.Abs(longitudinal) > MaxAccel)
            return;
        float lat = MathF.Abs(lateral);
        if (lat >= CorneringFrom) _lap[(int)CorneringBand(speed)].Add(lat);
        if (brake > 0.3f && longitudinal >= CorneringFrom) _lap[(int)GripBand.Braking].Add(longitudinal);
    }

    /// <summary>The corner band at this speed (m/s): slow under 100 km/h, fast over 160.</summary>
    public static GripBand CorneringBand(float speed)
    {
        float kph = speed * 3.6f;
        return kph < 100f ? GripBand.Slow : kph < 160f ? GripBand.Medium : GripBand.Fast;
    }

    private void CloseLap()
    {
        for (int b = 0; b < Bands; b++)
        {
            var v = _lap[b];
            if (v.Count >= MinSamples)
            {
                v.Sort();
                _laps[b].Add(v[Math.Min(v.Count - 1, (int)(v.Count * 0.9f))]);
            }
            v.Clear();
        }
    }

    /// <summary>Finished laps with a value in this band.</summary>
    public int Laps(GripBand band) => _laps[(int)band].Count;

    /// <summary>The median over the finished laps (m/s²), NaN without any.</summary>
    public float Value(GripBand band) => Median(_laps[(int)band]);

    /// <summary>The lap-to-lap spread: the median distance from the median (m/s²), NaN without laps.</summary>
    public float Spread(GripBand band)
    {
        var v = _laps[(int)band];
        if (v.Count == 0) return float.NaN;
        float m = Median(v);
        return Median(v.Select(x => MathF.Abs(x - m)).ToList());
    }

    /// <summary>
    /// What changed from <paramref name="before"/> to <paramref name="after"/>, band by band, biggest first: only differences
    /// of at least twice the noise, which is the noise of the two stints' laps (<see cref="Difference"/>) together with what
    /// stints change by themselves (<see cref="StintFloor"/>). <paramref name="unclear"/> is the largest noise (percent) over
    /// the bands that could be compared, or NaN when none could. <paramref name="bands"/>: only these (all by default).
    /// </summary>
    public static List<GripShift> Compare(GripEnvelope before, GripEnvelope after, out float unclear, IEnumerable<GripBand>? bands = null)
    {
        var shifts = new List<GripShift>();
        unclear = float.NaN;
        foreach (GripBand band in bands ?? Enum.GetValues<GripBand>())
        {
            float percent = Difference(before, after, band, out float lapNoise);
            if (float.IsNaN(percent)) continue;
            float floor = StintFloor(band);
            float noise = MathF.Sqrt(lapNoise * lapNoise + floor * floor);
            unclear = float.IsNaN(unclear) ? noise : Math.Max(unclear, noise);
            if (MathF.Abs(percent) >= 2f * noise)
                shifts.Add(new GripShift(band, percent, noise));
        }
        return shifts.OrderByDescending(x => MathF.Abs(x.Percent)).ToList();
    }

    /// <summary>
    /// The difference in one band (percent of before), NaN when a stint has fewer than <see cref="MinLaps"/> laps in it.
    /// <paramref name="lapNoise"/>: what the laps of the two stints allow (percent), the standard error of two medians from
    /// their spread, without what changes between stints.
    /// </summary>
    public static float Difference(GripEnvelope before, GripEnvelope after, GripBand band, out float lapNoise)
    {
        lapNoise = float.NaN;
        int na = before.Laps(band), nb = after.Laps(band);
        if (na < MinLaps || nb < MinLaps) return float.NaN;
        float a = before.Value(band), b = after.Value(band);
        if (!(a > 0)) return float.NaN;
        // Median of n laps: about 1.25 x the standard deviation / sqrt(n); the spread (MAD) x 1.48 is that deviation.
        float se(GripEnvelope e, int n) => 1.25f * 1.4826f * e.Spread(band) / MathF.Sqrt(n);
        float sa = se(before, na), sb = se(after, nb);
        lapNoise = MathF.Sqrt(sa * sa + sb * sb) / a * 100f;
        return (b - a) / a * 100f;
    }

    private static float Median(List<float> values)
    {
        if (values.Count == 0) return float.NaN;
        var v = values.OrderBy(x => x).ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2f;
    }
}
