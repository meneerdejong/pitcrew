namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The skill ladder from the driving research (Docs/research/driving-coaching.md, §3 and §10): a driver gets faster rung by
/// rung, and a rung is only worth coaching once the one below it holds. Late braking is the last thing to work on, not the
/// first ("lap time comes from the middle of the corner", Suellio Almeida); consistency is built at the brake pedal first.
/// </summary>
public enum SkillRung
{
    /// <summary>Brake the same way every lap: the same marker, the same pressure.</summary>
    Consistency = 1,
    /// <summary>Minimum speed and rotation: how much speed the car carries through the middle of the corner.</summary>
    Rotation = 2,
    /// <summary>The line and the track: turn-in, using the width, getting back on the throttle.</summary>
    Line = 3,
    /// <summary>Trail braking: carrying the last of the brake into the corner and releasing it towards the apex.</summary>
    TrailBraking = 4,
    /// <summary>Moving the brake point: only once everything else holds.</summary>
    BrakePoint = 5,
}

/// <summary>
/// The principle behind a rung or a fault, in PitCrew's own words. It used to carry the video moment it was learned from
/// and the dashboards linked to it; the coaches pass on what PitCrew learned, they do not point players to where it was
/// learned (owner, 14 Oct 2026). The research and its sources stay in Docs/research.
/// </summary>
/// <param name="TextKey">The explanation in the app's language (a UI string key).</param>
public sealed record SkillPrinciple(string TextKey);

public static class SkillLadder
{
    /// <summary>Which rung a corner finding belongs to.</summary>
    public static SkillRung RungOf(FindingKind kind) => kind switch
    {
        FindingKind.BrakePointVaries or FindingKind.BrakeTooSoft => SkillRung.Consistency,
        FindingKind.ApexSlow or FindingKind.ApexFast or FindingKind.BrakeTooHard or FindingKind.Gear
            or FindingKind.LiftTooMuch or FindingKind.LiftInFlat or FindingKind.ThrottleEarly => SkillRung.Rotation,
        FindingKind.GripLeftApex => SkillRung.Rotation,
        FindingKind.ReleaseTooEarly or FindingKind.GripUnusedEntry => SkillRung.TrailBraking,
        FindingKind.BrakeWhileTurning => SkillRung.Line,   // straighten first: the line out of the corner before
        FindingKind.BrakeEarly or FindingKind.BrakeLate => SkillRung.BrakePoint,
        _ => SkillRung.Line,
    };

    /// <summary>The spoken introduction of a rung (with the principle behind it): "cc_rung_consistency".</summary>
    public static string Key(SkillRung rung) => rung switch
    {
        SkillRung.Consistency => "cc_rung_consistency",
        SkillRung.Rotation => "cc_rung_rotation",
        SkillRung.Line => "cc_rung_line",
        SkillRung.TrailBraking => "cc_rung_trail",
        _ => "cc_rung_brake_point",
    };

    /// <summary>The name of a rung on screen (a UI string key): "skill.rung.consistency".</summary>
    public static string NameKey(SkillRung rung) => rung switch
    {
        SkillRung.Consistency => "skill.rung.consistency",
        SkillRung.Rotation => "skill.rung.rotation",
        SkillRung.Line => "skill.rung.line",
        SkillRung.TrailBraking => "skill.rung.trail",
        _ => "skill.rung.brake_point",
    };

    /// <summary>Passes needed before the spread of a brake point says anything.</summary>
    public const int MinSpreadPasses = 4;

    /// <summary>
    /// How much the brake point moves from lap to lap: the spread of the brake points of the last passes (at most eight),
    /// as a standard deviation in metres, robust against the one pass where something else happened (the median distance
    /// to the median, scaled to a standard deviation). Null with fewer than <see cref="MinSpreadPasses"/> braked passes.
    /// </summary>
    public static float? BrakePointSpread(IEnumerable<CornerRun> runs, TrackCornerMap map)
    {
        var points = runs.Where(r => r.BrakePoint.HasValue).TakeLast(8).Select(r => r.BrakePoint!.Value).ToList();
        if (points.Count < MinSpreadPasses) return null;
        float reference = points[0];
        var offsets = points.Select(p => map.Delta(reference, p)).Where(d => MathF.Abs(d) <= 120f).OrderBy(d => d).ToList();
        if (offsets.Count < MinSpreadPasses) return null;
        float median = Median(offsets);
        var deviations = offsets.Select(d => MathF.Abs(d - median)).OrderBy(d => d).ToList();
        return Median(deviations) * 1.4826f;
    }

    /// <summary>
    /// From what spread a brake point is not yet "the same every lap" (metres). Suellio's standard is a fixed object, hit to
    /// the metre; at speed a metre is a few hundredths, so the bar rises a little with the speed at the brake point:
    /// 5 m below 140 km/h, about 7 m at 250 km/h.
    /// </summary>
    public static float SpreadThreshold(float entrySpeed) => MathF.Max(5f, 0.10f * entrySpeed);

    /// <summary>
    /// The principle behind a rung (Docs/research/driving-coaching.md §1, §4, §5).
    /// </summary>
    public static SkillPrinciple Principle(SkillRung rung) => rung switch
    {
        SkillRung.Consistency => new("skill.why.consistency"),
        SkillRung.Rotation => new("skill.why.rotation"),
        SkillRung.Line => new("skill.why.line"),
        SkillRung.TrailBraking => new("skill.why.trail"),
        _ => new("skill.why.brake_point"),
    };

    /// <summary>
    /// The standard deviation of the clean laps: those within 107% of the fastest (a lap with a spin says nothing about
    /// consistency). NaN with fewer than three.
    /// </summary>
    public static float LapSpread(IEnumerable<float> validLapTimes)
    {
        var all = validLapTimes.Where(l => l > 10f).ToList();
        if (all.Count < 3) return float.NaN;
        float fastest = all.Min();
        var laps = all.Where(l => l <= fastest * 1.07f).ToList();
        if (laps.Count < 3) return float.NaN;
        float mean = laps.Average();
        return MathF.Sqrt(laps.Sum(l => (l - mean) * (l - mean)) / (laps.Count - 1));
    }

    /// <summary>
    /// The control score of a whole recorded session (the dashboard): the passes measured on the corner map, the fastest
    /// pass per corner as the reference for the minimum speed, the median pass against it.
    /// </summary>
    public static ControlScore Score(IEnumerable<CornerRun> runs, TrackCornerMap map, IEnumerable<float> validLapTimes)
    {
        var spreads = new List<float>();
        var deltas = new List<float>();
        foreach (var turn in runs.Where(r => r.Valid).GroupBy(r => r.TurnNumber))
        {
            var passes = turn.OrderBy(r => r.Lap).ToList();
            if (BrakePointSpread(passes, map) is float s) spreads.Add(s);
            var best = passes.OrderBy(r => r.TechTime).First();
            if (passes.Count >= 3 && (best.Braked || best.LiftPoint != null || best.ThrottleOn != null))
            {
                var speeds = passes.Select(r => r.MinSpeedKph).OrderBy(v => v).ToList();
                deltas.Add(MathF.Max(0, best.MinSpeedKph - speeds[speeds.Count / 2]));
            }
        }
        spreads.Sort();
        return new ControlScore(spreads.Count > 0 ? spreads[spreads.Count / 2] : float.NaN, LapSpread(validLapTimes),
            deltas.Count > 0 ? deltas.Average() : float.NaN, spreads.Count);
    }

    /// <summary>
    /// Per corner of a recorded session: how many clean passes, how much the brake point moved, the minimum speed of the best
    /// pass against the typical (median) one, and the time between the typical pass and the best. For the website, which
    /// cannot measure corners itself (the corner coach runs in the app).
    /// </summary>
    public static List<CornerControl> CornerTable(IEnumerable<CornerRun> runs, TrackCornerMap map)
    {
        var table = new List<CornerControl>();
        foreach (var turn in runs.Where(r => r.Valid).GroupBy(r => r.TurnNumber).OrderBy(g => g.Key))
        {
            var passes = turn.OrderBy(r => r.Lap).ToList();
            var byTime = passes.OrderBy(r => r.TechTime).ToList();
            var best = byTime[0];
            var median = byTime[byTime.Count / 2];
            var speeds = passes.Select(r => r.MinSpeedKph).OrderBy(v => v).ToList();
            table.Add(new CornerControl(turn.Key, map.TurnByNumber(turn.Key)?.Name, passes.Count, BrakePointSpread(passes, map),
                best.MinSpeedKph, speeds[speeds.Count / 2], MathF.Max(0, median.TechTime - best.TechTime)));
        }
        return table;
    }

    /// <summary>The rung a session's control score points at: where to start next time, and which principle to explain.</summary>
    public static SkillRung WeakestRung(ControlScore score) =>
        !float.IsNaN(score.BrakePointSpread) && score.BrakePointSpread >= 5f ? SkillRung.Consistency
        : score.MinSpeedDelta >= 2f ? SkillRung.Rotation
        : !float.IsNaN(score.LapSpread) && score.LapSpread > 1f ? SkillRung.Consistency
        : SkillRung.Line;

    private static float Median(List<float> sorted) =>
        sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2f;
}

/// <summary>
/// The headline of a session (research §10.3: "make the headline score about control"): how the same the brake points
/// were, how close the laps were together and how much minimum speed was left on the table, with the lap time underneath.
/// </summary>
/// <param name="BrakePointSpread">The median brake-point spread over the braked corners (m); NaN without enough passes.</param>
/// <param name="LapSpread">The standard deviation of the clean laps (s); NaN with fewer than three.</param>
/// <param name="MinSpeedDelta">How much slower than the best pass the passes were through the middle (km/h, mean over the corners); NaN without passes.</param>
/// <param name="Corners">Corners that counted for the brake points.</param>
public sealed record ControlScore(float BrakePointSpread, float LapSpread, float MinSpeedDelta, int Corners);

/// <summary>One corner of a session for the website (<see cref="SkillLadder.CornerTable"/>).</summary>
/// <param name="BrakeSpread">How much the brake point moved (m); null without enough braked passes.</param>
/// <param name="TimeLeft">The typical (median) pass minus the best one (s).</param>
public sealed record CornerControl(int Turn, string? Name, int Passes, float? BrakeSpread, float BestMinKph, float MedianMinKph,
    float TimeLeft);
