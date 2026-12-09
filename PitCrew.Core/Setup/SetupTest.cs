using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Experiments;

namespace PitCrewSharp.Core.Setup;

/// <summary>Where a setup test stands.</summary>
public enum SetupTestState
{
    /// <summary>Carlo advised the change; the stint it came from is still running (its corners are the "before").</summary>
    Waiting,
    /// <summary>A new stint began with the setting still on the value it had: the change is not in the car yet.</summary>
    NotInCar,
    /// <summary>The change is in (or PitCrew cannot see the setting): the corners now are the "after".</summary>
    Measuring,
    /// <summary>Judged.</summary>
    Done,
}

/// <summary>What came out of a setup test.</summary>
public enum SetupTestVerdict
{
    None,
    /// <summary>Quicker through the corners by more than the noise.</summary>
    Better,
    /// <summary>Slower through the corners by more than the noise.</summary>
    Worse,
    /// <summary>Enough corners compared, but the difference is within the noise: the laps cannot tell.</summary>
    Unclear,
    /// <summary>Not enough comparable passes before and after (traffic, offs, a short stint).</summary>
    TooFew,
}

/// <summary>One corner of the comparison: the median time through it (corner + exit, s) before and after, and the passes.</summary>
public readonly record struct SetupTestCorner(int Turn, float Before, float After, int PassesBefore, int PassesAfter, float Noise)
{
    public float Difference => After - Before;
}

/// <summary>
/// Carlo's setup advice as a test the driver can check (9 December 2026): he suggests one change, PitCrew sees whether it
/// went into the car (the setup screen in AMS2 and RaceRoom, the setup file in LMU, the telemetry for brake bias, TC and
/// ABS), compares the corners of the stint before with the stint after, and says whether it helped: keep it or put it back.
///
/// The unit is the corner, not the lap: a lap time carries traffic and offs, the corner coach only counts clean passes.
/// Per corner the medians of the passes before and after (<see cref="ExperimentStats.Compare"/>, with its widening for few
/// passes); the lap estimate is the sum over the corners compared, its noise the root of the summed squares. On top comes
/// what a car does between two stints with nothing changed (track rubbering in, fuel, tyres): <see cref="DriftFloor"/> of
/// the time through those corners. The weekly proef measured 14.5% false alarms for "blocks" of laps against 5.2% for
/// alternating laps (Docs/experiments/FASE-0.md): a stint after a stint is a block, so the floor keeps "better" and "worse"
/// for what is bigger than a stint changes by itself. Smaller is "can't tell", said as such.
///
/// Pure logic; the coaching engine feeds it the stints, the corner passes and the setting's value.
/// </summary>
public sealed class SetupTest
{
    /// <summary>Passes of one corner needed on each side for that corner to count.</summary>
    public const int MinPassesEach = 3;
    /// <summary>Corners needed for a verdict.</summary>
    public const int MinCorners = 3;
    /// <summary>Laps of the stint after with counted passes before the verdict comes on the track.</summary>
    public const int LapsToJudge = 6;
    /// <summary>What a stint changes by itself, as a share of the time through the corners compared.</summary>
    public const float DriftFloor = 0.004f;

    private readonly Dictionary<int, List<float>> _before = new(), _after = new();
    private readonly HashSet<int> _afterLaps = new();

    public SetupChange Change { get; }
    /// <summary>The setting's value when Carlo advised the change, as the game shows it; null when PitCrew cannot see it.</summary>
    public string? ValueBefore { get; }
    /// <summary>The value at the start of the stint after; null when not seen.</summary>
    public string? ValueAfter { get; private set; }
    public SetupTestState State { get; private set; } = SetupTestState.Waiting;
    public SetupTestVerdict Verdict { get; private set; }
    /// <summary>The stint the advice came from (its corners are the "before").</summary>
    public int AdviceStint { get; }
    public int AfterStint { get; private set; } = -1;
    /// <summary>The comparison per corner, filled by the verdict.</summary>
    public IReadOnlyList<SetupTestCorner> Corners { get; private set; } = Array.Empty<SetupTestCorner>();
    /// <summary>After minus before over the corners compared (s per lap; negative = quicker), and its noise with the floor.</summary>
    public float LapDifference { get; private set; } = float.NaN;
    public float LapNoise { get; private set; } = float.NaN;
    public int LapsAfter => _afterLaps.Count;
    public int PassesBefore => _before.Values.Sum(l => l.Count);
    public int PassesAfter => _after.Values.Sum(l => l.Count);

    /// <summary>
    /// A test of <paramref name="change"/>, advised in stint <paramref name="stint"/>; <paramref name="earlier"/> are the
    /// passes of that stint so far, before the advice came (the same setup).
    /// </summary>
    public SetupTest(SetupChange change, string? valueBefore, int stint, IEnumerable<CornerRun> earlier)
    {
        Change = change;
        ValueBefore = Clean(valueBefore);
        AdviceStint = stint;
        foreach (var r in earlier) AddTo(_before, r);
    }

    /// <summary>A counted pass of a corner in stint <paramref name="stint"/>.</summary>
    public void AddRun(int stint, CornerRun run)
    {
        if (State is SetupTestState.Waiting or SetupTestState.NotInCar) AddTo(_before, run);
        else if (State == SetupTestState.Measuring && stint == AfterStint && AddTo(_after, run)) _afterLaps.Add(run.Lap);
    }

    /// <summary>
    /// A new stint began (out of the pits), with the setting on <paramref name="valueNow"/> (null: not seen). Returns the
    /// state after: <see cref="SetupTestState.NotInCar"/> when the value is seen and unchanged, <see cref="SetupTestState.Measuring"/>
    /// when the stint after starts, <see cref="SetupTestState.Done"/> when the stint after ended (judged with what it had).
    /// </summary>
    public SetupTestState NewStint(int stint, string? valueNow)
    {
        if (stint <= AdviceStint || State == SetupTestState.Done) return State;
        if (State == SetupTestState.Measuring)
        {
            Judge();
            return State;
        }
        valueNow = Clean(valueNow);
        if (ValueBefore != null && valueNow != null && string.Equals(ValueBefore, valueNow, StringComparison.OrdinalIgnoreCase))
        {
            State = SetupTestState.NotInCar;
            return State;
        }
        ValueAfter = valueNow;
        AfterStint = stint;
        State = SetupTestState.Measuring;
        return State;
    }

    /// <summary>Whether the change was seen going in: true (value changed), false (not changed), null (cannot see).</summary>
    public bool? SeenChanged => ValueBefore == null || ValueAfter == null ? null
        : !string.Equals(ValueBefore, ValueAfter, StringComparison.OrdinalIgnoreCase);

    /// <summary>On the track: judge once the stint after has <see cref="LapsToJudge"/> laps of counted passes.</summary>
    public bool ReadyToJudge => State == SetupTestState.Measuring && LapsAfter >= LapsToJudge;

    /// <summary>Compare before with after now and end the test.</summary>
    public void Judge()
    {
        var corners = new List<SetupTestCorner>();
        foreach (var (turn, after) in _after)
        {
            if (!_before.TryGetValue(turn, out var before)) continue;
            if (ExperimentStats.Compare(before, after, MinPassesEach) is not { } e) continue;
            corners.Add(new SetupTestCorner(turn, ExperimentStats.Median(before), ExperimentStats.Median(after),
                before.Count, after.Count, e.Noise));
        }
        Corners = corners.OrderBy(c => c.Turn).ToList();
        State = SetupTestState.Done;
        if (corners.Count < MinCorners)
        {
            Verdict = SetupTestVerdict.TooFew;
            return;
        }
        LapDifference = corners.Sum(c => c.Difference);
        float noise2 = corners.Sum(c => c.Noise * c.Noise);
        float floor = DriftFloor * corners.Sum(c => c.Before);
        LapNoise = MathF.Sqrt(noise2 + floor * floor);
        Verdict = MathF.Abs(LapDifference) < 2 * LapNoise ? SetupTestVerdict.Unclear
            : LapDifference < 0 ? SetupTestVerdict.Better : SetupTestVerdict.Worse;
    }

    private static bool AddTo(Dictionary<int, List<float>> side, CornerRun run)
    {
        if (!run.Valid || run.TurnNumber <= 0 || !float.IsFinite(run.TechTime) || run.TechTime <= 0) return false;
        if (!side.TryGetValue(run.TurnNumber, out var list)) side[run.TurnNumber] = list = new List<float>();
        list.Add(run.TechTime);
        return true;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
