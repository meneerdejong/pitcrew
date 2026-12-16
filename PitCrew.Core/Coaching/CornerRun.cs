namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Eén doorkomst van één bocht: hoe lang het tijdvak duurde en wat de coureur
/// deed - waar hij remde en hoe hard, waar hij insteek, hoe snel hij door de
/// top ging, wanneer hij weer gas gaf.
///
/// Alle plekken zijn afstanden in de ronde (meters vanaf de lijn), zodat twee
/// doorkomsten van dezelfde bocht direct te vergelijken zijn.
/// </summary>
public sealed class CornerRun
{
    public int TurnNumber { get; init; }
    /// <summary>Welke ronde van het sessiespoor (voor de volgorde).</summary>
    public int Lap { get; init; }
    public string Source { get; init; } = "session";
    public bool Valid { get; set; }
    /// <summary>
    /// Waarom niet geldig: "pit", "limits" (ronde werd hier ongeldig), "short", "off" (op het gras of grind), "wide" (vier
    /// wielen over de rand van de baan), "yellow" (gele vlag), "traffic" (een auto in de weg die tijd kostte, zie
    /// <see cref="InTraffic"/>; de coach zet dat, de meting niet).
    /// </summary>
    public string? InvalidReason { get; set; }

    /// <summary>Where the game took the lap (m along the lap), for <see cref="InvalidReason"/> "limits"; else null.</summary>
    public float? LimitsAt { get; init; }

    /// <summary>
    /// Een auto binnen ongeveer een seconde, of ernaast. Telt alleen niet mee als het tijd kostte (de coach vergelijkt met
    /// de beste doorkomst): voice notes 15 oktober, "most of the times the traffic did not hinder my time or line".
    /// </summary>
    public bool InTraffic { get; init; }

    /// <summary>A car close in front somewhere in the run (its tow, its braking point): a run like that is counted, but it is
    /// not made the best to measure against.</summary>
    public bool Towed { get; init; }

    public float SegmentTime { get; init; }

    /// <summary>Tijd van het begin van het vak tot net na de bocht (waar de uitgangssnelheid gemeten wordt).</summary>
    public float CornerTime { get; init; }
    /// <summary>Tijd van het begin van het vak tot het langzaamste punt (de aanloop en het insturen).</summary>
    public float EntryTime { get; init; }
    /// <summary>Tijd van het langzaamste punt tot net na de bocht (het uitkomen van de bocht zelf).</summary>
    public float CornerExitTime => Math.Max(0f, CornerTime - EntryTime);
    /// <summary>Het rechte stuk daarna, tot het vak van de volgende bocht.</summary>
    public float StraightLength { get; init; }
    /// <summary>Tijd over het eerste stuk van dat rechte stuk (tot 250 m na de uitgang).</summary>
    public float ExitTime { get; init; }

    /// <summary>Hoeveel tijd op het eerste stuk van het rechte stuk na de uitgang verloren ging t.o.v. <paramref name="best"/>.</summary>
    public float StraightLoss(CornerRun best) =>
        StraightLength >= 80f && best.StraightLength >= 80f ? Math.Max(0f, ExitTime - best.ExitTime) : 0f;

    /// <summary>
    /// De tijd die de coureur zelf in de hand heeft: de bocht, en het eerste
    /// stuk rechtdoor erna. Daar zit wat een slechte uitgang kost - het meeste
    /// verlies door een lagere uitgangssnelheid valt in de eerste paar honderd
    /// meter, want de langzamere auto trekt harder op. De rest van een lang
    /// recht stuk telt niet mee: daar beslist ook de slipstream van een ander.
    /// </summary>
    public float TechTime => CornerTime + ExitTime;

    public float? BrakePoint { get; init; }
    public float PeakBrake { get; init; }

    /// <summary>
    /// On the best pass of a corner: the brake pressures of the passes about as fast as it (CornerCoach.ConfirmedBest), so
    /// Jack's pressure target is what the quick passes have in common, not what one of them happened to use. Null: one quick
    /// pass only, the best's own pressure counts.
    /// </summary>
    public PressureBand? Pressure { get; set; }
    public float? BrakeRelease { get; init; }
    public float? LiftPoint { get; init; }
    public float MinThrottle { get; init; }
    public float? TurnIn { get; init; }
    public float ApexPoint { get; init; }
    public float MinSpeed { get; init; }       // m/s
    public float? ThrottleOn { get; init; }
    public float? FullThrottle { get; init; }
    /// <summary>Na het gas geven weer flink terug van het gas: te vroeg of te veel.</summary>
    public bool ThrottleLifted { get; init; }
    public float EntrySpeed { get; init; }     // m/s, bij het rempunt of het begin van de bocht
    public float ExitSpeed { get; init; }      // m/s, 40 m na de bocht
    public int ApexGear { get; init; }

    /// <summary>The shifts down on the way in (from just before the brake or lift point to the slowest point); null without a
    /// shift down or without a trace. Measured, never loaded: a pass of an earlier session has none.</summary>
    public DownshiftRun? Downshifts { get; init; }

    /// <summary>Het stuk spoor van de aanloop tot het eind van het vak, voor de lijn.</summary>
    public TraceWindow? Window { get; set; }

    // ── Grip: what the tyres held, from the car's own accelerations (the g-g diagram), in m/s². NaN when the game gives no
    //    accelerations (or only zeros). Compared with the best pass of the same corner, so banking and downforce cancel out. ──

    /// <summary>Hardest deceleration under braking (positive), NaN without braking.</summary>
    public float PeakDecel { get; init; } = float.NaN;
    /// <summary>
    /// The least total grip (braking and cornering together) between the hardest braking and the slowest point: where the
    /// driver lets go of the brake before the car is turning, the car coasts and this drops. Measured on recorded laps
    /// (26 October 2026): of everything in the g-g diagram this follows the corner time most closely.
    /// </summary>
    public float TransitionGrip { get; init; } = float.NaN;
    /// <summary>Cornering force at the slowest point.</summary>
    public float ApexLat { get; init; } = float.NaN;
    /// <summary>The radius of the arc at the slowest point (v²/a, metres): the line. A tighter arc at the same grip is a slower corner.</summary>
    public float ApexRadius { get; init; } = float.NaN;
    /// <summary>Average total grip from the slowest point to the exit while on the throttle: how much of the exit the tyres were used for.</summary>
    public float ExitGrip { get; init; } = float.NaN;

    // ── Against the car itself (CarLimit, LimitUse): the most that was asked of the tyres in this pass, and at what speed, so it
    //    can be held against what the car holds at that speed. ──

    /// <summary>
    /// The hardest cornering anywhere in the corner (over 10 m, so a kerb is no peak), NaN without accelerations. Where the
    /// game gives the vertical acceleration it is the hardest for the load the tyres carried there: in a compression or on a
    /// banking the same cornering force is less of what the car holds, over a crest more.
    /// </summary>
    public float PeakLat { get; init; } = float.NaN;
    /// <summary>The speed (m/s) at <see cref="PeakLat"/>.</summary>
    public float PeakLatSpeed { get; init; } = float.NaN;
    /// <summary>The vertical acceleration (m/s², up, without gravity) at <see cref="PeakLat"/>; 0 when the game gives none.</summary>
    public float PeakLatVert { get; init; }
    /// <summary>The speed (m/s) at <see cref="PeakDecel"/>.</summary>
    public float PeakDecelSpeed { get; init; } = float.NaN;

    public bool Braked => BrakePoint.HasValue;
    public float MinSpeedKph => MinSpeed * 3.6f;
}

/// <summary>
/// How the driver came down the gears into a corner (16 December 2026, the owner: "advise about the tempo of down shifting:
/// after a straight we might have a sharp corner, the braking and shifting would be much more aggressive then").
/// </summary>
/// <param name="Count">Gears down, from the gear at the brake point to the lowest one before the slowest point.</param>
/// <param name="Delay">Seconds from the brake (or lift) point to the first shift; negative: the shift came first.</param>
/// <param name="Span">Seconds from the first to the last shift (0 for one).</param>
/// <param name="PastTurnIn">Seconds from the turn-in to the last shift, negative when the gears were done before it; NaN without a turn-in.</param>
public readonly record struct DownshiftRun(int Count, float Delay, float Span, float PastTurnIn)
{
    /// <summary>Seconds per gear between the shifts; NaN for a single one.</summary>
    public float PerGear => Count >= 2 ? Span / (Count - 1) : float.NaN;
}

/// <summary>
/// Meet een doorkomst van een bocht op het sessiespoor.
/// </summary>
public static class CornerMeasure
{
    // Wanneer telt iets als remmen, gas, insturen - gekozen op echte opnames.
    private const float BrakeOn = 0.10f;
    private const float BrakeOff = 0.05f;
    private const float LiftBelow = 0.85f;
    private const float ThrottlePickup = 0.20f;
    private const float FullThrottleAt = 0.95f;
    private const float ThrottleDropForLift = 0.25f;
    private const float TurnInShareOfPeak = 0.35f;
    private const float TurnInMinSteer = 0.03f;

    /// <summary>Zoveel aanloop voor het rempunt zoeken we maximaal af.</summary>
    private const float MaxApproach = 300f;

    /// <summary>Zoveel na het eind van de bocht meten we de uitgangssnelheid.</summary>
    private const float ExitProbe = 40f;

    /// <summary>Zover na de uitgang telt het rechte stuk mee voor wat de bocht kost.</summary>
    private const float ExitStretch = 250f;

    /// <summary>Zover na het eind van de bocht hoort van de baan raken nog bij de bocht (te wijd op de uitgang).</summary>
    private const float ExitWide = 80f;

    /// <summary>Zoveel rasterpunten (2 m) naast de baan voor het telt: 10 meter.</summary>
    private const int MinOffPoints = 5;

    /// <summary>
    /// Waar de bocht in ronde k ligt, uitgerold. Ronde k is de ronde waarin de top ligt.
    /// </summary>
    public readonly record struct Placement(float SegStart, float Start, float Apex, float End,
        float SegEnd, float ApproachStart)
    {
        /// <summary>Where an off starts to count for this corner: after the previous corner's exit (its <see cref="ExitWide"/>),
        /// so running wide out of one corner is not also an off in the next. At Laguna Seca (21 October) an off at the exit of
        /// turn 10 was "Turn 10 again" from the off call and "Turn 11 has caught you out twice now" from the corner coach.</summary>
        public float OffStart { get; init; } = ApproachStart;
    }

    public static Placement Place(TrackCornerMap map, TrackTurn turn, int lap)
    {
        float L = map.TrackLength;
        float apexU = lap * L + turn.Apex;
        float Near(float d)
        {
            float u = lap * L + d;
            while (u - apexU > L / 2) u -= L;
            while (apexU - u > L / 2) u += L;
            return u;
        }

        float segStart = Near(turn.SegmentStart);
        float start = Near(turn.Start);
        float end = Near(turn.End);
        float segEnd = segStart + map.Forward(turn.SegmentStart, map.SegmentEnd(turn));
        if (segEnd <= end) segEnd = end + ExitProbe;

        var prev = map.Previous(turn);
        float prevEnd = start - map.Forward(prev.End, turn.Start);
        float approach = Math.Max(prevEnd, Math.Min(segStart, start) - MaxApproach);
        approach = Math.Min(approach, segStart);
        float offStart = Math.Min(Math.Max(approach, prevEnd + ExitWide), start);
        return new Placement(segStart, start, apexU, end, segEnd, approach) { OffStart = offStart };
    }

    /// <summary>
    /// Meet bocht <paramref name="turn"/> in ronde <paramref name="lap"/>. Null als dat
    /// stuk spoor er niet (helemaal) is.
    /// </summary>
    public static CornerRun? Measure(SessionTrace trace, TrackCornerMap map, TrackTurn turn, int lap,
        string source = "session")
    {
        var p = Place(map, turn, lap);
        float windowEnd = Math.Max(p.SegEnd, p.End + ExitProbe);
        if (!trace.TryGetWindow(p.ApproachStart, windowEnd, out var w)) return null;
        return Measure(w, map, turn, p, lap, source);
    }

    public static CornerRun Measure(TraceWindow w, TrackCornerMap map, TrackTurn turn, Placement p,
        int lap, string source)
    {
        int iApproach = w.IndexAt(p.ApproachStart);
        int iSegStart = w.IndexAt(p.SegStart);
        int iStart = w.IndexAt(p.Start);
        int iApex = w.IndexAt(p.Apex);
        int iEnd = w.IndexAt(p.End);
        int iSegEnd = w.IndexAt(p.SegEnd);
        float D(int i) => map.Normalize(w.UAt(i));

        float segmentTime = w.TimeAt(p.SegEnd) - w.TimeAt(p.SegStart);

        // Geldig: niet in de pits, en de ronde werd niet in dit stuk ongeldig (baanlimiet).
        string? invalid = segmentTime > 0.2f ? null : "short";
        float? limitsAt = null;
        for (int i = iApproach; i <= iSegEnd && invalid == null; i++)
        {
            if ((w.Flags[i] & SessionTrace.FlagInPit) != 0) invalid = "pit";
            else if (i > iApproach
                && (w.Flags[i] & SessionTrace.FlagInvalidated) != 0
                && (w.Flags[i - 1] & SessionTrace.FlagInvalidated) == 0)
            {
                invalid = "limits";
                limitsAt = D(i);
            }
        }
        // Off the track (grass, gravel), all four wheels over the edge (a cut through the run-off that the game let go), or a
        // yellow flag: not a way through this corner to learn from or to measure against. Up to a little past the exit, where
        // running wide on the way out ends.
        // At least 10 metres of it: one frame on the paint is no cut.
        int iOffEnd = w.IndexAt(Math.Min(p.End + ExitWide, p.SegEnd));
        int iOffStart = Math.Max(iApproach, w.IndexAt(p.OffStart));
        int offPoints = 0, widePoints = 0;
        for (int i = iOffStart; i <= iOffEnd; i++)
        {
            byte f = w.Flags[i];
            if ((f & SessionTrace.FlagOffTrack) != 0) offPoints++;
            if ((f & SessionTrace.FlagWide) != 0) widePoints++;
        }
        if (invalid == null && offPoints >= MinOffPoints) invalid = "off";
        else if (invalid == null && widePoints >= MinOffPoints) invalid = "wide";
        for (int i = iApproach; i <= iOffEnd && invalid == null; i++)
            if ((w.Flags[i] & SessionTrace.FlagYellow) != 0) invalid = "yellow";
        // A car within about a second (a slower class you are lapping, a faster one lapping you, a battle): the line and the
        // braking may have been partly the other car's. Whether it was, the coach decides against the best run (CornerCoach.AddRun):
        // a car nearby that cost nothing is no reason to throw the corner away.
        bool inTraffic = false, towed = false;
        for (int i = iApproach; i <= iSegEnd; i++)
        {
            inTraffic |= (w.Flags[i] & SessionTrace.FlagTraffic) != 0;
            towed |= (w.Flags[i] & SessionTrace.FlagTow) != 0;
        }
        bool valid = invalid == null;

        // ── Remmen: een nieuw rempunt, niet het doorlopende remmen uit de vorige bocht ──
        int? brake = null;
        bool released = w.Brake[iApproach] < BrakeOff;
        for (int i = iApproach; i <= iEnd; i++)
        {
            if (!released) { released = w.Brake[i] < BrakeOff; continue; }
            if (w.Brake[i] >= BrakeOn && Average(w.Brake, i, 4) >= BrakeOn) { brake = i; break; }
        }

        float peak = 0;
        int? release = null;
        if (brake is int b)
        {
            for (int i = b; i <= iEnd; i++)
            {
                peak = Math.Max(peak, w.Brake[i]);
                if (w.Brake[i] < BrakeOff && i + 1 < w.Count && w.Brake[i + 1] < BrakeOff)
                {
                    release = i;
                    break;
                }
            }
        }

        // ── Gas los (voor bochten zonder remmen): alleen na eerst (bijna) vol gas ──
        int? lift = null;
        float minThrottle = 1f;
        int minThrottleAt = iApex;
        bool sawFull = false;
        int liftFrom = Math.Max(iApproach, iStart - 50);
        for (int i = liftFrom; i <= iApex; i++)
        {
            if (w.Throttle[i] < minThrottle) { minThrottle = w.Throttle[i]; minThrottleAt = i; }
            if (w.Throttle[i] >= 0.90f) sawFull = true;
            else if (sawFull && lift == null && w.Throttle[i] < LiftBelow) lift = i;
        }
        if (brake != null) minThrottle = 0f;

        // ── Insturen: het stuur gaat de kant van deze bocht op, boven een derde van wat hij vraagt ──
        // Alleen die kant telt, en de kant komt uit het stuur zelf (elk spel heeft zijn eigen teken). In een chicane stuur
        // je aan het begin van het tweede deel nog de andere kant op; met de grootte van het stuur alleen was dat al
        // "ingestuurd" (Les Combes, Spa, 1 oktober: "8 metres early on the turn-in" in het midden van de chicane was het
        // stuur van het eerste deel, zestig meter eerder).
        float steerSum = 0;
        for (int i = iStart; i <= iEnd; i++) steerSum += w.Steering[i];
        float dir = steerSum >= 0 ? 1f : -1f;
        float steerPeak = 0;
        for (int i = iStart; i <= iEnd; i++) steerPeak = Math.Max(steerPeak, w.Steering[i] * dir);
        float steerThreshold = Math.Max(TurnInMinSteer, steerPeak * TurnInShareOfPeak);
        int? turnIn = null;
        int turnInFrom = Math.Max(iApproach, iStart - 30);
        // Het moment dat het stuur over de drempel gaat. Staat het er al boven (nog aan het sturen uit een bocht dezelfde
        // kant op), dan telt pas de keer na een moment eronder.
        bool below = false;
        for (int i = turnInFrom; i <= iApex; i++)
        {
            bool over = w.Steering[i] * dir >= steerThreshold;
            if (over && below) { turnIn = i; break; }
            if (!over) below = true;
        }

        // ── Top: laagste snelheid in de bocht ──
        int apex = iApex;
        if (brake != null || lift != null || minThrottle < 0.60f)
        {
            apex = iStart;
            for (int i = iStart; i <= iEnd; i++)
                if (w.Speed[i] < w.Speed[apex]) apex = i;
        }

        // ── Gas: eerste echte gas na het remmen, na het gas los, of na het
        //    laagste punt als de bocht vast zit aan de vorige ──
        int? throttleOn = null, fullThrottle = null;
        bool lifted = false;
        bool offThrottle = brake != null || lift != null || minThrottle < 0.60f;
        if (offThrottle)
        {
            int from = brake != null ? (release ?? iStart) : minThrottleAt;
            from = Math.Max(from, turnIn ?? from);
            for (int i = from; i <= iSegEnd; i++)
            {
                if (w.Throttle[i] >= ThrottlePickup && w.Brake[i] < BrakeOff
                    && Average(w.Throttle, i, 3) >= ThrottlePickup)
                {
                    throttleOn = i;
                    break;
                }
            }

            if (throttleOn is int on)
            {
                float max = 0;
                for (int i = on; i <= iSegEnd; i++)
                {
                    max = Math.Max(max, w.Throttle[i]);
                    if (w.Throttle[i] >= FullThrottleAt) { fullThrottle = i; break; }
                    if (max - w.Throttle[i] >= ThrottleDropForLift) lifted = true;
                }
            }
        }

        float exitU = Math.Min(p.End + ExitProbe, p.SegEnd);
        int exitIdx = Math.Min(w.Count - 1, w.IndexAt(exitU));
        var grip = MeasureGrip(w, brake, apex, exitIdx, Math.Max(iApproach, iStart - 10));
        int entryIdx = brake ?? Math.Max(iApproach, iStart - 10);
        float apexU = w.StartU + apex * SessionTrace.Step;
        float entryTime = Math.Max(0f, w.TimeAt(apexU) - w.TimeAt(p.SegStart));
        float cornerTime = w.TimeAt(exitU) - w.TimeAt(p.SegStart);
        float exitEndU = Math.Min(exitU + ExitStretch, p.SegEnd);
        float exitTime = w.TimeAt(exitEndU) - w.TimeAt(exitU);

        return new CornerRun
        {
            TurnNumber = turn.Number,
            Lap = lap,
            Source = source,
            Valid = valid,
            InvalidReason = invalid,
            LimitsAt = limitsAt,
            InTraffic = inTraffic,
            Towed = towed,
            SegmentTime = segmentTime,
            CornerTime = cornerTime,
            EntryTime = entryTime,
            StraightLength = Math.Max(0, p.SegEnd - exitU),
            ExitTime = exitTime,
            BrakePoint = brake is int bp ? D(bp) : null,
            PeakBrake = peak,
            BrakeRelease = release is int r ? D(r) : null,
            LiftPoint = brake == null && lift is int l ? D(l) : null,
            MinThrottle = minThrottle,
            TurnIn = turnIn is int ti ? D(ti) : null,
            ApexPoint = D(apex),
            MinSpeed = w.Speed[apex],
            ThrottleOn = throttleOn is int tp ? D(tp) : null,
            FullThrottle = fullThrottle is int ft ? D(ft) : null,
            ThrottleLifted = lifted,
            EntrySpeed = w.Speed[entryIdx],
            ExitSpeed = w.Speed[exitIdx],
            ApexGear = w.Gear[apex],
            Downshifts = MeasureDownshifts(w, brake ?? lift, apex, turnIn, iApproach),
            Window = w,
            PeakDecel = grip.PeakDecel,
            TransitionGrip = grip.Transition,
            ApexLat = grip.ApexLat,
            ApexRadius = grip.ApexLat >= MinCornering ? w.Speed[apex] * w.Speed[apex] / grip.ApexLat : float.NaN,
            ExitGrip = grip.Exit,
            PeakLat = grip.PeakLat,
            PeakLatSpeed = grip.PeakLatSpeed,
            PeakLatVert = grip.PeakLatVert,
            PeakDecelSpeed = grip.PeakDecelSpeed,
        };
    }

    /// <summary>The shifts down count from this long (grid points of 2 m) before the brake point.</summary>
    private const int ShiftBefore = 25;

    private static DownshiftRun? MeasureDownshifts(TraceWindow w, int? work, int apex, int? turnIn, int from)
    {
        if (work is not int start || start >= apex) return null;
        int gear = 0, count = 0, first = -1, last = -1;
        for (int i = Math.Max(from, start - ShiftBefore); i <= apex; i++)
        {
            int g = w.Gear[i];
            if (g <= 0) continue;   // neutral between two gears (an H-pattern), reverse, or not known
            if (gear > 0 && g < gear)
            {
                count += gear - g;
                if (first < 0) first = i;
                last = i;
            }
            else if (gear > 0 && g > gear && first >= 0) break;   // up again before the slowest point (out of first in a hairpin)
            gear = g;
        }
        if (count == 0) return null;
        return new DownshiftRun(count, w.Time[first] - w.Time[start], w.Time[last] - w.Time[first],
            turnIn is int t ? w.Time[last] - w.Time[t] : float.NaN);
    }

    /// <summary>More than this (m/s², 6 g) is a crash or a broken frame, not grip.</summary>
    private const float MaxAccel = 60f;
    /// <summary>Below this much cornering (m/s²) there is no arc to speak of.</summary>
    private const float MinCornering = 2f;
    /// <summary>A run whose accelerations never reach this (m/s²) has none: AC on some cars writes zeros.</summary>
    private const float NoAccel = 3f;

    private readonly record struct Grip(float PeakDecel, float Transition, float ApexLat, float Exit)
    {
        public float PeakLat { get; init; } = float.NaN;
        public float PeakLatSpeed { get; init; } = float.NaN;
        public float PeakLatVert { get; init; } = 0f;
        public float PeakDecelSpeed { get; init; } = float.NaN;
    }

    /// <summary>The vertical acceleration counts between a crest that takes half the weight off and a compression that adds as much again.</summary>
    private const float MinVert = -5f, MaxVert = 10f;

    private static Grip MeasureGrip(TraceWindow w, int? brake, int apex, int exitIdx, int from)
    {
        var none = new Grip(float.NaN, float.NaN, float.NaN, float.NaN);
        int last = Math.Min(w.Count - 1, exitIdx);
        // Over 10 metres (five points of the 2 m grid): a kerb is one jolt, not grip.
        float Lat(int i) => Smooth(w.LatAccel, i, abs: true);
        float Lon(int i) => Smooth(w.LonAccel, i, abs: false);
        float Total(int i) => Lat(i) is var la && Lon(i) is var lo && !float.IsNaN(la) && !float.IsNaN(lo)
            ? MathF.Sqrt(la * la + lo * lo) : float.NaN;

        float most = 0;
        for (int i = from; i <= last; i++)
            if (Total(i) is var t && !float.IsNaN(t)) most = Math.Max(most, t);
        if (most < NoAccel) return none;

        float peakDecel = float.NaN, transition = float.NaN, peakDecelSpeed = float.NaN;
        if (brake is int b && b < apex)
        {
            int peakAt = b;
            float peak = float.MinValue;
            for (int i = b; i <= apex; i++)
                if (Lon(i) is var lo && !float.IsNaN(lo) && lo > peak) { peak = lo; peakAt = i; }
            if (peak > 0) { peakDecel = peak; peakDecelSpeed = w.Speed[peakAt]; }
            float least = float.MaxValue;
            for (int i = peakAt; i <= apex; i++)
                if (Total(i) is var t && !float.IsNaN(t)) least = Math.Min(least, t);
            if (least < float.MaxValue && apex - peakAt >= 2) transition = least;
        }

        float apexLat = Lat(apex);

        float sum = 0;
        int n = 0;
        for (int i = apex; i <= last; i++)
        {
            if (w.Throttle[i] < ThrottlePickup || w.Brake[i] >= BrakeOff) continue;
            if (Total(i) is var t && !float.IsNaN(t)) { sum += t; n++; }
        }
        // The hardest cornering of the whole pass: in a chicane or a long corner that is not at the slowest point. Hardest for
        // the load on the tyres: the cornering force over the weight they carried there (gravity and the vertical acceleration).
        float peakLat = float.NaN, peakLatSpeed = float.NaN, peakLatVert = 0f, peakShare = float.MinValue;
        for (int i = from; i <= last; i++)
        {
            float la = Lat(i);
            if (float.IsNaN(la)) continue;
            float up = Vert(w, i);
            float share = la / (Gravity + up);
            if (share > peakShare) { peakShare = share; peakLat = la; peakLatSpeed = w.Speed[i]; peakLatVert = up; }
        }

        return new Grip(peakDecel, transition, apexLat, n >= 3 ? sum / n : float.NaN)
        {
            PeakLat = peakLat, PeakLatSpeed = peakLatSpeed, PeakLatVert = peakLatVert, PeakDecelSpeed = peakDecelSpeed,
        };
    }

    private const float Gravity = 9.81f;

    /// <summary>The vertical acceleration around a point (over 10 m), within <see cref="MinVert"/>..<see cref="MaxVert"/>; 0 when not given.</summary>
    private static float Vert(TraceWindow w, int at)
    {
        float sum = 0;
        int n = 0;
        for (int i = Math.Max(0, at - 2); i <= Math.Min(w.Count - 1, at + 2); i++)
        {
            float v = w.VertAccel[i];
            if (float.IsNaN(v) || MathF.Abs(v) > MaxAccel) continue;
            sum += v;
            n++;
        }
        return n >= 3 ? Math.Clamp(sum / n, MinVert, MaxVert) : 0f;
    }

    private static float Smooth(float[] values, int at, bool abs)
    {
        float sum = 0;
        int n = 0;
        for (int i = Math.Max(0, at - 2); i <= Math.Min(values.Length - 1, at + 2); i++)
        {
            float v = values[i];
            if (float.IsNaN(v) || MathF.Abs(v) > MaxAccel) continue;
            sum += abs ? MathF.Abs(v) : v;
            n++;
        }
        return n >= 3 ? sum / n : float.NaN;
    }

    private static float Average(float[] values, int from, int count)
    {
        float sum = 0;
        int n = 0;
        for (int i = from; i < Math.Min(values.Length, from + count); i++) { sum += values[i]; n++; }
        return n == 0 ? 0 : sum / n;
    }
}
