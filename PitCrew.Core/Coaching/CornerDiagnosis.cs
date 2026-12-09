namespace PitCrewSharp.Core.Coaching;

public enum FindingKind
{
    BrakeEarly,
    BrakeLate,
    BrakeTooSoft,
    BrakeTooHard,
    ReleaseTooEarly,     // van de rem voor het insturen: geen trail braking
    TurnInEarly,
    TurnInLate,
    ApexSlow,
    ApexFast,
    ThrottleLate,
    ThrottleEarly,       // gas en weer terug: te vroeg of te veel
    ThrottleTimid,       // wel op tijd aan het gas, maar lang niet vol
    LineEntryInside,
    LineApexWide,
    LineExitInside,
    LineExitWide,
    LiftInFlat,
    LiftTooMuch,
    Gear,
    ExitSlow,
    /// <summary>
    /// The brake point moves from lap to lap (Value: the spread in metres, Reference: what still counts as the same). Not
    /// a difference with the best pass but between passes: the first rung of the skill ladder (SkillLadder).
    /// </summary>
    BrakePointVaries,
    /// <summary>
    /// Braking starts with the wheel still turned from the corner before (Value: steering at the brake point in percent of
    /// lock, Reference: on the best pass). The track guides keep saying it (Oulton's Shell Oils, Portimão 3/8/11/13, Bathurst's
    /// Forrest's Elbow): get the car straight first, braking with lock on stops longer and unsettles the car.
    /// </summary>
    BrakeWhileTurning,
    /// <summary>
    /// Less cornering grip at the slowest point than on the best pass, and slower there (Value: percent less grip): the tyres had
    /// more to give, so the speed is in the driver's commitment, not in the line. From the car's accelerations (CornerRun.ApexLat).
    /// </summary>
    GripLeftApex,
    /// <summary>
    /// The total grip sags between the hardest braking and the slowest point (Value: percent less than on the best pass): the
    /// brake comes off before the car turns and it coasts. The measure that follows the corner time most closely (26 Oct 2026).
    /// </summary>
    GripUnusedEntry,
    /// <summary>Less grip used from the slowest point to the exit on the throttle (Value: percent less than on the best pass).</summary>
    GripUnusedExit,
    /// <summary>
    /// Slower at the slowest point with the tyres just as loaded as on the best pass: the arc is tighter (Value: metres less
    /// radius). Not the grip but the line: more track on the way in, so the corner opens up.
    /// </summary>
    LineTight,
}

/// <summary>
/// Eén ding dat in een bocht anders ging dan in je beste doorkomst.
/// Value en Reference zijn in de eenheid die bij de soort hoort: meters,
/// procent rem/gas, km/h of een versnelling. Score: hoe groot het verschil is
/// ten opzichte van wat nog normale spreiding is; boven 1 is het de moeite waard.
/// </summary>
public sealed record CornerFinding(FindingKind Kind, float Value, float Reference, float Score)
{
    /// <summary>What it costs in time by the corner formula (CornerTimeModel), null for a kind the formula does not cover.</summary>
    public float? Seconds { get; init; }
}

/// <summary>
/// The brake pressures (0..1) of a corner's quick passes: those within a few hundredths of the best (CornerCoach). Target is
/// their middle; a pressure inside the band, give or take a twentieth, is right. When the quick passes are 20 points or more
/// apart the pressure is not what decides the corner (Barcelona turn 13, 22 November: 30, 56, 59 and 55 percent within a
/// hundredth of each other) and Jack leaves it alone.
/// </summary>
public readonly record struct PressureBand(float Low, float High)
{
    public const float Slack = 0.05f;
    public float Target => (Low + High) / 2f;
    public bool Matters => High - Low < 0.20f;

    /// <summary>How far a pressure is outside the band (with its slack): negative below, positive above, 0 inside.</summary>
    public float Distance(float pressure) =>
        pressure < Low - Slack ? pressure - (Low - Slack) : pressure > High + Slack ? pressure - (High + Slack) : 0f;
}

/// <summary>
/// Wat de coach vraagt in een bocht: de doelen uit je beste doorkomst.
/// </summary>
public sealed class CornerTargets
{
    public required TrackTurn Turn { get; init; }
    public required CornerRun Best { get; init; }
    public float? BrakePoint => Best.BrakePoint;
    /// <summary>Rempedaal in procent, op 5 afgerond - zo zegt de coach het.</summary>
    public int BrakePercent => (int)(MathF.Round((Best.Pressure?.Target ?? Best.PeakBrake) * 20f) * 5f);
    public float? TurnIn => Best.TurnIn;
    public float? ThrottleOn => Best.ThrottleOn;
    public float? LiftPoint => Best.LiftPoint;
    /// <summary>Vol gas: niet remmen, niet van het gas.</summary>
    public bool Flat => !Best.Braked && Best.LiftPoint == null && Best.ThrottleOn == null;
    /// <summary>Vast aan de vorige bocht: geen eigen rempunt, wel insturen en gas.</summary>
    public bool Linked => !Best.Braked && Best.LiftPoint == null && Best.ThrottleOn != null;
}

/// <summary>
/// Vergelijkt doorkomsten van een bocht met je beste doorkomst en zegt wat er
/// anders ging, in volgorde van belang.
///
/// Drempels: wat binnen de drempel valt is gewone spreiding van ronde tot
/// ronde. Ze schalen met de snelheid, want 10 meter bij 250 km/h is een
/// zevende seconde, bij 80 km/h bijna een halve.
///
/// Volgorde bij gelijke grootte: eerst de ingang (remmen, insturen), dan de
/// top, dan het gas. Een fout bij de ingang veroorzaakt de rest, dus die
/// moet eerst weg.
/// </summary>
public static class CornerDiagnosis
{
    /// <summary>
    /// Verschillen tussen de recente doorkomsten en de beste, van groot naar klein.
    /// Van meerdere doorkomsten telt de mediaan: één uitschieter stuurt de coach niet.
    /// </summary>
    public static List<CornerFinding> Diagnose(IReadOnlyList<CornerRun> recent, CornerRun best,
        TrackTurn turn, TrackCornerMap map)
    {
        var findings = new List<CornerFinding>();
        if (recent.Count == 0) return findings;

        float Med(Func<CornerRun, float?> f)
        {
            var values = recent.Select(f).Where(v => v.HasValue).Select(v => v!.Value).OrderBy(v => v).ToList();
            if (values.Count == 0) return float.NaN;
            return values.Count % 2 == 1
                ? values[values.Count / 2]
                : (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2f;
        }

        bool Most(Func<CornerRun, bool> f) => recent.Count(f) * 2 > recent.Count;

        void Add(FindingKind kind, float value, float reference, float delta, float threshold, float weight)
        {
            float score = MathF.Abs(delta) / threshold * weight;
            if (score >= 1f) findings.Add(new CornerFinding(kind, value, reference, score));
        }

        float entryV = best.EntrySpeed;
        float apexV = best.MinSpeed;

        // ── Vol gas of een tikje gas los ──
        if (!best.Braked)
        {
            float lapMin = Med(r => r.Braked ? 0f : r.MinThrottle);
            if (best.LiftPoint == null && best.ThrottleOn == null)
            {
                if (lapMin < 0.80f)
                    findings.Add(new CornerFinding(FindingKind.LiftInFlat, lapMin * 100f, 100f, 2.0f));
            }
            else if (best.LiftPoint != null && (lapMin < best.MinThrottle - 0.20f || Most(r => r.Braked)))
            {
                findings.Add(new CornerFinding(FindingKind.LiftTooMuch, lapMin * 100f, best.MinThrottle * 100f,
                    1.2f + (best.MinThrottle - lapMin)));
            }
        }

        // ── Remmen ──
        if (best.BrakePoint is float bestBp)
        {
            float dBp = Med(r => r.BrakePoint is float bp ? map.Delta(bestBp, bp) : null);
            float bpThreshold = Math.Max(8f, 0.15f * entryV);
            float dApex = (Med(r => r.MinSpeed) - apexV) * 3.6f;
            float dTp = best.ThrottleOn is float bt ? Med(r => r.ThrottleOn is float t ? map.Delta(bt, t) : null) : 0f;
            float dExitKph = (Med(r => r.ExitSpeed) - best.ExitSpeed) * 3.6f;
            float dStraight = best.StraightLength >= 80f ? Med(r => r.StraightLoss(best)) : 0f;
            // Meer dan 60 m verschil is geen vroeger remmen maar een ander patroon
            // (twee keer remmen, een tik vooraf): dat vergelijken we niet.
            if (!float.IsNaN(dBp) && MathF.Abs(dBp) <= 60f)
            {
                // Earlier braking is only a fault when it costs the corner (slower through the slowest point, later on the
                // throttle, slower out of the corner, or time lost on the straight after it) or is worth a twentieth on its own.
                // Slower drivers brake where the fastest do (median 0 m); the brake point is worth 0.018 s per 10 m, a km/h at
                // the slowest point 0.027 s (pace research, 23 Oct 2026).
                bool costs = dApex < -3f
                             || (!float.IsNaN(dTp) && dTp > 10f)
                             || (!float.IsNaN(dExitKph) && dExitKph < -3f)
                             || (!float.IsNaN(dStraight) && dStraight >= 0.06f);
                if (dBp < 0 && (costs || -dBp * CornerTimeModel.SecondsPerMetreBrake(apexV * 3.6f) >= EarlyBrakeWorth))
                    Add(FindingKind.BrakeEarly, -dBp, 0, dBp, bpThreshold, 1.0f);
                else if (costs)
                    // Later remmen is alleen fout als het de bocht of de uitgang kost.
                    Add(FindingKind.BrakeLate, dBp, 0, dBp, bpThreshold, 1.0f);
            }

            float peak = Med(r => r.Braked ? r.PeakBrake : null);
            if (!float.IsNaN(peak))
            {
                // Against the quick passes' pressures when they are known: Barcelona, 22 November 2026, Jack said "too much
                // brake, 80 percent, aim for 60" at turn 1 while the best pass of the day used 82 and the next ones 86 and 60.
                // Where the quick passes themselves spread wide, the pressure is not what makes the corner: nothing to say.
                if (best.Pressure is { } band)
                {
                    float d = band.Distance(peak);
                    if (band.Matters && d < 0) Add(FindingKind.BrakeTooSoft, peak * 100f, band.Target * 100f, d, 0.10f, 0.9f);
                    else if (band.Matters && d > 0) Add(FindingKind.BrakeTooHard, peak * 100f, band.Target * 100f, d, 0.10f, 0.8f);
                }
                else
                {
                    float dPeak = peak - best.PeakBrake;
                    if (dPeak < 0) Add(FindingKind.BrakeTooSoft, peak * 100f, best.PeakBrake * 100f, dPeak, 0.12f, 0.9f);
                    else Add(FindingKind.BrakeTooHard, peak * 100f, best.PeakBrake * 100f, dPeak, 0.12f, 0.8f);
                }
            }

            // Remmen met het stuur nog uit de vorige bocht (8 oktober 2026, de baangidsen).
            float SteerAtBrake(CornerRun r)
            {
                if (r.Window is not { } w || r.BrakePoint is not float bp) return float.NaN;
                float along = map.Forward(map.Normalize(w.StartU), bp);
                if (along > w.EndU - w.StartU) return float.NaN;   // the brake point is not in this stretch
                return MathF.Abs(w.Steering[w.IndexAt(w.StartU + along)]);
            }
            float bestSteer = SteerAtBrake(best);
            float steer = Med(r => SteerAtBrake(r) is float s && !float.IsNaN(s) ? s : null);
            // Steering is a fraction of full lock: on straights at the brake point it is 0-2%, out of a curve onto the brakes
            // 4-12% (Donington's Old Hairpin after Craner: 12% on the best pass too, so not a fault there).
            if (!float.IsNaN(bestSteer) && !float.IsNaN(steer) && steer >= 0.04f && steer - bestSteer >= 0.03f && steer >= 2f * bestSteer)
                Add(FindingKind.BrakeWhileTurning, steer * 100f, bestSteer * 100f, steer - bestSteer, 0.025f, 1.0f);

            // Trail braking: hoe ver de rem doorloopt na het insturen.
            if (best.BrakeRelease is float bRel && best.TurnIn is float bTi)
            {
                float bestTrail = map.Delta(bTi, bRel);
                float trail = Med(r => r.BrakeRelease is float rel && r.TurnIn is float ti ? map.Delta(ti, rel) : null);
                if (bestTrail >= 5f && !float.IsNaN(trail) && trail < bestTrail)
                    Add(FindingKind.ReleaseTooEarly, bestTrail - trail, bestTrail, bestTrail - trail,
                        Math.Max(10f, 0.1f * entryV), 0.8f);
            }
        }

        // ── Insturen ──
        if (best.TurnIn is float bestTi)
        {
            float dTi = Med(r => r.TurnIn is float ti ? map.Delta(bestTi, ti) : null);
            float tiThreshold = Math.Max(6f, 0.12f * (apexV + entryV) / 2f);
            // Tientallen meters verschil is geen later insturen maar een andere
            // lijn of een meetfout (stuur dat anders opgebouwd wordt): niet noemen.
            if (!float.IsNaN(dTi) && MathF.Abs(dTi) <= 40f)
            {
                if (dTi < 0) Add(FindingKind.TurnInEarly, -dTi, 0, dTi, tiThreshold, 0.9f);
                else Add(FindingKind.TurnInLate, dTi, 0, dTi, tiThreshold, 0.9f);
            }
        }

        // ── Snelheid door de top ──
        if (best.Braked || best.LiftPoint != null || best.ThrottleOn != null)
        {
            float dApexKph = (Med(r => r.MinSpeed) - apexV) * 3.6f;
            float apexThreshold = Math.Max(3f, apexV * 3.6f * 0.03f);
            if (dApexKph < 0) Add(FindingKind.ApexSlow, -dApexKph, apexV * 3.6f, dApexKph, apexThreshold, 1.0f);
            else Add(FindingKind.ApexFast, dApexKph, apexV * 3.6f, dApexKph, apexThreshold, 0.7f);
        }

        // ── Gas ──
        if (best.ThrottleOn is float bestTp)
        {
            float dTp = Med(r => r.ThrottleOn is float tp ? map.Delta(bestTp, tp) : null);
            float tpThreshold = Math.Max(8f, 0.15f * apexV);
            bool liftsAfter = Most(r => r.ThrottleLifted) && !best.ThrottleLifted;
            if (liftsAfter)
                findings.Add(new CornerFinding(FindingKind.ThrottleEarly, float.IsNaN(dTp) ? 0 : -dTp, 0, 1.3f));
            else if (!float.IsNaN(dTp) && dTp > 0 && dTp <= 60f)
                Add(FindingKind.ThrottleLate, dTp, 0, dTp, tpThreshold, 0.9f);

            if (best.FullThrottle is float bestFt && !liftsAfter)
            {
                float dFt = Med(r => r.FullThrottle is float ft ? map.Delta(bestFt, ft) : null);
                float dOn = float.IsNaN(dTp) ? 0 : dTp;
                if (!float.IsNaN(dFt) && dFt - Math.Max(0, dOn) > 0)
                    Add(FindingKind.ThrottleTimid, dFt - Math.Max(0, dOn), 0, dFt - Math.Max(0, dOn), 20f, 0.7f);
            }
        }

        // ── Lijn ──
        if (best.Window != null)
        {
            var entry = LineOffsets(recent, best, best.TurnIn ?? turn.Start, turn, map);
            var apex = LineOffsets(recent, best, best.ApexPoint, turn, map);
            var exit = LineOffsets(recent, best, turn.End, turn, map);
            if (!float.IsNaN(entry) && entry < 0)
                Add(FindingKind.LineEntryInside, -entry, 0, entry, 1.2f, 0.7f);
            if (!float.IsNaN(apex) && apex > 0)
                Add(FindingKind.LineApexWide, apex, 0, apex, 1.2f, 0.8f);
            if (!float.IsNaN(exit))
            {
                if (exit < 0) Add(FindingKind.LineExitInside, -exit, 0, exit, 1.5f, 0.6f);
                else Add(FindingKind.LineExitWide, exit, 0, exit, 2.0f, 0.5f);
            }
        }

        // ── Grip: what the tyres did, against the best pass (the car's own accelerations; banking and downforce cancel out) ──
        float MedGrip(Func<CornerRun, float> f) => Med(r => f(r) is var v && !float.IsNaN(v) ? v : null);
        bool gripCorner = best.Braked || best.LiftPoint != null || best.ThrottleOn != null;
        if (gripCorner && !float.IsNaN(best.ApexLat) && best.ApexLat > 0)
        {
            float lat = MedGrip(r => r.ApexLat);
            float dKph = (Med(r => r.MinSpeed) - apexV) * 3.6f;
            float slow = Math.Max(2f, apexV * 3.6f * 0.02f);
            if (!float.IsNaN(lat) && dKph <= -slow)
            {
                float less = (best.ApexLat - lat) / best.ApexLat * 100f;
                if (less > 0) Add(FindingKind.GripLeftApex, less, 0, less, GripApexPercent, 0.9f);
                // Just as much grip and still slower: a tighter arc. v²/a, so the radius says it without the track edges.
                float radius = MedGrip(r => r.ApexRadius);
                if (less <= LineTightGripPercent && !float.IsNaN(radius) && !float.IsNaN(best.ApexRadius)
                    && best.ApexRadius - radius >= Math.Max(2f, best.ApexRadius * 0.08f))
                    Add(FindingKind.LineTight, best.ApexRadius - radius, best.ApexRadius,
                        (best.ApexRadius - radius) / best.ApexRadius * 100f, 10f, 0.8f);
            }
        }
        if (best.Braked && !float.IsNaN(best.TransitionGrip) && best.TransitionGrip > 0)
        {
            float transition = MedGrip(r => r.TransitionGrip);
            float less = (best.TransitionGrip - transition) / best.TransitionGrip * 100f;
            if (!float.IsNaN(less) && less > 0) Add(FindingKind.GripUnusedEntry, less, 0, less, GripEntryPercent, 0.8f);
        }
        if (best.ThrottleOn != null && !float.IsNaN(best.ExitGrip) && best.ExitGrip > 0)
        {
            float exitGrip = MedGrip(r => r.ExitGrip);
            float less = (best.ExitGrip - exitGrip) / best.ExitGrip * 100f;
            if (!float.IsNaN(less) && less > 0) Add(FindingKind.GripUnusedExit, less, 0, less, GripExitPercent, 0.7f);
        }

        // ── Versnelling in de top ──
        if (best.ApexGear > 0)
        {
            var gears = recent.Where(r => r.ApexGear > 0).Select(r => r.ApexGear).ToList();
            if (gears.Count > 0)
            {
                int mode = gears.GroupBy(g => g).OrderByDescending(g => g.Count()).First().Key;
                if (mode != best.ApexGear && gears.Count(g => g == best.ApexGear) * 2 < gears.Count)
                    findings.Add(new CornerFinding(FindingKind.Gear, mode, best.ApexGear, 1.0f));
            }
        }

        // ── Uitgang: het gevolg, alleen als er verder niets is ──
        float dExit = (Med(r => r.ExitSpeed) - best.ExitSpeed) * 3.6f;
        if (!float.IsNaN(dExit) && dExit < 0)
            Add(FindingKind.ExitSlow, -dExit, best.ExitSpeed * 3.6f, dExit, 3f, 0.4f);

        var ordered = findings
            .Select(f => CornerTimeModel.Seconds(f.Kind, f.Value, apexV * 3.6f) is float s ? f with { Seconds = s } : f)
            .OrderByDescending(f => f.Score)
            .ThenBy(f => (int)f.Kind)
            .ToList();
        GripAfterPartner(ordered, f => f);
        return ordered;
    }

    /// <summary>
    /// What the tyres say explains a fault the driver can act on (km/h, metres, pedal): it goes right after that fault, not
    /// before it. Alone it stays where it is. In place.
    /// </summary>
    public static void GripAfterPartner<T>(List<T> list, Func<T, CornerFinding> finding)
    {
        foreach (var grip in list.Where(x => GripPartners(finding(x).Kind).Length > 0).ToList())
        {
            var partners = GripPartners(finding(grip).Kind);
            int partner = list.FindIndex(x => partners.Contains(finding(x).Kind));
            int at = list.IndexOf(grip);
            if (partner > at)
            {
                list.RemoveAt(at);
                list.Insert(partner, grip);
            }
        }
    }

    /// <summary>
    /// The faults a grip finding explains: a slower apex with grip to spare (commitment) or at the same grip (the line), braking
    /// that ends before the car turns, an exit that leaves grip unused. Empty for a finding that is not about grip.
    /// </summary>
    public static FindingKind[] GripPartners(FindingKind grip) => grip switch
    {
        FindingKind.GripLeftApex or FindingKind.LineTight => new[] { FindingKind.ApexSlow, FindingKind.TurnInEarly, FindingKind.TurnInLate, FindingKind.LineApexWide },
        FindingKind.GripUnusedEntry => new[] { FindingKind.ReleaseTooEarly, FindingKind.BrakeTooSoft, FindingKind.BrakeEarly },
        FindingKind.GripUnusedExit => new[] { FindingKind.ExitSlow, FindingKind.ThrottleLate, FindingKind.ThrottleTimid, FindingKind.LineExitInside },
        _ => Array.Empty<FindingKind>(),
    };

    /// <summary>Earlier braking that keeps the corner is named from this much time on (seconds).</summary>
    public const float EarlyBrakeWorth = 0.05f;

    // The normal lap-to-lap spread of the grip measures (median distance from the median, recorded laps of ACC Zandvoort,
    // AMS2 Laguna Seca and LMU Monza, 26 Oct 2026): cornering at the apex 2-5%, the sag before turn-in about 10%, the exit about 5%.
    public const float GripApexPercent = 5f;
    public const float GripEntryPercent = 12f;
    public const float GripExitPercent = 6f;
    /// <summary>Within this much of the best pass's apex grip the tyres count as just as loaded (a slower apex is then the line).</summary>
    public const float LineTightGripPercent = 3f;

    /// <summary>
    /// Hoe ver de recente doorkomsten van de lijn van de beste afliggen op plek
    /// <paramref name="at"/>, in meters. Positief = naar de buitenkant van de bocht.
    /// NaN als het niet te meten is.
    /// </summary>
    public static float LineOffsets(IReadOnlyList<CornerRun> recent, CornerRun best, float at,
        TrackTurn turn, TrackCornerMap map)
    {
        var values = new List<float>();
        foreach (var r in recent)
        {
            float? v = LineOffset(r, best, at, turn, map);
            if (v.HasValue) values.Add(v.Value);
        }
        if (values.Count == 0) return float.NaN;
        values.Sort();
        return values[values.Count / 2];
    }

    public static float? LineOffset(CornerRun run, CornerRun best, float at, TrackTurn turn, TrackCornerMap map)
    {
        var w = run.Window;
        var bw = best.Window;
        if (w == null || bw == null || !w.HasPositions || !bw.HasPositions) return null;

        if (!TryIndex(w, at, map, out int i) || !TryIndex(bw, at, map, out int j)) return null;
        int j0 = Math.Max(0, j - 3), j1 = Math.Min(bw.Count - 1, j + 3);
        if (j1 <= j0) return null;

        float hx = bw.X[j1] - bw.X[j0], hz = bw.Z[j1] - bw.Z[j0];
        float len = MathF.Sqrt(hx * hx + hz * hz);
        if (len < 1f) return null;
        hx /= len;
        hz /= len;

        float dx = w.X[i] - bw.X[j], dz = w.Z[i] - bw.Z[j];
        float cross = hx * dz - hz * dx;   // > 0: links van de lijn van de beste doorkomst

        // Zelfde teken als de draaiing van de bocht: dan ligt "links" binnen of buiten.
        float turnSign = TurnSign(bw, j, turn);
        float outside = -cross * turnSign;
        if (MathF.Abs(outside) > 12f) return null;   // geen zinnige vergelijking meer
        return outside;
    }

    /// <summary>+1 als de koers in dit coördinatenstelsel "links" (positief kruisproduct) draait.</summary>
    private static float TurnSign(TraceWindow w, int j, TrackTurn turn)
    {
        int a = Math.Max(0, j - 10), m = j, b = Math.Min(w.Count - 1, j + 10);
        float ax = w.X[m] - w.X[a], az = w.Z[m] - w.Z[a];
        float bx = w.X[b] - w.X[m], bz = w.Z[b] - w.Z[m];
        float c = ax * bz - az * bx;
        if (MathF.Abs(c) < 1e-3f) return turn.Left ? 1 : -1;
        return MathF.Sign(c);
    }

    private static bool TryIndex(TraceWindow w, float lapDistance, TrackCornerMap map, out int index)
    {
        float startD = map.Normalize(w.StartU);
        float u = w.StartU + map.Forward(startD, lapDistance);
        index = w.IndexAt(u);
        return w.Contains(u);
    }
}
