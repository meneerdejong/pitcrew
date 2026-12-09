using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Core.Experiments;

/// <summary>What happened in a proef after a pass; the coach turns it into a line (CoachingEngine.Experiment).</summary>
public enum ExperimentEventKind
{
    /// <summary>The corner is chosen. <see cref="ExperimentEvent.Next"/> is null when reference passes come first.</summary>
    CornerChosen,
    /// <summary>The usual way through is known (<see cref="ExperimentEvent.Value"/>: km/h, or metres from the apex).</summary>
    ReferenceDone,
    /// <summary>A pass counted for the variant that was asked.</summary>
    Counted,
    /// <summary>A pass counted, but for the other variant than the one asked.</summary>
    CountedOther,
    /// <summary>A pass that was neither variant clearly.</summary>
    Unclear,
    /// <summary>A pass that did not count (traffic, off, a lap that was too slow, ...).</summary>
    NotCounted,
    /// <summary>A lap of the score proef is in (<see cref="ExperimentEvent.Value"/>: the brake point spread so far, m).</summary>
    LapDone,
    Done,
}

public readonly record struct ExperimentEvent(ExperimentEventKind Kind, string? Variant = null, string? Next = null,
    TrackTurn? Turn = null, float Value = float.NaN, int CountA = 0, int CountB = 0, string? Reason = null);

/// <summary>One measure of a finished proef: the medians of both variants and their difference with its noise.</summary>
public sealed record ExperimentMeasureResult(string Measure, float A, float B, float Difference, float Noise, bool Clear);

/// <summary>A finished proef, as it goes to the card and the server.</summary>
public sealed class ExperimentOutcome
{
    public string Slug { get; init; } = "";
    public int TurnNumber { get; init; }
    public string StartVariant { get; init; } = "";
    public int PassesA { get; init; }
    public int PassesB { get; init; }
    public ExperimentMeasureResult? Primary { get; init; }
    public IReadOnlyList<ExperimentMeasureResult> Measures { get; init; } = Array.Empty<ExperimentMeasureResult>();
    /// <summary>The score proef: the median brake point spread over the braking corners (m).</summary>
    public float? Score { get; init; }
    /// <summary>The score proef: at least half the braking corners under Jack's threshold.</summary>
    public bool? TargetMet { get; init; }
    public int Corners { get; init; }
    /// <summary>The score proef: braking corners under Jack's threshold.</summary>
    public int CornersUnder { get; init; }
    public DateTime DrivenAtUtc { get; init; }

    /// <summary>The variant that came out ahead for this driver, or null when the difference was not clear.</summary>
    public string? Better(ExperimentDefinition definition)
    {
        if (Primary is not { Clear: true } p || !definition.HasVariants) return null;
        bool bAhead = ExperimentMeasures.HigherIsBetter(p.Measure) ? p.Difference > 0 : p.Difference < 0;
        return bAhead ? definition.Variants[1] : definition.Variants[0];
    }
}

/// <summary>
/// Runs a proef on the passes Jack measures (CornerCoach.RunMeasured), following Fase 0 (Docs/experiments/FASE-0.md):
/// one corner, the variants lap by lap, starting with the variant the app drew for this driver, each pass sorted by what
/// the driver did. A pass of the other variant counts for that one; the next one asked is always the variant with fewer
/// passes, so a lap that went wrong is simply driven again. Done when both have <see cref="ExperimentDefinition.MinPassesEach"/>.
///
/// The score proef (the same brake point) takes every braking corner, lap after lap, and is done after that many laps.
/// No speech and no clock here: the coach says what the events mean, and the caller gives the time.
/// </summary>
public sealed class ExperimentRunner
{
    /// <summary>Passes driven the usual way first, for a proef that compares with the usual (apex speed, throttle).</summary>
    public const int ReferencePasses = 2;
    /// <summary>A deliberate pass "three km/h faster" counts from this much over the usual speed at the slowest point.</summary>
    public const float FasterFromKph = 2f;
    /// <summary>A pass the usual way is within this much of the usual speed.</summary>
    public const float UsualWithinKph = 1.5f;
    /// <summary>Earlier or later on the throttle than usual by this much (m) is the variant.</summary>
    public const float ThrottleShiftMetres = 5f;

    private readonly ExperimentDefinition _def;
    private readonly List<CornerRun> _a = new(), _b = new(), _reference = new();
    private readonly Dictionary<int, List<CornerRun>> _scan = new();
    private int _scanLap = int.MinValue;
    private readonly Dictionary<int, List<CornerRun>> _braked = new();
    private readonly Dictionary<int, HashSet<int>> _lapTurns = new();
    private int _lapsDone;
    private int _lastLap = int.MinValue;
    private float _usual = float.NaN;

    public ExperimentRunner(ExperimentDefinition definition, bool startWithB, DateTime? startedUtc = null)
    {
        _def = definition;
        StartVariant = definition.HasVariants ? definition.Variants[startWithB ? 1 : 0] : "";
        Next = StartVariant.Length > 0 ? StartVariant : null;
        StartedUtc = startedUtc ?? DateTime.UtcNow;
    }

    public ExperimentDefinition Definition => _def;
    public string StartVariant { get; }
    public DateTime StartedUtc { get; }
    /// <summary>The corner of the proef, once chosen (not for the score proef).</summary>
    public TrackTurn? Turn { get; private set; }
    /// <summary>The variant asked for the next pass; null while the corner or the usual is not known yet.</summary>
    public string? Next { get; private set; }
    public int CountA => _a.Count;
    public int CountB => _b.Count;
    public int LapsDone => _lapsDone;
    public float Usual => _usual;
    public bool Done => Outcome != null;
    public ExperimentOutcome? Outcome { get; private set; }
    public bool IsScore => !_def.HasVariants;
    private bool NeedsReference => _def.Detector is "apex_speed" or "throttle_timing";
    private bool WaitingForReference => NeedsReference && _reference.Count < ReferencePasses;

    /// <summary>A pass Jack measured, live. <paramref name="counted"/>: he counted it (valid, no traffic in the way, no incident).</summary>
    public List<ExperimentEvent> OnRun(CornerRun run, bool counted, TrackCornerMap map, DateTime nowUtc)
    {
        var events = new List<ExperimentEvent>();
        if (Done || map.Provisional) return events;
        if (IsScore) return OnScoreRun(run, counted, map, nowUtc, events);

        if (Turn == null)
        {
            Turn = ChooseFromMap(map) ?? ChooseFromRuns(run, counted, map);
            if (Turn == null) return events;
            if (WaitingForReference) Next = null;
            events.Add(new ExperimentEvent(ExperimentEventKind.CornerChosen, Next: Next, Turn: Turn));
            // A pass of this corner before it was chosen was not driven for the proef
            if (run.TurnNumber == Turn.Number) return events;
        }
        if (run.TurnNumber != Turn.Number) return events;

        if (!counted)
        {
            events.Add(new ExperimentEvent(ExperimentEventKind.NotCounted, Next: Next, Turn: Turn, CountA: CountA,
                CountB: CountB, Reason: run.InvalidReason));
            return events;
        }

        if (WaitingForReference)
        {
            _reference.Add(run);
            if (_reference.Count == ReferencePasses)
            {
                _usual = _def.Detector == "apex_speed"
                    ? ExperimentStats.Median(_reference.Select(r => r.MinSpeedKph).ToList())
                    : ExperimentStats.Median(_reference.Select(r => ExperimentVariants.ThrottleFromApex(r, map)).OfType<float>().ToList());
                if (float.IsNaN(_usual))
                {
                    _reference.Clear();   // no throttle point found: drive the usual passes again
                    return events;
                }
                Next = StartVariant;
                events.Add(new ExperimentEvent(ExperimentEventKind.ReferenceDone, Next: Next, Turn: Turn, Value: _usual));
            }
            return events;
        }

        string? did = Classify(run, map);
        if (did == null)
        {
            events.Add(new ExperimentEvent(ExperimentEventKind.Unclear, Next: Next, Turn: Turn, CountA: CountA, CountB: CountB,
                Value: Lever(run, map)));
            return events;
        }
        string asked = Next ?? StartVariant;
        (did == _def.Variants[0] ? _a : _b).Add(run);
        int need = _def.MinPassesEach;
        if (CountA >= need && CountB >= need)
        {
            Next = null;
            Outcome = Finish(nowUtc);
            events.Add(new ExperimentEvent(ExperimentEventKind.Done, Variant: did, Turn: Turn, CountA: CountA, CountB: CountB));
            return events;
        }
        Next = CountA >= need ? _def.Variants[1]
             : CountB >= need ? _def.Variants[0]
             : CountA < CountB ? _def.Variants[0]
             : CountB < CountA ? _def.Variants[1]
             : did == _def.Variants[0] ? _def.Variants[1] : _def.Variants[0];
        events.Add(new ExperimentEvent(did == asked ? ExperimentEventKind.Counted : ExperimentEventKind.CountedOther,
            Variant: did, Next: Next, Turn: Turn, CountA: CountA, CountB: CountB, Value: Lever(run, map)));
        return events;
    }

    /// <summary>Which variant the pass was, or null when neither clearly.</summary>
    private string? Classify(CornerRun run, TrackCornerMap map)
    {
        switch (_def.Detector)
        {
            case "brake_style":
                return ExperimentVariants.BrakeStyle(run, map);
            case "apex_speed":
            {
                float d = run.MinSpeedKph - _usual;
                return d >= FasterFromKph ? _def.Variants[1] : MathF.Abs(d) <= UsualWithinKph ? _def.Variants[0] : null;
            }
            case "throttle_timing":
            {
                if (ExperimentVariants.ThrottleFromApex(run, map) is not float at) return null;
                float d = at - _usual;
                // variants: late (A), early (B)
                return d <= -ThrottleShiftMetres ? _def.Variants[1] : d >= ThrottleShiftMetres ? _def.Variants[0] : null;
            }
        }
        return null;
    }

    /// <summary>What the driver changed in this pass, for the line: km/h against the usual, metres of throttle against the
    /// usual, metres of brake past the turn-in. NaN when it does not apply.</summary>
    public float Lever(CornerRun run, TrackCornerMap map) => _def.Detector switch
    {
        "apex_speed" => run.MinSpeedKph - _usual,
        "throttle_timing" => ExperimentVariants.ThrottleFromApex(run, map) is float at ? at - _usual : float.NaN,
        "brake_style" => run.BrakeRelease is float rel && run.TurnIn is float ti ? map.Delta(ti, rel) : float.NaN,
        _ => float.NaN,
    };

    /// <summary>The corner by what the map shows: the slowest braking corner, or the one before the longest straight.</summary>
    private TrackTurn? ChooseFromMap(TrackCornerMap map)
    {
        var braked = Candidates(map);
        if (braked.Count == 0) return null;
        return _def.Corners switch
        {
            "one_slow" => braked.OrderBy(t => t.MinSpeedKph).First(),
            "one_onto_straight" => braked.OrderByDescending(t => StraightAfter(map, t)).First(),
            _ => null,
        };
    }

    /// <summary>The hardest braking corner (most speed lost on the brakes), from the first lap with most braking corners measured.</summary>
    private TrackTurn? ChooseFromRuns(CornerRun run, bool counted, TrackCornerMap map)
    {
        if (_def.Corners != "one_heavy_braking") return null;
        var candidates = Candidates(map);
        if (run.Lap != _scanLap)
        {
            var lap = _scan.Values.SelectMany(l => l).Where(r => r.Lap == _scanLap).ToList();
            if (lap.Count >= Math.Max(2, candidates.Count / 2))
            {
                var hardest = lap.OrderByDescending(r => r.EntrySpeed - r.MinSpeed).First();
                var turn = candidates.FirstOrDefault(t => t.Number == hardest.TurnNumber);
                if (turn != null) return turn;
            }
            _scan.Clear();
            _scanLap = run.Lap;
        }
        if (counted && run.Braked && candidates.Any(t => t.Number == run.TurnNumber))
            (_scan.TryGetValue(run.TurnNumber, out var l) ? l : _scan[run.TurnNumber] = new()).Add(run);
        return null;
    }

    /// <summary>Braking corners on their own: a chicane's parts and linked corners leave out, unless nothing else is left.</summary>
    private static List<TrackTurn> Candidates(TrackCornerMap map)
    {
        var braked = map.Turns.Where(t => t.Braked).ToList();
        var single = braked.Where(t => !t.Linked && !t.GroupedWithNext && t.GroupSize <= 1).ToList();
        return single.Count > 0 ? single : braked;
    }

    private static float StraightAfter(TrackCornerMap map, TrackTurn turn)
    {
        int i = map.Turns.IndexOf(turn);
        var next = map.Turns[(i + 1) % map.Turns.Count];
        return map.Forward(turn.End, next.Start);
    }

    private List<ExperimentEvent> OnScoreRun(CornerRun run, bool counted, TrackCornerMap map, DateTime nowUtc, List<ExperimentEvent> events)
    {
        var candidates = map.Turns.Where(t => t.Braked).Select(t => t.Number).ToHashSet();
        if (candidates.Count == 0) return events;
        if (run.Lap > _lastLap && _lastLap != int.MinValue && _lapTurns.TryGetValue(_lastLap, out var turns)
            && turns.Count * 2 >= candidates.Count)
        {
            _lapsDone++;
            float spread = Spread(map, out _, out _);
            if (_lapsDone >= _def.MinPassesEach)
            {
                Outcome = FinishScore(map, nowUtc);
                events.Add(new ExperimentEvent(ExperimentEventKind.Done, Value: Outcome.Score ?? float.NaN, CountA: _lapsDone));
                return events;
            }
            events.Add(new ExperimentEvent(ExperimentEventKind.LapDone, Value: spread, CountA: _lapsDone));
        }
        _lastLap = Math.Max(_lastLap, run.Lap);
        if (!counted || !run.Braked || !candidates.Contains(run.TurnNumber)) return events;
        (_braked.TryGetValue(run.TurnNumber, out var list) ? list : _braked[run.TurnNumber] = new()).Add(run);
        (_lapTurns.TryGetValue(run.Lap, out var set) ? set : _lapTurns[run.Lap] = new()).Add(run.TurnNumber);
        return events;
    }

    /// <summary>The median brake point spread over the braking corners that have enough passes (NaN before four), and how
    /// many of those corners are under Jack's threshold.</summary>
    private float Spread(TrackCornerMap map, out int corners, out int under)
    {
        var spreads = new List<float>();
        under = 0;
        foreach (var passes in _braked.Values)
        {
            if (SkillLadder.BrakePointSpread(passes, map) is not float s) continue;
            spreads.Add(s);
            // the threshold takes the speed at the brake point in m/s (5 m below 140 km/h, about 7 m at 250 km/h)
            float entry = ExperimentStats.Median(passes.Select(p => p.EntrySpeed).ToList());
            if (s < SkillLadder.SpreadThreshold(entry)) under++;
        }
        corners = spreads.Count;
        return spreads.Count > 0 ? ExperimentStats.Median(spreads) : float.NaN;
    }

    private ExperimentOutcome FinishScore(TrackCornerMap map, DateTime nowUtc)
    {
        float spread = Spread(map, out int corners, out int under);
        return new ExperimentOutcome
        {
            Slug = _def.Slug, PassesA = _lapsDone, Corners = corners, CornersUnder = under, DrivenAtUtc = nowUtc,
            Score = float.IsNaN(spread) ? null : spread, TargetMet = corners > 0 ? under * 2 >= corners : null,
        };
    }

    private ExperimentOutcome Finish(DateTime nowUtc)
    {
        var results = new List<ExperimentMeasureResult>();
        foreach (var m in _def.Measures)
        {
            var va = _a.Select(r => ExperimentMeasures.Value(m, r)).Where(float.IsFinite).ToList();
            var vb = _b.Select(r => ExperimentMeasures.Value(m, r)).Where(float.IsFinite).ToList();
            if (ExperimentStats.Compare(va, vb) is { } e)
                results.Add(new ExperimentMeasureResult(m, ExperimentStats.Median(va), ExperimentStats.Median(vb), e.Difference, e.Noise, e.Clear));
        }
        return new ExperimentOutcome
        {
            Slug = _def.Slug, TurnNumber = Turn?.Number ?? 0, StartVariant = StartVariant, PassesA = CountA, PassesB = CountB,
            Primary = results.FirstOrDefault(r => _def.Measures.Length > 0 && r.Measure == _def.Measures[0]),
            Measures = results, Corners = 1, DrivenAtUtc = nowUtc,
        };
    }
}
