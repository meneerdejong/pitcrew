namespace PitCrewSharp.Core.Coaching;

/// <summary>What a remark about a corner is about. Jack does not stay on one of them (<see cref="CornerCoach.JudgeCorner"/>).</summary>
public enum CornerSubject { Brake, Shift, Line, Apex, Exit, Corner }

/// <summary>One thing Jack could say about a pass of a corner, and how much it is worth saying (1 = just worth it).</summary>
public sealed record CornerRemark(string Key, CornerSubject Subject, bool Praise, float Score, params object[] Args);

/// <summary>
/// Jack on every corner, not only the one he works on (16 December 2026). The owner, after a race with Fred off: "I noticed
/// how little variation Jack has. I did not hear him compliment me on a fast corner exit or advise about the tempo of down
/// shifting. I would also like more information about the line I took. Maybe Jack has to focus on all the corners but he has
/// to decide which corner needs what advice, information or congratulations." In that race nearly every corner line was
/// about the brake pedal: the brake trainer's zones were the only thing he looked at outside his one corner.
///
/// Every corner is measured just after its exit (not at the next braking point, as for the bests: the word has to come while
/// the corner is fresh) and held against the driver's best pass: the braking (with the brake trainer's verdict when that is
/// on), the shifts down, the line at the turn-in, the apex and the exit, the speed through it and out of it. Of everything
/// that stands out one thing is said: what weighs most, less when it is the subject he was just on, with praise after two
/// corrections and what got better since he asked for it before anything else. Nothing stands out: nothing is said, or, on a
/// long straight, what kind of corner is coming (a heavy stop, or a fast corner that wants calm hands).
///
/// How often is the player's slider (LeaveOut); the corner Jack works on keeps its own feedback (FocusFeedback).
/// </summary>
public sealed partial class CornerCoach
{
    public const string CornerTalkTopic = "tech-corner";
    /// <summary>Measured this far after the corner's end (metres).</summary>
    private const float CornerTalkAfter = 60f;
    /// <summary>Seconds between two remarks: praise is short and may come sooner.</summary>
    public const float CornerTalkGap = 12f, CornerPraiseGap = 8f;
    /// <summary>How long a remark may wait for a straight (s): later it is about a corner long gone.</summary>
    public const float CornerTalkLife = 15f;
    /// <summary>Laps before the same remark about the same corner comes again.</summary>
    public const int CornerTalkRepeatLaps = 3;
    /// <summary>A subject just spoken about weighs less for this long (s).</summary>
    private const float SubjectFresh = 60f;
    /// <summary>A remark under this is not worth the words.</summary>
    private const float WorthSaying = 0.75f;

    private int _talkTurn = -1, _talkLap;
    private float _cornerTalkAt = float.NegativeInfinity;
    private readonly List<(CornerSubject Subject, bool Praise, float At)> _cornerSaid = new();
    private readonly Dictionary<(int Turn, string Key), int> _cornerSaidLap = new();
    /// <summary>What Jack last asked for per corner, to notice when it gets done.</summary>
    private readonly Dictionary<int, (string Key, int Lap)> _cornerAsked = new();
    private readonly HashSet<int> _aheadSaid = new();

    private void ResetCornerTalk()
    {
        _talkTurn = -1;
        _cornerTalkAt = float.NegativeInfinity;
        _cornerSaid.Clear();
        _cornerSaidLap.Clear();
        _cornerAsked.Clear();
        _aheadSaid.Clear();
    }

    /// <summary>Every sample: the corners whose exit has just gone by.</summary>
    private void TalkCorners()
    {
        if (!Teaching || _map is not { Provisional: false } map || map.Turns.Count == 0) { _talkTurn = -1; return; }
        float u = _trace!.LatestU;
        if (_talkTurn < 0 || _talkTurn >= map.Turns.Count) (_talkTurn, _talkLap) = NextTurnFrom(u);
        for (int guard = 0; guard < 4; guard++)
        {
            var turn = map.Turns[_talkTurn];
            var p = CornerMeasure.Place(map, turn, _talkLap);
            p = p with { SegEnd = Math.Min(p.SegEnd, p.End + CornerTalkAfter) };
            float until = Math.Max(p.SegEnd, p.End + 40f) + 4f;
            if (u < until) return;
            if (u - until < 100f && _trace.TryGetWindow(p.ApproachStart, until - 4f, out var w))
                TalkCorner(CornerMeasure.Measure(w, map, turn, p, _talkLap, "talk"), turn);
            if (++_talkTurn >= map.Turns.Count) { _talkTurn = 0; _talkLap++; }
        }
    }

    private void TalkCorner(CornerRun run, TrackTurn turn)
    {
        var map = _map!;
        BrakeZoneResult? zone = _brakeZones.Remove(turn.Number, out var z) && z.Lap == run.Lap ? z.Zone : null;
        if (_sessionOver || IsFocusPart(turn.Number) || HoldNewWork?.Invoke() == true) return;
        if (!run.Valid || run.Lap == 0 || run.Lap == _outLap) return;
        if (_best.GetValueOrDefault(turn.Number) is not { } best) return;
        float lost = run.CornerTime - best.CornerTime;
        // An incident, the corner after one, or a car that was in the way: no pass to say anything about
        if (lost > Options.IncidentLoss || (run.InTraffic && lost > Math.Max(TrafficTolerance, best.CornerTime * 0.02f))
            || AfterTroubleBefore(run)) return;

        var traced = best.Window != null ? best
            : SessionRuns(turn.Number).Where(r => r is { Valid: true, Window: not null } && r.Lap != run.Lap).MinBy(r => r.TechTime);
        string? asked = _cornerAsked.TryGetValue(turn.Number, out var a) && run.Lap - a.Lap <= 4 ? a.Key : null;
        var remarks = JudgeCorner(run, best, traced, turn, map, zone, asked, _brakeLast.GetValueOrDefault(turn.Number));
        if (zone != null) _brakeLast[turn.Number] = zone.Verdict;

        var chosen = remarks
            .Where(r => !(_cornerSaidLap.TryGetValue((turn.Number, r.Key), out int lap) && run.Lap - lap < CornerTalkRepeatLaps))
            .Select(r => (Remark: r, Weight: r.Score * Freshness(r)))
            .Where(x => x.Weight >= WorthSaying && _clock - _cornerTalkAt >= (x.Remark.Praise ? CornerPraiseGap : CornerTalkGap))
            .OrderByDescending(x => x.Weight)
            .Select(x => x.Remark)
            .FirstOrDefault();
        if (chosen == null) { TalkAhead(turn); return; }

        var msg = new CoachMessage { Priority = 4, Topic = CornerTalkTopic, MaxDelay = CornerTalkLife, About = new TurnRef(turn, map, Short: true) };
        Enqueue(msg.Add(chosen.Key, chosen.Args));
        _cornerTalkAt = _clock;
        _cornerSaid.Add((chosen.Subject, chosen.Praise, _clock));
        if (_cornerSaid.Count > 10) _cornerSaid.RemoveAt(0);
        _cornerSaidLap[(turn.Number, chosen.Key)] = run.Lap;
        if (chosen.Praise) _cornerAsked.Remove(turn.Number); else _cornerAsked[turn.Number] = (chosen.Key, run.Lap);
        _out.Log($"corner T{turn.Number} lap {run.Lap}: {lost:+0.00;-0.00}s, {string.Join(", ", remarks.Select(r => $"{r.Key} {r.Score:F1}"))} -> {chosen.Key}");
    }

    /// <summary>
    /// How fresh a remark's subject is: the one Jack was just on counts for a third, the one before that for two thirds. And
    /// the balance: after a correction praise weighs more, after two of them more still, and the same the other way round
    /// after two compliments.
    /// </summary>
    private float Freshness(CornerRemark remark)
    {
        float weight = 1f;
        if (_cornerSaid.Count > 0 && _cornerSaid[^1] is var last && last.Subject == remark.Subject && _clock - last.At < SubjectFresh) weight = 0.35f;
        else if (_cornerSaid.Count > 1 && _cornerSaid[^2] is var before && before.Subject == remark.Subject && _clock - before.At < SubjectFresh) weight = 0.65f;
        if (_cornerSaid.Count >= 2 && _cornerSaid[^1].Praise == _cornerSaid[^2].Praise && _cornerSaid[^1].Praise != remark.Praise) weight *= 1.6f;
        else if (remark.Praise && _cornerSaid.Count > 0 && !_cornerSaid[^1].Praise) weight *= 1.25f;
        return weight;
    }

    /// <summary>
    /// Everything worth a word about a pass, against the best one (<paramref name="best"/>) and, for the line and the shifts,
    /// the best that kept its trace (<paramref name="traced"/>). The limits are set on recorded races (corner-coach-sim
    /// --passes): what a driver varies by himself from lap to lap is nothing to say.
    /// </summary>
    public static List<CornerRemark> JudgeCorner(CornerRun run, CornerRun best, CornerRun? traced, TrackTurn turn, TrackCornerMap map,
        BrakeZoneResult? zone = null, string? asked = null, BrakeZoneVerdict zoneBefore = BrakeZoneVerdict.None)
    {
        var list = new List<CornerRemark>();
        var at = new TurnRef(turn, map, Short: true);
        void Add(string key, CornerSubject subject, bool praise, float score, params object[] args) =>
            list.Add(new CornerRemark(key, subject, praise, score, new object[] { at }.Concat(args).ToArray()));

        float lost = run.CornerTime - best.CornerTime;
        float apex = (run.MinSpeed - best.MinSpeed) * 3.6f, exit = (run.ExitSpeed - best.ExitSpeed) * 3.6f;
        float straight = map.Forward(turn.End, map.Next(turn).Start);
        bool flat = !best.Braked && best.LiftPoint == null && best.ThrottleOn == null;

        if (lost <= -0.05f) Add("cc_ct_best", CornerSubject.Corner, true, 1.3f + Math.Min(1f, -lost * 4f), new Seconds(-lost));
        if (flat)
        {
            // Nothing to brake for: the only thing to say is a lift that the best pass did without
            if (run.Braked || run.MinThrottle < 0.8f) { if (lost >= 0.03f) Add("cc_ct_lifted", CornerSubject.Apex, false, 1.4f); }
            return list;
        }

        // ── The way out: what is won or lost here is kept all the way down the straight ──
        if (straight >= 150f)
        {
            float worth = straight >= 400f ? 1.25f : 1f;
            if (exit >= 1.5f && !run.ThrottleLifted) Add("cc_ct_exit_best", CornerSubject.Exit, true, worth * (1.1f + exit / 5f), new Kph(exit));
            else if (exit <= -3f)
            {
                float late = run.ThrottleOn is float rt && best.ThrottleOn is float bt ? map.Delta(bt, rt) : 0f;
                float score = worth * (0.9f + Math.Min(1.2f, -exit / 6f));
                if (run.ThrottleLifted && !best.ThrottleLifted) Add("cc_ct_exit_lifted", CornerSubject.Exit, false, score);
                else if (late is >= 10f and <= 60f) Add("cc_ct_exit_late", CornerSubject.Exit, false, score, new Meters(late));
                else Add("cc_ct_exit_slow", CornerSubject.Exit, false, score * 0.75f, new Kph(-exit));
            }
            else if (exit >= -1f && lost <= 0.1f && straight >= 300f && !run.ThrottleLifted) Add("cc_ct_exit_good", CornerSubject.Exit, true, 1.1f);
        }

        // ── The speed through it ──
        if (apex >= 2.5f && exit >= -1f && lost <= 0f) Add("cc_ct_apex_good", CornerSubject.Apex, true, 1f + apex / 10f, new Kph(apex));
        else if (apex <= -4f && lost >= 0.08f) Add("cc_ct_apex_slow", CornerSubject.Apex, false, 0.7f + Math.Min(1f, -apex / 10f), new Kph(-apex));

        // ── The line, where the game gives the car's place on the track ──
        if (traced != null && !ReferenceEquals(traced, run))
        {
            float? way = CornerDiagnosis.LineOffset(run, traced, traced.TurnIn ?? turn.Start, turn, map);
            float? mid = CornerDiagnosis.LineOffset(run, traced, traced.ApexPoint, turn, map);
            float? outs = CornerDiagnosis.LineOffset(run, traced, turn.End, turn, map);
            float cost = Math.Clamp(lost * 3f, 0f, 1f);
            if (lost >= 0.08f && way is <= -1.5f) Add("cc_ct_line_in", CornerSubject.Line, false, 0.7f + -way.Value / 5f + cost, new Meters(-way.Value));
            if (lost >= 0.08f && mid is >= 1.2f) Add("cc_ct_line_apex", CornerSubject.Line, false, 0.8f + mid.Value / 4f + cost, new Meters(mid.Value));
            if (straight >= 100f && exit <= -1.5f && outs is <= -1.5f) Add("cc_ct_line_out", CornerSubject.Line, false, 0.7f + -outs.Value / 5f + cost, new Meters(-outs.Value));
            // The moment the wheel goes over is a rough measure in a long corner (Pouhon: 40 m either way on the same line), so
            // the place of the car has to say the same: nearer the inside there when early, further out when late
            if (lost >= 0.08f && run.TurnIn is float ti && traced.TurnIn is float bti && map.Delta(bti, ti) is var d
                && MathF.Abs(d) is >= 8f and <= 25f && MathF.Abs(d) >= 0.12f * (best.MinSpeed + best.EntrySpeed) / 2f
                && (d < 0 ? mid is <= -0.6f || way is <= -0.6f : mid is >= 0.6f || way is >= 0.6f))
                Add(d < 0 ? "cc_ct_turnin_early" : "cc_ct_turnin_late", CornerSubject.Line, false, 0.8f + MathF.Abs(d) / 40f + cost, new Meters(MathF.Abs(d)));
            if (lost <= 0.05f && way is > -0.8f and < 0.8f && mid is > -0.8f and < 0.8f && outs is > -0.8f and < 0.8f && best.Braked)
                Add("cc_ct_line_good", CornerSubject.Line, true, asked is "cc_ct_line_in" or "cc_ct_line_apex" or "cc_ct_line_out" ? 2f : 1f);
            else if (asked == "cc_ct_line_in" && way is > -0.8f || asked == "cc_ct_line_apex" && mid is < 0.7f || asked == "cc_ct_line_out" && outs is > -0.8f)
                Add("cc_ct_line_better", CornerSubject.Line, true, 1.8f);
        }

        // ── The shifts down: quick behind each other in a heavy stop, calm in a fast corner, done before the car turns ──
        float drop = (best.EntrySpeed - best.MinSpeed) * 3.6f;
        if (run.Downshifts is { } shifts && traced?.Downshifts is { } bestShifts)
        {
            bool heavy = HeavyStop(best);
            float slower = shifts.PerGear - bestShifts.PerGear;
            if (heavy && slower >= 0.15f && shifts.Span - bestShifts.Span >= 0.3f && lost >= 0.05f)
                Add("cc_ct_shift_slow", CornerSubject.Shift, false, 1.1f + Math.Min(0.8f, slower * 2f));
            else if (heavy && shifts.PerGear <= bestShifts.PerGear + 0.03f && lost <= 0.1f)
                Add("cc_ct_shift_good", CornerSubject.Shift, true, asked == "cc_ct_shift_slow" ? 2f : 1f);
            if (lost >= 0.05f && shifts.PastTurnIn > 0f && bestShifts.PastTurnIn <= -0.3f)
                Add("cc_ct_shift_late", CornerSubject.Shift, false, 1.3f + Math.Min(0.5f, shifts.PastTurnIn));
            else if (asked == "cc_ct_shift_late" && shifts.PastTurnIn < -0.1f) Add("cc_ct_shift_good", CornerSubject.Shift, true, 2f);
            if (lost >= 0.07f && drop <= 90f && best.MinSpeedKph >= 110f && bestShifts.Delay - shifts.Delay >= 0.6f)
                Add("cc_ct_shift_rushed", CornerSubject.Shift, false, 1.3f);
        }

        // ── The braking: the brake trainer's verdict when it is on, else the brake point ──
        if (zone != null)
        {
            var percent = new Percent(MathF.Round(zone.Peak * 20f) * 5f);
            switch (zone.Verdict)
            {
                case BrakeZoneVerdict.Good when zoneBefore is not (BrakeZoneVerdict.None or BrakeZoneVerdict.Good):
                    Add("cc_bt_better", CornerSubject.Brake, true, 1.6f, new Percent(MathF.Round(zone.Score * 100f))); break;
                case BrakeZoneVerdict.Good: Add("cc_bt_good", CornerSubject.Brake, true, 0.95f, new Percent(MathF.Round(zone.Score * 100f))); break;
                case BrakeZoneVerdict.Early: Add("cc_bt_early", CornerSubject.Brake, false, 1.2f + (zone.EarlyMetres ?? 0f) / 60f, new Meters(zone.EarlyMetres ?? 0f)); break;
                case BrakeZoneVerdict.Late: Add("cc_bt_late", CornerSubject.Brake, false, 1.2f + (zone.LateMetres ?? 0f) / 60f, new Meters(zone.LateMetres ?? 0f)); break;
                case BrakeZoneVerdict.Soft: Add("cc_bt_soft", CornerSubject.Brake, false, 1.2f, percent); break;
                case BrakeZoneVerdict.Hard: Add("cc_bt_hard", CornerSubject.Brake, false, 1.1f, percent); break;
                case BrakeZoneVerdict.ReleaseEarly: Add("cc_bt_release_early", CornerSubject.Brake, false, 1.2f); break;
                case BrakeZoneVerdict.ReleaseLate: Add("cc_bt_release_late", CornerSubject.Brake, false, 1.2f); break;
            }
        }
        else if (best.BrakePoint is float bb && run.BrakePoint is float rb && map.Delta(bb, rb) is var off && MathF.Abs(off) <= 60f
                 && MathF.Abs(off) >= Math.Max(12f, 0.2f * best.EntrySpeed) && lost >= 0.08f)
        {
            // Later is only wrong when the corner paid for it, earlier when time went on the way in
            if (off < 0) Add("cc_bt_early", CornerSubject.Brake, false, 1f + -off / 60f, new Meters(-off));
            else if (apex < -3f || exit < -3f) Add("cc_bt_late", CornerSubject.Brake, false, 1f + off / 60f, new Meters(off));
        }
        // Slow in the middle is mostly the result of something: when that something is known, it is the thing to say
        int slow = list.FindIndex(r => r.Key == "cc_ct_apex_slow");
        if (slow >= 0 && list.Any(r => !r.Praise && r.Subject is (CornerSubject.Brake or CornerSubject.Line or CornerSubject.Shift)))
            list[slow] = list[slow] with { Score = list[slow].Score * 0.6f };
        return list;
    }

    /// <summary>A lot of speed off and three gears or more: braking and shifting are hard work, quickly behind each other.</summary>
    public static bool HeavyStop(CornerRun best) =>
        best.Braked && (best.EntrySpeed - best.MinSpeed) * 3.6f >= 90f && best.Downshifts is not { Count: < 2 };

    /// <summary>A little speed off and quick through it: calm hands and feet.</summary>
    public static bool FastCorner(CornerRun best) =>
        best.Braked && (best.EntrySpeed - best.MinSpeed) * 3.6f is >= 15f and <= 75f && best.MinSpeedKph >= 120f;

    /// <summary>
    /// Nothing to say about the corner behind, and a straight long enough to listen: what kind of corner is coming and what it
    /// asks of the feet and the hand on the gears. Once per corner in a session.
    /// </summary>
    private void TalkAhead(TrackTurn turn)
    {
        var map = _map!;
        var next = map.Next(turn);
        if (_clock - _cornerTalkAt < CornerTalkGap || IsFocusPart(next.Number) || _aheadSaid.Contains(next.Number)) return;
        if (_best.GetValueOrDefault(next.Number) is not { } best) return;
        string? key = HeavyStop(best) ? "cc_ct_ahead_heavy" : FastCorner(best) ? "cc_ct_ahead_fast" : null;
        if (key == null) return;
        float metres = map.Forward(map.Normalize(_trace!.LatestU), WorkStart(next));
        float seconds = metres / Math.Max(20f, (best.EntrySpeed + _lastSpeed) / 2f);
        var msg = new CoachMessage { Priority = 3, Topic = CornerTalkTopic, MaxDelay = 3f }
            .Add(key, new TurnRef(next, map, Short: true), new Kph(MathF.Round(best.MinSpeedKph / 5f) * 5f));
        if (seconds < _out.Estimate(msg) + 1f || metres > _trackLength / 2f) return;
        _aheadSaid.Add(next.Number);
        _cornerTalkAt = _clock;
        Enqueue(msg);
        _out.Log($"corner T{next.Number} ahead: {key}");
    }

    private float _lastSpeed;
}
