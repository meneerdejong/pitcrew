namespace PitCrewSharp.Core.Coaching;

/// <summary>Where the brake trainer's target comes from.</summary>
public enum BrakeTraceSource
{
    /// <summary>The driver's own best pass of the corner (the one Jack coaches from).</summary>
    Own,
    /// <summary>The reference lap Jack compares with (the fast laps, or the fastest lap here), when there is no own pass yet.</summary>
    Reference,
}

/// <summary>What the meter shows at this moment.</summary>
public enum BrakeMeterPhase
{
    /// <summary>The brake point is coming: off the brake still, the peak ahead is shown as an outline.</summary>
    Approach,
    /// <summary>In the braking zone: the green zone follows the target from the peak down to the release.</summary>
    Braking,
    /// <summary>Just after the release: how much of the braking zone was in the green.</summary>
    Result,
}

/// <summary>
/// One braking zone as the brake trainer follows it: the brake pressure of a pass of the corner along the lap (every
/// <see cref="SessionTrace.Step"/> metres from the brake point to the release), scaled so its peak is the pressure Jack asks
/// for (<see cref="CornerTargets.BrakePercent"/>). The shape is the pass's own: the peak at the brake point, then the bleed
/// off toward the apex (trail braking).
/// </summary>
public sealed class BrakeTrace
{
    public int Turn { get; init; }
    public BrakeTraceSource Source { get; init; }
    /// <summary>The brake point, metres from the line (as the corner map counts).</summary>
    public float Start { get; init; }
    /// <summary>Metres from the brake point to the release.</summary>
    public float Length { get; init; }
    /// <summary>The target pressure (0..1) every <see cref="SessionTrace.Step"/> metres from <see cref="Start"/>.</summary>
    public required float[] Target { get; init; }
    /// <summary>The peak of <see cref="Target"/>: the pressure Jack says, rounded to 5 percent as he says it.</summary>
    public float Peak { get; init; }
    /// <summary>Half the width of the green zone (0..1): <see cref="PressureBand.Slack"/>, wider where the quick passes differ.</summary>
    public float Tolerance { get; init; }

    /// <summary>The narrowest and widest the green zone is, each side of the target.</summary>
    public const float MinTolerance = 0.06f, MaxTolerance = 0.15f;

    /// <summary>The target <paramref name="x"/> metres after the brake point, between the grid points; 0 outside the zone.</summary>
    public float TargetAt(float x)
    {
        if (x < 0 || x > Length || Target.Length == 0) return 0f;
        float f = x / SessionTrace.Step;
        int i = Math.Clamp((int)MathF.Floor(f), 0, Target.Length - 1);
        if (i + 1 >= Target.Length) return Target[i];
        float frac = f - i;
        return Target[i] + (Target[i + 1] - Target[i]) * frac;
    }

    /// <summary>
    /// The braking zone of <paramref name="run"/>, or null when the pass did not brake or kept no trace (a pass from an earlier
    /// session keeps only its numbers). The peak is the pass's own band target when the quick passes agree (its
    /// <see cref="CornerRun.Pressure"/>), else its own peak: the same number Jack speaks.
    /// </summary>
    public static BrakeTrace? From(CornerRun run, TrackCornerMap map, BrakeTraceSource source)
    {
        if (run.Window is not { } w || run.BrakePoint is not float bp || w.Count < 3) return null;
        float end = run.BrakeRelease ?? run.ApexPoint;
        float startD = map.Normalize(w.StartU);
        int i0 = w.IndexAt(w.StartU + map.Forward(startD, bp));
        int i1 = w.IndexAt(w.StartU + map.Forward(startD, end));
        if (i1 - i0 < 2) return null;

        // Over 10 metres (two grid points each side), as the grip measures: one twitch of the foot is no target.
        var shape = new float[i1 - i0 + 1];
        float max = 0f;
        for (int i = i0; i <= i1; i++)
        {
            float sum = 0;
            int n = 0;
            for (int j = Math.Max(i0, i - 2); j <= Math.Min(i1, i + 2); j++) { sum += w.Brake[j]; n++; }
            shape[i - i0] = sum / n;
            max = Math.Max(max, shape[i - i0]);
        }
        if (max < 0.05f) return null;

        float peak = Spoken(run.Pressure?.Target ?? run.PeakBrake);
        float scale = peak / max;
        for (int i = 0; i < shape.Length; i++) shape[i] = Math.Clamp(shape[i] * scale, 0f, 1f);

        float spread = run.Pressure is { } band ? (band.High - band.Low) / 2f : 0f;
        return new BrakeTrace
        {
            Turn = run.TurnNumber,
            Source = source,
            Start = map.Normalize(bp),
            Length = (shape.Length - 1) * SessionTrace.Step,
            Target = shape,
            Peak = peak,
            Tolerance = Math.Clamp(PressureBand.Slack + spread, MinTolerance, MaxTolerance),
        };
    }

    /// <summary>A pressure as Jack says it: to 5 percent (CornerTargets.BrakePercent), at least 5.</summary>
    public static float Spoken(float pressure) => Math.Clamp(MathF.Round(pressure * 20f) / 20f, 0.05f, 1f);
}

/// <summary>What the brake meter on the HUD shows now. All pressures 0..1.</summary>
/// <param name="Pressure">The driver's brake pedal now.</param>
/// <param name="Target">The target now (in the approach: the peak to come).</param>
/// <param name="Low">The bottom of the green zone.</param>
/// <param name="High">The top of the green zone.</param>
/// <param name="Next">The target a moment ahead (<see cref="BrakeTrainer.PreviewSeconds"/>): where the foot is going.</param>
/// <param name="Progress">Approach: 0 far off, 1 at the brake point. Braking: 0 at the brake point, 1 at the release.</param>
/// <param name="Score">The share of the braking zone in the green so far (Braking) or in all (Result); NaN before any of it.</param>
public sealed record BrakeMeterState(BrakeMeterPhase Phase, int Turn, BrakeTraceSource Source, float Pressure, float Target,
    float Low, float High, float Next, float Progress, float Score)
{
    /// <summary>-1 under the green zone, 0 in it, +1 over it. In the approach any real braking is over (too early).</summary>
    public int Verdict => Phase == BrakeMeterPhase.Approach
        ? (Pressure >= BrakeTrainer.BrakeOn ? 1 : 0)
        : Pressure < Low ? -1 : Pressure > High ? 1 : 0;
}

/// <summary>What stood out in a braking zone, for Jack to say after it (<see cref="BrakeZoneResult.Verdict"/>).</summary>
public enum BrakeZoneVerdict
{
    /// <summary>Nothing worth a word: not good enough to praise, no one thing wrong.</summary>
    None,
    /// <summary>Most of the zone in the green, on the brake point.</summary>
    Good,
    /// <summary>On the brakes before the brake point.</summary>
    Early,
    /// <summary>On the brakes after it.</summary>
    Late,
    /// <summary>Under the green at the start of the zone: not enough pressure up front.</summary>
    Soft,
    /// <summary>Over the green at the start: more than the corner needs.</summary>
    Hard,
    /// <summary>Under the green later in the zone: off the brake before the apex.</summary>
    ReleaseEarly,
    /// <summary>Over the green later in the zone: the pressure held too long.</summary>
    ReleaseLate,
}

/// <summary>
/// One braking zone as the driver did it, when it ends (<see cref="BrakeTrainer.ZoneFinished"/>).
/// </summary>
/// <param name="Score">Share of the zone's frames in the green.</param>
/// <param name="EarlyMetres">Metres before the brake point the driver was on the brakes (and stayed on), else null.</param>
/// <param name="LateMetres">Metres after the brake point the driver first braked, else null.</param>
/// <param name="PeakUnder">Share of the first part of the zone (the peak, <see cref="BrakeTrainer.PeakPart"/>) under the green.</param>
/// <param name="PeakOver">... over the green.</param>
/// <param name="BleedUnder">Share of the rest (the bleed-off) under the green.</param>
/// <param name="BleedOver">... over the green.</param>
/// <param name="Peak">The target's peak (0..1): the pressure Jack asks for.</param>
public sealed record BrakeZoneResult(int Turn, BrakeTraceSource Source, float Score, float? EarlyMetres, float? LateMetres,
    float PeakUnder, float PeakOver, float BleedUnder, float BleedOver, float Peak)
{
    /// <summary>A zone this much in the green, on the brake point, is good braking.</summary>
    public const float GoodScore = 0.7f;
    /// <summary>The brake point missed by this much (metres) is the first thing to say, before the pressure.</summary>
    public const float EarlyFrom = 15f, LateFrom = 10f;
    /// <summary>A part of the zone this much out of the green, one way, is the one thing wrong.</summary>
    public const float OutFrom = 0.4f;

    /// <summary>
    /// The one thing to say: the brake point first (the beeps say where it is, so a miss is news), then the side of the green
    /// the most of a part of the zone was on, then praise for a zone that was mostly in it. A part well out of the green is
    /// said even when the zone as a whole scored well: a soft start in a long zone is still a soft start.
    /// </summary>
    public BrakeZoneVerdict Verdict
    {
        get
        {
            if (EarlyMetres >= EarlyFrom) return BrakeZoneVerdict.Early;
            if (LateMetres >= LateFrom) return BrakeZoneVerdict.Late;
            var worst = new[]
            {
                (Share: PeakUnder, Verdict: BrakeZoneVerdict.Soft), (Share: PeakOver, Verdict: BrakeZoneVerdict.Hard),
                (Share: BleedUnder, Verdict: BrakeZoneVerdict.ReleaseEarly), (Share: BleedOver, Verdict: BrakeZoneVerdict.ReleaseLate),
            }.MaxBy(w => w.Share);
            // Over the green where the target is 100% already cannot be harder braking: the pressure was held past the peak
            if (worst.Share >= OutFrom) return worst.Verdict == BrakeZoneVerdict.Hard && Peak >= 0.975f ? BrakeZoneVerdict.ReleaseLate : worst.Verdict;
            return Score >= GoodScore ? BrakeZoneVerdict.Good : BrakeZoneVerdict.None;
        }
    }
}

/// <summary>
/// The brake trainer (13 December 2026). The owner: "Jack already says when to brake and with how much pressure. But I want a
/// way for the player to see how much pressure he is giving and how he needs to bleed off the pressure to trailbrake
/// correctly." A meter on top of the HUD shows the brake pedal with a green zone to keep it in: the target trace of the
/// corner (<see cref="BrakeTrace"/>), from the driver's own best pass as Jack has it (<see cref="CornerCoach.BestRun"/>), else
/// the quickest pass of this session that kept its trace, else the reference lap Jack compares with
/// (<see cref="CornerCoach.RivalRun"/>). It follows the distance along the lap, as Jack's count-down does: at the brake point
/// the zone is at the peak, then it moves down with the bleed-off to the release.
/// No model of its own: the brake point, the release and the pressure are Jack's measures (<see cref="CornerMeasure"/>).
/// </summary>
public sealed class BrakeTrainer
{
    /// <summary>The meter shows this long before the brake point (seconds at the speed now), between the two distances.</summary>
    public const float LeadSeconds = 1.2f, MinLead = 30f, MaxLead = 160f;
    /// <summary>How far ahead the arrow looks (seconds at the speed now).</summary>
    public const float PreviewSeconds = 0.3f;
    /// <summary>How long the result stays after the release (seconds).</summary>
    public const float ResultSeconds = 1.6f;
    /// <summary>The zone counts on a little past the release: the foot comes off over a few metres.</summary>
    public const float Tail = 4f;
    /// <summary>Braking counts from here (CornerMeasure's BrakeOn).</summary>
    public const float BrakeOn = 0.10f;
    /// <summary>A zone with fewer frames than this gets no result (a pass cut short, a replay jump).</summary>
    private const int MinScoredFrames = 5;

    private readonly Dictionary<int, (CornerRun Run, PressureBand? Band, BrakeTrace? Trace)> _cache = new();
    private TrackCornerMap? _cacheFor;

    // The braking zone being scored
    private int _scoringTurn = -1;
    private BrakeTraceSource _scoringSource;
    private int _inZone, _frames;
    private BrakeMeterState? _result;
    // What the driver did in the zone being scored: where he first braked, and each part's frames out of the green
    private float? _earlyMetres, _lateMetres;
    private int _earlyTurn = -1;
    private float _earlyGap;
    private bool _braked;
    private int _peakFrames, _peakUnder, _peakOver, _bleedFrames, _bleedUnder, _bleedOver;
    private float _scoringPeak;

    /// <summary>The first part of a zone (share of its length) is the peak; after it the bleed-off.</summary>
    public const float PeakPart = 0.35f;

    /// <summary>A braking zone ended: what the driver did in it (Jack says something about it when he does not count down).</summary>
    public event Action<BrakeZoneResult>? ZoneFinished;
    // The zone just finished: not entered again while the car is still in it or just past it. LMU's lap distance jumps back
    // 15 to 35 m in slow corners (Fuji replay, 13 December): the meter went Result, Braking, Result in one hairpin and scored
    // it twice, and the count-down beeps' check counted a zone without them.
    private int _finishedTurn = -1;
    /// <summary>How far past a finished zone the car must be before that zone can start again (metres).</summary>
    public const float FinishedClear = 60f;
    private float _resultUntil = float.NegativeInfinity;

    /// <summary>How far ahead the next brake point is looked for (seconds at this speed): the count-down beeps start there.</summary>
    public const float CountLookSeconds = 2.5f;

    /// <summary>
    /// The next brake point ahead and the metres to it, within <see cref="CountLookSeconds"/> (at least <see cref="MinLead"/>);
    /// null when none is that close. Set by every <see cref="Follow"/>, also inside a braking zone (a chicane's second one).
    /// </summary>
    public (int Turn, float Gap)? NextBrake { get; private set; }

    public void Reset()
    {
        NextBrake = null;
        _cache.Clear();
        _cacheFor = null;
        _scoringTurn = -1;
        _finishedTurn = -1;
        _inZone = _frames = 0;
        _result = null;
        _resultUntil = float.NegativeInfinity;
        _earlyTurn = -1;
    }

    /// <summary>
    /// The braking zone of a corner: the driver's best pass when it kept its trace; when the best is from an earlier session
    /// (no trace kept), the quickest of this session's passes that braked; without a best of the driver's own, the reference
    /// pass. Null for a corner the best pass takes without braking: Jack asks for no brake there, so the meter does not either
    /// (Barcelona turn 14, 22 November: the best pass only lifted; a slower one brushed the brake and the meter asked for 15%).
    /// </summary>
    public BrakeTrace? TraceFor(TrackTurn turn, TrackCornerMap map, CornerCoach coach)
    {
        var best = coach.BestRun(turn.Number);
        if (best is { Braked: false }) return null;
        var own = best is { Window: not null } ? best
            : best != null ? coach.SessionRuns(turn.Number).Where(r => r is { Valid: true, Braked: true, Window: not null })
                .OrderBy(r => r.TechTime).FirstOrDefault()
            : null;
        var run = own ?? (best == null && coach.RivalRun(turn.Number) is { Braked: true, Window: not null } rival ? rival : null);
        if (run == null) return null;
        var source = own != null ? BrakeTraceSource.Own : BrakeTraceSource.Reference;
        if (_cache.TryGetValue(turn.Number, out var hit) && ReferenceEquals(hit.Run, run) && hit.Band == run.Pressure)
            return hit.Trace;
        var trace = BrakeTrace.From(run, map, source);
        _cache[turn.Number] = (run, run.Pressure, trace);
        return trace;
    }

    /// <summary>
    /// Every telemetry frame: the meter for this place on the lap, or null when there is nothing to show (no final map, not
    /// near a braking zone that has a target). <paramref name="now"/> is any clock in seconds (for the result's time on screen).
    /// </summary>
    public BrakeMeterState? Update(CornerCoach coach, float lapDistance, float speed, float brake, float now)
    {
        if (coach.Map is not { Provisional: false } map || map.Turns.Count == 0 || map.TrackLength <= 0)
        {
            _scoringTurn = -1;
            NextBrake = null;
            return null;
        }
        if (!ReferenceEquals(map, _cacheFor))
        {
            _cache.Clear();
            _cacheFor = map;
            _scoringTurn = -1;
        }
        float d = map.Normalize(lapDistance);
        var traces = map.Turns.Select(t => TraceFor(t, map, coach)).Where(t => t != null).Select(t => t!).ToList();
        return Follow(traces, map, d, speed, brake, now);
    }

    /// <summary>The meter for these braking zones (the part of <see cref="Update"/> after the traces, for the tests).</summary>
    public BrakeMeterState? Follow(IReadOnlyList<BrakeTrace> traces, TrackCornerMap map, float d, float speed, float brake, float now)
    {
        brake = Math.Clamp(brake, 0f, 1f);
        speed = Math.Max(0f, speed);

        // The next brake point ahead, for the count-down beeps (BrakeBeeper); a zone just entered is behind, not ahead
        float look = Math.Max(MinLead, speed * CountLookSeconds);
        NextBrake = null;
        foreach (var t in traces)
        {
            float to = map.Forward(d, t.Start);
            if (to > 0f && to <= look && (NextBrake is not { } nb || to < nb.Gap)) NextBrake = (t.Turn, to);
        }

        // In a braking zone: the one whose brake point is nearest behind
        BrakeTrace? inZone = null;
        float x = 0;
        foreach (var t in traces)
        {
            float from = map.Forward(t.Start, d);
            if (t.Turn == _finishedTurn)
            {
                if (from > t.Length + Tail + FinishedClear) _finishedTurn = -1;
                else continue;
            }
            if (from <= t.Length + Tail && (inZone == null || from < x)) { inZone = t; x = from; }
        }

        if (inZone != null)
        {
            if (_scoringTurn != inZone.Turn) StartScoring(inZone, brake);
            float target = inZone.TargetAt(Math.Min(x, inZone.Length));
            float low = Math.Max(0f, target - inZone.Tolerance), high = Math.Min(1f, target + inZone.Tolerance);
            if (brake >= low && brake <= high) _inZone++;
            _frames++;
            if (brake >= BrakeOn && !_braked)
            {
                _braked = true;
                if (x > 0f) _lateMetres = x;
            }
            if (x <= inZone.Length * PeakPart)
            {
                _peakFrames++;
                if (brake < low) _peakUnder++; else if (brake > high) _peakOver++;
            }
            else if (x <= inZone.Length)
            {
                _bleedFrames++;
                if (brake < low) _bleedUnder++; else if (brake > high) _bleedOver++;
            }
            float next = inZone.TargetAt(Math.Min(x + speed * PreviewSeconds, inZone.Length));
            return new BrakeMeterState(BrakeMeterPhase.Braking, inZone.Turn, inZone.Source, brake, target, low, high, next,
                inZone.Length > 0 ? Math.Clamp(x / inZone.Length, 0f, 1f) : 1f, (float)_inZone / _frames);
        }

        // Just past a zone: its result, for a moment (unless the next brake point is already close)
        if (_scoringTurn >= 0) FinishScoring(now);

        // The brake point is coming
        float lead = Math.Clamp(speed * LeadSeconds, MinLead, MaxLead);
        BrakeTrace? ahead = null;
        float gap = float.MaxValue;
        foreach (var t in traces)
        {
            float to = map.Forward(d, t.Start);
            if (to <= lead && to < gap) { ahead = t; gap = to; }
        }
        // On the brakes before this brake point: how early, from the first press (it only counts if he stays on to the zone)
        if (ahead != null && brake >= BrakeOn && _earlyTurn != ahead.Turn) { _earlyTurn = ahead.Turn; _earlyGap = gap; }
        else if (ahead != null && brake < BrakeOn && _earlyTurn == ahead.Turn) _earlyTurn = -1;
        if (_result != null && now >= _resultUntil - ResultSeconds && now < _resultUntil && !(ahead != null && gap <= MinLead))
            return _result with { Pressure = brake };
        if (_result != null && (now >= _resultUntil || now < _resultUntil - ResultSeconds)) _result = null;
        if (ahead == null) return null;
        float peakLow = Math.Max(0f, ahead.Peak - ahead.Tolerance), peakHigh = Math.Min(1f, ahead.Peak + ahead.Tolerance);
        return new BrakeMeterState(BrakeMeterPhase.Approach, ahead.Turn, ahead.Source, brake, ahead.Peak, peakLow, peakHigh,
            ahead.Peak, Math.Clamp(1f - gap / lead, 0f, 1f), float.NaN);
    }

    private void StartScoring(BrakeTrace trace, float brake)
    {
        _scoringTurn = trace.Turn;
        _scoringSource = trace.Source;
        _scoringPeak = trace.Peak;
        _inZone = _frames = 0;
        _result = null;
        _braked = brake >= BrakeOn;
        _earlyMetres = _braked && _earlyTurn == trace.Turn ? _earlyGap : null;
        _lateMetres = null;
        _earlyTurn = -1;
        _peakFrames = _peakUnder = _peakOver = _bleedFrames = _bleedUnder = _bleedOver = 0;
    }

    private static float Share(int part, int of) => of > 0 ? (float)part / of : 0f;

    private void FinishScoring(float now)
    {
        if (_frames >= MinScoredFrames)
        {
            _result = new BrakeMeterState(BrakeMeterPhase.Result, _scoringTurn, _scoringSource, 0f, 0f, 0f, 0f, 0f, 1f,
                (float)_inZone / _frames);
            _resultUntil = now + ResultSeconds;
            // A zone he never braked in (a lift was enough, a spin, a jump back in the lap) says nothing about his braking
            if (_braked)
                ZoneFinished?.Invoke(new BrakeZoneResult(_scoringTurn, _scoringSource, (float)_inZone / _frames, _earlyMetres,
                    _lateMetres, Share(_peakUnder, _peakFrames), Share(_peakOver, _peakFrames),
                    Share(_bleedUnder, _bleedFrames), Share(_bleedOver, _bleedFrames), _scoringPeak));
        }
        _finishedTurn = _scoringTurn;
        _scoringTurn = -1;
        _inZone = _frames = 0;
    }
}
