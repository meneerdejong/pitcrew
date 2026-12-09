namespace PitCrewSharp.Core.Coaching;

/// <summary>What came of a corner the driver asked for.</summary>
public enum CornerRequestResult
{
    /// <summary>Jack starts on it (or on the next one): the intro is queued.</summary>
    Started,
    /// <summary>That corner has no clean pass yet to measure against: Jack starts on it once it has one.</summary>
    Waiting,
    /// <summary>It is the corner Jack works on already.</summary>
    Already,
    /// <summary>"Another corner", but nothing else is worth the work: Jack says so and asks for a number.</summary>
    NothingElse,
    /// <summary>A race (or no session): corner work is for practice.</summary>
    NotTeaching,
    /// <summary>The track's corners are not known yet.</summary>
    NoMap,
    /// <summary>Jack has asked for calm laps first.</summary>
    Calm,
    /// <summary>Too little of the session left for a new corner.</summary>
    Late,
}

/// <summary>
/// The driver talking to Jack about his corner work (TalkBack, the owner 23 October 2026: "I want to be able to tell Jack that I
/// want to practice a different corner. Or that there was traffic blocking me"):
///
///  - another corner: the one he works on rests for longer than after a fix (<see cref="SkippedCooldownLaps"/>), and the next
///    one is chosen as always; a corner named by the driver is taken whatever it loses, as soon as it has a clean pass;
///  - traffic: the corners of the last <see cref="TrafficBackSeconds"/> do not count, also the ones measured a moment after the
///    button (the coach measures a corner a little past its exit). A pass of the focus corner Jack already judged is taken back,
///    and its feedback, if still waiting, is dropped.
/// </summary>
public sealed partial class CornerCoach
{
    /// <summary>A corner the driver asked for that has no clean pass yet: chosen as soon as it has one.</summary>
    private int? _wantedTurn;
    private int _wantedSinceLap;
    /// <summary>How long nothing else starts while the corner asked for has no clean pass (laps).</summary>
    private const int WantedWaitLaps = 3;
    /// <summary>A corner the driver asked to leave rests this long (laps), longer than after a fix.</summary>
    private const int SkippedCooldownLaps = 20;

    /// <summary>The stretches of track (unrolled distance) where the driver said a car was in the way.</summary>
    private readonly List<(float From, float To)> _trafficSaid = new();
    /// <summary>How far back a traffic report reaches (s): the button goes down a few seconds after the car got in the way.</summary>
    public const float TrafficBackSeconds = 15f;

    private void ResetTalk()
    {
        _wantedTurn = null;
        _trafficSaid.Clear();
    }

    /// <summary>
    /// Another corner (<paramref name="wanted"/> null) or this one. Started, Waiting and NothingElse queue Jack's own words; for
    /// the others the caller answers.
    /// </summary>
    public CornerRequestResult RequestCorner(TrackTurn? wanted)
    {
        if (_mode != CoachMode.Technique || _trace == null) return CornerRequestResult.NotTeaching;
        if (_map is not { Provisional: false } map) return CornerRequestResult.NoMap;
        if (!TimeForNewWork) return HoldNewWork?.Invoke() == true ? CornerRequestResult.Calm : CornerRequestResult.Late;
        int lap = _trace.LapIndex;
        var old = _focus;

        if (wanted != null)
        {
            wanted = FirstPart(wanted);
            if (old != null && old.Turn.Number == wanted.Number) return CornerRequestResult.Already;
            if (old != null) Rest(old);
            foreach (var part in PartsOf(wanted)) _cooldownUntil.Remove(part.Number);
            DropTechLines();
            _out.Log($"talk: T{wanted.Number} asked for{(old != null ? $", T{old.Turn.Number} rests" : "")}");
            if (!_best.ContainsKey(wanted.Number))
            {
                _wantedTurn = wanted.Number;
                _wantedSinceLap = lap;
                Enqueue(new CoachMessage { Priority = 7, Topic = "tech-focus" }.Add("cc_talk_waiting", new TurnRef(wanted, map)));
                return CornerRequestResult.Waiting;
            }
            _wantedTurn = null;
            // Asked for: said before the lines that wait, not after them
            ChooseFocus(announce: true, leadIn: new CoachMessage { Priority = 7, Topic = "tech-focus" }, wanted: wanted);
            return CornerRequestResult.Started;
        }

        _wantedTurn = null;
        var lead = new CoachMessage { Priority = 7, Topic = "tech-focus" };
        if (old != null)
        {
            Rest(old);
            foreach (var part in old.Parts) _cooldownUntil[part.Number] = lap + SkippedCooldownLaps;
            if (PreferredTurn == old.Turn.Number) _preferredUsed = true;
            lead.Add("cc_talk_other", new TurnRef(old.Turn, map, Short: true));
        }
        DropTechLines();
        _out.Log($"talk: another corner{(old != null ? $", T{old.Turn.Number} rests {SkippedCooldownLaps} laps" : "")}");
        ChooseFocus(announce: true, leadIn: lead);
        if (_focus != null) return CornerRequestResult.Started;
        lead.Add("cc_talk_none");
        if (!_pending.Contains(lead)) Enqueue(lead);
        return CornerRequestResult.NothingElse;
    }

    /// <summary>The lines about the corner work that still wait, and the count-down: about the corner that was.</summary>
    private void DropTechLines()
    {
        _pending.RemoveAll(m => m.Topic.StartsWith("tech-"));
        _plan = null;
        SetCueWindow(false);
    }

    /// <summary>
    /// The driver says traffic got in the way: the corners of the last seconds do not count. Returns how many passes it took
    /// out, and the corner Jack works on when its pass was one of them.
    /// </summary>
    public (int Passes, TrackTurn? Focus) NoteTraffic()
    {
        if (_trace == null || float.IsNaN(_trace.LatestU) || _trackLength <= 0) return (0, null);
        float to = _trace.LatestU, from = UAgo(TrafficBackSeconds);
        _trafficSaid.Add((from, to));
        _trafficSaid.RemoveAll(w => w.To < to - 3 * _trackLength);
        // The laps it was in say nothing about consistency
        for (int lap = (int)MathF.Floor(from / _trackLength); lap <= (int)MathF.Floor(to / _trackLength); lap++) MarkSpoiled(lap);
        if (_map == null) return (0, null);

        int passes = 0;
        TrackTurn? focusTurn = null;
        foreach (var (_, perTurn) in _lapRuns.Where(kv => kv.Key >= _trace.LapIndex - 1).ToList())
            foreach (var run in perTurn.Values.ToList())
            {
                if (run.InvalidReason == "traffic_said" || !InTrafficSaid(run)) continue;
                passes++;
                if (run.Valid) Uncount(run);
                run.Valid = false;
                run.InvalidReason = "traffic_said";
                if (IsFocusPart(run.TurnNumber))
                {
                    focusTurn = _focus!.Turn;
                    UnjudgeFocus(run.Lap);
                }
            }
        // The focus corner in the stretch but not measured yet (that comes a little past its exit): named all the same
        if (focusTurn == null && _focus is { } f)
            for (int lap = _trace.LapIndex - 1; lap <= _trace.LapIndex && focusTurn == null; lap++)
                if (f.Parts.Any(p => CornerMeasure.Place(_map, p, lap) is var place && place.Start <= to && place.End >= from))
                    focusTurn = f.Turn;
        if (focusTurn != null) _pending.RemoveAll(m => m.Topic == "tech-feedback");
        _out.Log($"talk: traffic from {from:F0} to {to:F0} m, {passes} passes out{(focusTurn != null ? $", focus T{focusTurn.Number}" : "")}");
        return (passes, focusTurn);
    }

    /// <summary>How far back "traffic did not hinder me" reaches (s): Jack's "that one doesn't count" comes a little after the corner.</summary>
    public const float NoTrafficBackSeconds = 30f;

    /// <summary>
    /// The driver says traffic did not get in the way ("Traffic in Turn 11, so that one doesn't count" - "Traffic did not
    /// hinder me", LMU Monza 23 October): the passes Jack himself threw away as traffic in the last
    /// <see cref="NoTrafficBackSeconds"/> count after all, and a pass of the corner he works on gets its feedback. Returns how
    /// many and the focus corner when it was one of them; (0, null) when there was none, then nothing is said.
    /// </summary>
    public (int Passes, TrackTurn? Focus) NoteNoTraffic()
    {
        if (_trace == null || _map == null || float.IsNaN(_trace.LatestU)) return (0, null);
        float to = _trace.LatestU, from = UAgo(NoTrafficBackSeconds);
        int passes = 0;
        TrackTurn? focusTurn = null;
        int focusLap = int.MinValue;
        foreach (var (lap, perTurn) in _lapRuns.Where(kv => kv.Key >= _trace.LapIndex - 1).OrderBy(kv => kv.Key).ToList())
            foreach (var run in perTurn.Values.ToList())
            {
                if (run.InvalidReason != "traffic" || _map.TurnByNumber(run.TurnNumber) is not { } turn) continue;
                var place = CornerMeasure.Place(_map, turn, run.Lap);
                if (place.End < from || place.Start > to) continue;
                passes++;
                run.Valid = true;
                run.InvalidReason = null;
                if (!_sessionRuns.TryGetValue(run.TurnNumber, out var list)) _sessionRuns[run.TurnNumber] = list = new List<CornerRun>();
                if (!list.Contains(run)) list.Add(run);
                if (!run.Towed)
                {
                    AddCandidate(run);
                    if (!_conditionRuns.TryGetValue(_wet, out var kept)) _conditionRuns[_wet] = kept = new List<CornerRun>();
                    kept.Add(run);
                }
                if (_focus != null && run.TurnNumber == _focus.Parts[^1].Number) { focusTurn = _focus.Turn; focusLap = lap; }
            }
        _out.Log($"talk: no traffic from {from:F0} to {to:F0} m, {passes} passes counted again{(focusTurn != null ? $", focus T{focusTurn.Number}" : "")}");
        // The feedback the pass did not get, now
        if (focusTurn != null && _mode == CoachMode.Technique && HoldNewWork?.Invoke() != true) FocusFeedback(focusLap);
        return (passes, focusTurn);
    }

    /// <summary>The run's corner lies in a stretch where the driver said a car was in the way.</summary>
    private bool InTrafficSaid(CornerRun run)
    {
        if (_trafficSaid.Count == 0 || _map?.TurnByNumber(run.TurnNumber) is not { } turn) return false;
        var place = CornerMeasure.Place(_map, turn, run.Lap);
        return _trafficSaid.Any(w => place.Start <= w.To && place.End >= w.From);
    }

    /// <summary>A pass that was counted no longer is: out of the session's runs and the bests.</summary>
    private void Uncount(CornerRun run)
    {
        if (_sessionRuns.TryGetValue(run.TurnNumber, out var list)) list.Remove(run);
        if (_candidates.TryGetValue(run.TurnNumber, out var candidates) && candidates.Remove(run))
        {
            if (candidates.Count == 0) { _candidates.Remove(run.TurnNumber); _best.Remove(run.TurnNumber); }
            else _best[run.TurnNumber] = ConfirmedBest(candidates);
        }
        foreach (var kept in _conditionRuns.Values) kept.Remove(run);
    }

    /// <summary>The focus pass of this lap was judged: as if it never was.</summary>
    private void UnjudgeFocus(int lap)
    {
        if (_focus is not { } f || f.JudgedLap != lap) return;
        f.Attempts = Math.Max(0, f.Attempts - 1);
        f.Successes = f.SuccessesBefore;
        f.PreviousTime = f.PreviousTimeBefore;
        f.LastFeedbackKey = f.LastFeedbackKeyBefore;
        f.JudgedLap = int.MinValue;
    }

    /// <summary>Where the car was <paramref name="seconds"/> ago (unrolled distance), from the trace's own clock.</summary>
    private float UAgo(float seconds)
    {
        float now = _trace!.LatestU, time = _trace.LatestTime;
        foreach (float back in new[] { 4000f, 2000f, 800f })
        {
            // Up to the last point on the grid: the one at "now" itself is not recorded yet
            if (!_trace.TryGetWindow(Math.Max(0f, now - back), now - 2 * SessionTrace.Step, out var w)) continue;
            for (int k = 0; k < w.Count; k++)
                if (w.Time[k] >= time - seconds) return w.StartU + k * SessionTrace.Step;
            return w.StartU;
        }
        return now - 500f;
    }

    /// <summary>A question this soon after the feedback on a corner is about that corner (seconds).</summary>
    private const float JustJudgedSeconds = 30f;

    /// <summary>
    /// "What about the gear?" (TalkBackAsk.Gear): the corner of the feedback just given (the question follows it, and the
    /// focus may have moved on already), else the corner worked on, else the last corner driven; with the gear at the slowest
    /// point of the best pass there and of the last one (0 when the game gives no gear). Null without a best there.
    /// </summary>
    public (TrackTurn Turn, int BestGear, int LastGear)? GearNow()
    {
        var turn = _lastJudged is var (judged, at) && (_trace?.LatestTime ?? 0f) - at <= JustJudgedSeconds ? judged
                 : _focus?.Turn ?? (_lastRun is { } r ? _map?.Turns.FirstOrDefault(t => t.Number == r.TurnNumber) : null);
        if (turn == null || _best.GetValueOrDefault(turn.Number) is not { } best) return null;
        int last = SessionRuns(turn.Number).LastOrDefault()?.ApexGear ?? 0;
        return (turn, best.ApexGear, last);
    }

    // ── Questions about the driving (TalkBack.Chat, 23-24 October 2026). Jack's answers as messages; the engine says them. ──

    /// <summary>The corner a question is about when none was named: the one just judged, the one worked on, the last driven.</summary>
    private TrackTurn? TalkedAboutTurn() =>
        _lastJudged is var (judged, at) && (_trace?.LatestTime ?? 0f) - at <= JustJudgedSeconds ? judged
        : _focus?.Turn ?? (_lastRun is { } r ? _map?.TurnByNumber(r.TurnNumber) : null);

    /// <summary>The corner being worked on (for "how am I doing?"), null when there is none.</summary>
    public CoachMessage? FocusLine() => _focus is { } f && _map is { } map
        ? new CoachMessage { Priority = 3, Topic = "talkback" }.Add("talk_doing_focus", new TurnRef(f.Turn, map, Short: true))
        : null;

    /// <summary>"Where am I losing time?": the corner that costs the most against the best pass, and why.</summary>
    public CoachMessage WhereLosing()
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback" };
        var ranking = _map == null ? new List<(TrackTurn Turn, float Loss)>() : LossRanking();
        if (ranking.Count == 0) return m.Add("talk_losing_early");
        var (turn, loss) = ranking[0];
        if (loss < 0.05f) m.Add("talk_losing_none");
        else
        {
            m.Add("talk_losing", new TurnRef(turn, _map!, Short: true), new Seconds(loss));
            if (DiagnoseTurn(turn).FirstOrDefault() is { } why) m.Add(DiagnosisKey(why.Kind), DiagnosisArgs(why));
            int exitTurn = PartsOf(turn)[^1].Number;
            if (!Options.Brief && loss >= 0.12f && RecentStraightLoss(exitTurn) is float straightLoss
                && straightLoss >= 0.08f && straightLoss >= 0.5f * loss && straightLoss < loss - 0.02f)
                m.Add("cc_straight_cost", new Seconds(straightLoss));
        }
        // His own best corners as one lap: what his laps already show is possible (CornerCoach.Combined)
        if (OwnCombinedWorth() is { } own)
            m.Add("talk_losing_combined", new LapTimeValue(own.LapTime), new Seconds(own.Gain));
        // Past the driver's own best, one of two: where the fastest corners driven here are furthest ahead of his best
        // pass, else where the car itself can carry the most more (its measured limits on this track). Not with short
        // explanations: the answer is three sentences by then.
        if (Options.Brief) return m;
        if (FieldHasMost() is { } field)
            m.Add("talk_losing_field", new TurnRef(field.Turn, _map!, Short: true), new Seconds(field.Seconds));
        else if (CarHasMost() is { } car)
            m.Add("talk_losing_car", new TurnRef(car.Turn, _map!, Short: true), new Kph(car.CarKph), new Kph(car.OwnKph));
        return m;
    }

    /// <summary>"Where do I brake (for turn 5)?": the brake pressure of the best pass there, and the guide's brake reference or
    /// how far before the turn-in the best pass braked.</summary>
    public CoachMessage BrakePointFor(TrackTurn? asked)
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback" };
        var turn = asked ?? TalkedAboutTurn();
        if (turn == null || _map is not { } map) return m.Add("talk_brake_which");
        var at = new TurnRef(turn, map, Short: true);
        if (_best.GetValueOrDefault(turn.Number) is not { } best) return m.Add("talk_brake_unknown", at);
        var t = new CornerTargets { Turn = turn, Best = best };
        if (t.Flat) return m.Add("talk_brake_flat", at);
        if (t.BrakePoint is not float bp) return m.Add("talk_brake_lift", at);
        m.Add(t.BrakePercent < LightBrakePercent ? "talk_brake_dab" : "talk_brake", at, new Percent(t.BrakePercent));
        if (GuideTurn(turn.Number) is { } corner && TrackGuides.HasNote(TrackName, TrackVariation, corner, GuideField.Brake))
            m.Add("cc_guide_brake", new GuideNote(TrackName, TrackVariation, corner, GuideField.Brake));
        else if (best.TurnIn is float ti && map.Delta(bp, ti) is var before and >= 10f and <= 300f)
            m.Add("talk_brake_before", new Meters(MathF.Round(before / 5f) * 5f));
        return m;
    }

    /// <summary>"How was that lap?": the time against the best, and the corner where most of the difference went.</summary>
    public CoachMessage LapReview(float lapTime, float bestLap)
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback" };
        if (lapTime <= 0) return m.Add("talk_lap_none");
        if (bestLap <= 0 || lapTime <= bestLap + 0.005f) return m.Add("talk_lap_review_best", new LapTimeValue(lapTime));
        float off = lapTime - bestLap;
        // The last lap that was measured corner by corner
        int lap = _lapRuns.Keys.Where(k => _trace == null || k < _trace.LapIndex).DefaultIfEmpty(int.MinValue).Max();
        (TrackTurn Turn, float Loss)? worst = null;
        if (lap != int.MinValue && _map is { } map)
            foreach (var (number, run) in _lapRuns[lap])
                if (_best.GetValueOrDefault(number) is { } best && map.TurnByNumber(number) is { } turn
                    && run.TechTime - best.TechTime is var loss && (worst == null || loss > worst.Value.Loss))
                    worst = (turn, loss);
        if (worst is { } w && w.Loss >= 0.1f && w.Loss >= off * 0.3f)
            return m.Add("talk_lap_review", new LapTimeValue(lapTime), new Seconds(off), new TurnRef(w.Turn, _map!, Short: true));
        return m.Add("talk_lap_review_spread", new LapTimeValue(lapTime), new Seconds(off));
    }

    /// <summary>"What should I work on?": the corner being worked on and its point; with none, Jack starts on one (his intro
    /// says the rest, so the answer is null).</summary>
    public CoachMessage? WhatToWorkOn()
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback" };
        if (_focus is { } f && _map is { } map)
        {
            m.Add("talk_work_on", new TurnRef(f.Turn, map, Short: true));
            var findings = DiagnoseTurn(f.Turn);
            if ((findings.FirstOrDefault(x => x.Kind == f.MainKind) ?? findings.FirstOrDefault()) is { } why)
                m.Add(DiagnosisKey(why.Kind), DiagnosisArgs(why));
            return m;
        }
        var result = _map == null ? CornerRequestResult.NoMap : RequestCorner(null);
        return result == CornerRequestResult.Started ? null : m.Add("talk_work_none");
    }
}
