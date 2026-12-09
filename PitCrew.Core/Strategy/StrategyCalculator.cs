namespace PitCrewSharp.Core.Strategy;

/// <summary>Waarom een stop in het plan staat.</summary>
[Flags]
public enum StopReason { None = 0, Fuel = 1, Tyres = 2, Mandatory = 4, Weather = 8 }

/// <summary>Een geplande pitstop.</summary>
public sealed class PlannedStop
{
    /// <summary>
    /// Naar binnen aan het eind van deze ronde, genummerd zoals het spel de
    /// ronde toont ("ronde 12 van 25"): je rijdt ronde 12 en gaat dan de pits in.
    /// </summary>
    public int Lap { get; set; }

    /// <summary>Liters in de tank bij binnenkomst, als het plan klopt.</summary>
    public float FuelOnArrival { get; set; }

    /// <summary>Liters erbij, naar boven afgerond. Nul: alleen banden (of niets).</summary>
    public float FuelToAdd { get; set; }

    public bool ChangeTyres { get; set; }

    /// <summary>Welke band erop. Unknown = een nieuwe set van dezelfde.</summary>
    public CompoundKind Compound { get; set; }

    public StopReason Reason { get; set; }
}

/// <summary>Alles wat de rekensom nodig heeft, voor de start of halverwege de race.</summary>
public sealed class StrategyInput
{
    /// <summary>Raceafstand in ronden (bij een tijdrace een schatting).</summary>
    public float TotalLaps { get; set; }

    /// <summary>Hoe ver we zijn: afgelegde ronden plus het deel van de huidige. Nul voor de start.</summary>
    public float Progress { get; set; }

    public float LitresPerLap { get; set; }

    /// <summary>Tankinhoud in liters. Nul: onbekend, dan geen grens.</summary>
    public float TankCapacity { get; set; }

    /// <summary>Liters in de tank nu. NaN: voor de start, dan rekent het plan uit hoeveel erin moet.</summary>
    public float FuelNow { get; set; } = float.NaN;

    public float ReserveLaps { get; set; } = 1f;

    /// <summary>Wat er voor ronde één al opgaat (opwarmronde). Alleen voor de start.</summary>
    public float PreStartLitres { get; set; }

    public bool RefuellingAllowed { get; set; } = true;
    public int MandatoryStopsLeft { get; set; }
    public bool MandatoryTyreChange { get; set; }

    /// <summary>Slijtage van de slechtste band, 0 = nieuw.</summary>
    public float TyreWearNow { get; set; }

    /// <summary>Slijtage per ronde van de slechtste band. Nul: onbekend of slijtage staat uit.</summary>
    public float TyreWearPerLap { get; set; }

    /// <summary>Tot hoever een band mag slijten voor hij eraf moet.</summary>
    public float TyreWearLimit { get; set; } = 0.5f;

    public CompoundKind Compound { get; set; }

    /// <summary>Welke droge banden de auto heeft. Leeg: alleen de band die erop zit.</summary>
    public IReadOnlyList<CompoundKind> DryCompounds { get; set; } = Array.Empty<CompoundKind>();

    /// <summary>Welke regenband er bij nat weer op moet (wet of inter).</summary>
    public CompoundKind WetCompound { get; set; } = CompoundKind.Wet;

    public bool WetNow { get; set; }

    /// <summary>Ronde waarin het weer omslaat. Nul: geen omslag verwacht.</summary>
    public int WeatherChangeLap { get; set; }

    /// <summary>True: het gaat regenen. False: het droogt op.</summary>
    public bool TurnsWet { get; set; }

    /// <summary>
    /// Een stop die al vaststaat: omgeroepen voor de regen, om een undercut te
    /// dekken, onder een safety car, of omdat hij al aangekondigd is. Nul: geen.
    /// </summary>
    public int ForcedStopLap { get; set; }
    public StopReason ForcedStopReason { get; set; }

    /// <summary>Welke band er bij de vaste stop op moet. Unknown: zelf kiezen.</summary>
    public CompoundKind ForcedCompound { get; set; }
}

/// <summary>Het plan: hoeveel brandstof, welke stops, en hoe krap het is.</summary>
public sealed class StrategyResult
{
    public bool PreRace { get; init; }
    public float TotalLaps { get; init; }
    public float LapsToGo { get; init; }
    public float LitresPerLap { get; init; }

    /// <summary>Liters die vanaf nu nodig zijn tot de vlag, inclusief de marge.</summary>
    public float LitresToFinish { get; init; }

    /// <summary>Voor de start: hoeveel er in de tank moet.</summary>
    public float StartFuel { get; set; }

    public List<PlannedStop> Stops { get; } = new();

    /// <summary>Groter dan nul: zoveel liter per ronde besparen, want bijtanken kan niet (genoeg).</summary>
    public float FuelSavePerLap { get; set; }

    /// <summary>Liters over bij de vlag als het plan gevolgd wordt (de marge).</summary>
    public float MarginAtFlag { get; set; }

    /// <summary>
    /// Hoeveel liter er tot de vlag (met marge) tekort is als je niet stopt.
    /// Is dat maar een beetje, dan is besparen goedkoper dan een stop.
    /// </summary>
    public float LitresShortWithoutStop { get; set; }

    /// <summary>Slijtage van de slechtste band bij de vlag. NaN: onbekend.</summary>
    public float TyreWearAtFlag { get; set; } = float.NaN;

    public PlannedStop? NextStop => Stops.Count > 0 ? Stops[0] : null;
}

/// <summary>
/// Carlo's rekenwerk voor de race: hoeveel brandstof er in moet, wanneer je
/// naar binnen moet, hoeveel liter er dan bij moet en of er banden op moeten.
///
/// Zonder toestand, zodat hetzelfde rekenwerk voor de start (hoeveel tanken)
/// en halverwege de race (klopt het plan nog) gebruikt wordt, en het los te
/// testen is.
///
/// De stints worden zo gelijk mogelijk verdeeld: dat houdt de auto licht en
/// de banden gelijk belast. Een stop voor het weer ligt vast in de ronde waarin
/// het omslaat; de rest wordt eromheen verdeeld. Past de hele race in de tank,
/// dan gaat alle brandstof er aan de start in en zijn de stops alleen voor
/// banden - bijtanken kost in de pits tijd die je dan niet hoeft te verliezen.
/// </summary>
public static class StrategyCalculator
{
    private const float Endless = 1e6f;

    public static StrategyResult Plan(StrategyInput i)
    {
        bool pre = float.IsNaN(i.FuelNow);
        float lpl = MathF.Max(i.LitresPerLap, 0.01f);
        float reserve = i.ReserveLaps * lpl;
        float cap = i.TankCapacity > 0 ? i.TankCapacity : Endless;
        float progress = Math.Clamp(i.Progress, 0f, MathF.Max(0f, i.TotalLaps));
        float toGo = MathF.Max(0f, i.TotalLaps - progress);
        float preStart = pre ? i.PreStartLitres : 0f;

        var r = new StrategyResult
        {
            PreRace = pre,
            TotalLaps = i.TotalLaps,
            LapsToGo = toGo,
            LitresPerLap = i.LitresPerLap,
            LitresToFinish = toGo * lpl + reserve + preStart,
        };
        if (toGo <= 0.01f) return r;

        int lapInProgress = (int)MathF.Floor(progress) + 1;
        int finishLap = (int)MathF.Ceiling(i.TotalLaps - 0.001f);
        bool refuel = i.RefuellingAllowed;

        // Hoeveel ronden een stint mag duren, op brandstof en op banden.
        float firstFuel = pre ? cap - preStart : i.FuelNow;
        float fuelLapsFirst = refuel ? MathF.Max(0f, (firstFuel - reserve) / lpl) : Endless;
        float fuelLapsLater = refuel ? MathF.Max(0.5f, (cap - reserve) / lpl) : Endless;
        float wpl = i.TyreWearPerLap;
        float tyreLapsFirst = wpl > 0 ? MathF.Max(0f, (i.TyreWearLimit - i.TyreWearNow) / wpl) : Endless;
        float tyreLapsLater = wpl > 0 ? MathF.Max(0.5f, i.TyreWearLimit / wpl) : Endless;

        // Past de hele race in één tank, dan tankt niemand onderweg.
        float available = pre ? cap - preStart : i.FuelNow;
        bool fitsInTank = toGo * lpl + reserve <= available + 0.01f;
        r.LitresShortWithoutStop = MathF.Max(0f, toGo * lpl + reserve - available);

        // ── Vaste stops: het weer (voorspelling), en wat al omgeroepen is ──
        var fixedStops = new List<(float Lap, StopReason Reason)>();
        if (i.WeatherChangeLap > 0 && (i.TurnsWet ? !i.WetNow : i.WetNow)
            && finishLap - i.WeatherChangeLap >= 2)
        {
            int lap = Math.Max(i.WeatherChangeLap, lapInProgress);
            if (lap < finishLap) fixedStops.Add((lap, StopReason.Weather));
        }
        if (i.ForcedStopLap >= lapInProgress && i.ForcedStopLap < finishLap
            && fixedStops.All(f => (int)f.Lap != i.ForcedStopLap))
        {
            fixedStops.Add((i.ForcedStopLap, i.ForcedStopReason == StopReason.None ? StopReason.Fuel : i.ForcedStopReason));
        }
        fixedStops.Sort((a, b) => a.Lap.CompareTo(b.Lap));

        // ── Stukken tussen de vaste punten, elk met genoeg stops voor brandstof en banden ──
        var points = new List<float> { progress };
        points.AddRange(fixedStops.Select(f => f.Lap));
        points.Add(i.TotalLaps);

        var segments = new List<Segment>();
        for (int k = 0; k + 1 < points.Count; k++)
        {
            float len = points[k + 1] - points[k];
            bool first = k == 0;
            float fuelMax = first ? fuelLapsFirst : fuelLapsLater;
            float tyreMax = first ? tyreLapsFirst : tyreLapsLater;
            if (fitsInTank) fuelMax = Endless;
            float firstMax = MathF.Min(fuelMax, tyreMax);
            float laterMax = MathF.Min(fitsInTank ? Endless : fuelLapsLater, tyreLapsLater);
            var seg = new Segment(points[k], points[k + 1], firstMax, laterMax,
                                  fuelMax <= tyreMax ? StopReason.Fuel : StopReason.Tyres);
            seg.Extra = len <= firstMax + 0.001f ? 0
                      : (int)MathF.Ceiling((len - firstMax) / MathF.Max(laterMax, 0.5f) - 0.001f);
            segments.Add(seg);
        }

        // Verplichte stops die er nog niet vanzelf in zitten: in het langste stuk.
        int planned = fixedStops.Count + segments.Sum(s => s.Extra);
        for (int extra = i.MandatoryStopsLeft - planned; extra > 0; extra--)
        {
            var longest = segments.OrderByDescending(s => (s.End - s.Start) / (s.Extra + 1)).First();
            longest.Extra++;
            longest.MandatoryAdded++;
        }

        // ── Verdelen: zo gelijk mogelijk, maar nooit langer dan de tank of de band toelaat ──
        var stops = new List<PlannedStop>();
        for (int k = 0; k < segments.Count; k++)
        {
            var seg = segments[k];
            foreach (var lap in Distribute(seg, lapInProgress, finishLap, i.MandatoryStopsLeft > 0))
            {
                var reason = seg.MandatoryAdded > 0 && seg.Extra - seg.MandatoryAdded <= 0
                    ? StopReason.Mandatory : seg.Binding;
                stops.Add(new PlannedStop { Lap = lap, Reason = reason });
            }
            if (k < fixedStops.Count)
                stops.Add(new PlannedStop { Lap = (int)fixedStops[k].Lap, Reason = fixedStops[k].Reason });
        }

        // Twee stops in dezelfde ronde worden er één.
        stops = stops.GroupBy(s => s.Lap)
                     .Select(g => { var s = g.First(); s.Reason = g.Aggregate(StopReason.None, (a, b) => a | b.Reason); return s; })
                     .OrderBy(s => s.Lap).ToList();
        if (i.MandatoryStopsLeft > 0)
            foreach (var s in stops.Take(i.MandatoryStopsLeft)) s.Reason |= StopReason.Mandatory;

        // ── Brandstof aan de start ──
        float fuel;
        if (pre)
        {
            float start;
            if (!refuel || fitsInTank || stops.Count == 0)
                start = MathF.Min(cap, toGo * lpl + reserve + preStart);
            else
                start = MathF.Min(cap, (stops[0].Lap - progress) * lpl + reserve + preStart);
            r.StartFuel = MathF.Ceiling(start);
            fuel = r.StartFuel - preStart;
        }
        else
        {
            fuel = i.FuelNow;
        }

        // ── Langs de stops: wat is er over, wat moet erbij, welke banden ──
        float pos = progress;
        float wear = i.TyreWearNow;
        var compound = i.Compound;
        bool wet = i.WetNow;
        for (int k = 0; k < stops.Count; k++)
        {
            var s = stops[k];
            float laps = s.Lap - pos;
            fuel -= laps * lpl;
            wear += laps * MathF.Max(wpl, 0f);
            s.FuelOnArrival = MathF.Max(0f, fuel);

            float next = k + 1 < stops.Count ? stops[k + 1].Lap : i.TotalLaps;
            float nextLaps = next - s.Lap;

            if (refuel && !fitsInTank)
            {
                float need = nextLaps * lpl + reserve;
                float add = Math.Clamp(need - fuel, 0f, MathF.Max(0f, cap - fuel));
                if (add > 0.05f)
                {
                    s.FuelToAdd = MathF.Ceiling(add);
                    fuel += s.FuelToAdd;
                }
            }

            bool forced = s.Lap == i.ForcedStopLap && i.ForcedCompound != CompoundKind.Unknown;
            if (forced) wet = TyreCompounds.IsWet(i.ForcedCompound);
            else if ((s.Reason & StopReason.Weather) != 0) wet = i.TurnsWet;
            bool change = (s.Reason & StopReason.Weather) != 0
                          || forced
                          || ((s.Reason & StopReason.Mandatory) != 0 && i.MandatoryTyreChange)
                          || (s.Reason & StopReason.Tyres) != 0
                          || (wpl > 0 && wear + nextLaps * wpl > i.TyreWearLimit * 0.9f);
            if (change)
            {
                s.ChangeTyres = true;
                s.Compound = forced ? i.ForcedCompound
                           : wet ? i.WetCompound
                           : ChooseDry(i, compound, nextLaps);
                if (s.Compound != CompoundKind.Unknown) compound = s.Compound;
                wear = 0f;
            }
            pos = s.Lap;
        }

        fuel -= (i.TotalLaps - pos) * lpl;
        r.MarginAtFlag = fuel;
        if (wpl > 0) r.TyreWearAtFlag = wear + (i.TotalLaps - pos) * wpl;
        // Zonder bijtanken is besparen de enige uitweg; de marge mag daarbij op.
        if (!refuel && r.LitresShortWithoutStop > 0)
            r.FuelSavePerLap = r.LitresShortWithoutStop / MathF.Max(toGo, 0.5f);

        r.Stops.AddRange(stops);
        return r;
    }

    /// <summary>
    /// De zachtste droge band die de volgende stint haalt. De slijtage van de
    /// band die erop zit is gemeten; de andere worden daaruit geschat.
    /// </summary>
    private static CompoundKind ChooseDry(StrategyInput i, CompoundKind current, float stintLaps)
    {
        var options = i.DryCompounds.Where(c => !TyreCompounds.IsWet(c) && c != CompoundKind.Unknown).ToList();
        var basis = TyreCompounds.IsWet(current) || current == CompoundKind.Unknown
            ? CompoundKind.Medium : current;
        if (options.Count == 0)
            return TyreCompounds.IsWet(current) ? CompoundKind.Unknown : current;
        if (i.TyreWearPerLap <= 0 || TyreCompounds.IsWet(current))
            return options.Contains(basis) ? basis : options[0];

        foreach (var kind in new[] { CompoundKind.Soft, CompoundKind.Medium, CompoundKind.Hard })
        {
            if (!options.Contains(kind)) continue;
            float rate = i.TyreWearPerLap * TyreCompounds.LifeFactor(basis) / TyreCompounds.LifeFactor(kind);
            if (i.TyreWearLimit / rate >= stintLaps * 1.05f) return kind;
        }
        return options.OrderByDescending(TyreCompounds.LifeFactor).First();
    }

    /// <summary>De ronden waarin je binnenkomt, gelijk verdeeld over het stuk.</summary>
    private static IEnumerable<int> Distribute(Segment seg, int lapInProgress, int finishLap, bool mandatoryPending)
    {
        if (seg.Extra <= 0) yield break;

        float prev = seg.Start;
        int last = (int)MathF.Floor(seg.Start);

        // Eén stop alleen voor brandstof, en na de stop is er nog maar een
        // klein stuk te gaan: een splash-and-dash. Die zo laat als de tank
        // toelaat - dan weet je het meest (misschien haalt besparen het nog,
        // of komt er een safety car) en is er niets verloren.
        float len0 = seg.End - seg.Start;
        // Not when a mandatory stop is still to come: that stop has to happen anyway, and pushing it (and the fuel with it) to the
        // last lap because the tank is a few tenths short made Carlo announce "box in lap 21 of 22" in the third real drive.
        bool splash = seg.Extra == 1 && seg.Binding == StopReason.Fuel && seg.MandatoryAdded == 0 && !mandatoryPending
                      && seg.FirstMax < len0 && len0 - seg.FirstMax <= 0.4f * len0;

        for (int k = 1; k <= seg.Extra; k++)
        {
            int stintsLeft = seg.Extra - k + 2;
            float ideal = splash ? seg.FirstMax : (seg.End - prev) / stintsLeft;
            float max = k == 1 ? seg.FirstMax : seg.LaterMax;
            float len = MathF.Min(ideal, max);
            int lap = (int)MathF.Floor(prev + len + 0.001f);
            lap = Math.Max(lap, Math.Max(lapInProgress, last + 1));
            lap = Math.Min(lap, finishLap - 1);
            if (lap <= last) yield break;
            yield return lap;
            last = lap;
            prev = lap;
        }
    }

    private sealed class Segment
    {
        public Segment(float start, float end, float firstMax, float laterMax, StopReason binding)
        {
            Start = start; End = end; FirstMax = firstMax; LaterMax = laterMax; Binding = binding;
        }

        public float Start { get; }
        public float End { get; }
        public float FirstMax { get; }
        public float LaterMax { get; }
        public StopReason Binding { get; }
        public int Extra { get; set; }
        public int MandatoryAdded { get; set; }
    }
}
