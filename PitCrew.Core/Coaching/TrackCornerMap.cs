using System.Text.Json;
using System.Text.Json.Serialization;

namespace PitCrewSharp.Core.Coaching;

public enum TurnKind { Hairpin, Slow, Medium, Fast }

/// <summary>One corner on the map: its number as said, its name, and turn-in, apex and exit in metres along the lap.</summary>
public sealed record DrawnCorner(int Label, string Name, float Start, float Apex, float End);

/// <summary>
/// Eén bocht op de baan: waar hij begint en eindigt, de richting, hoe ver hij
/// draait en hoe snel hij gaat.
///
/// SegmentStart is waar het tijdvak van deze bocht begint: net vóór het
/// rempunt (of het punt waar je van het gas gaat). Het vak loopt door tot het
/// begin van het volgende vak, dus het rechte stuk ná de bocht telt mee. Zo
/// hoort de tijd die een slechte uitgang op het rechte stuk kost bij de bocht
/// die hem veroorzaakte - "entry is cause, exit is consequence".
/// </summary>
public sealed class TrackTurn
{
    public int Number { get; set; }
    public float Start { get; set; }
    public float End { get; set; }
    public float Apex { get; set; }
    public bool Left { get; set; }
    public float AngleDeg { get; set; }
    public float MinSpeedKph { get; set; }
    public TurnKind Kind { get; set; }
    public float SegmentStart { get; set; }

    /// <summary>
    /// Hoe de referentieronde hier aankomt: remmen, even gas los, of vanuit de
    /// vorige bocht zonder tussendoor vol gas te geven ("vast aan de vorige",
    /// het tweede deel van een chicane). Geen van drieën: vol gas.
    /// </summary>
    public bool Braked { get; set; }
    public bool Lifted { get; set; }
    public bool Linked { get; set; }

    /// <summary>Echte naam van de bocht (van de server), als die er is.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// The circuit's own number for this corner (from the track guide, TrackGuides.OfficialNumbers), or null. Number stays
    /// the map's own key (history, focus, runs); Label is what the driver hears and sees, so Jack, the drawer and the
    /// guides name the same corner the same way (owner, 15 Oct 2026). Worked out again on every load, never saved.
    /// </summary>
    [JsonIgnore] public int? Official { get; set; }
    [JsonIgnore] public int Label => Official ?? Number;

    /// <summary>Hoort bij de volgende bocht (chicane, S-bocht): voor de naamgeving.</summary>
    public bool GroupedWithNext { get; set; }

    [JsonIgnore] public bool Flat => !Braked && !Lifted && !Linked;

    /// <summary>Plek in de chicane (1 = eerste) en hoeveel delen hij heeft; 0 als hij er niet in zit.</summary>
    [JsonIgnore] public int GroupPart { get; set; }
    [JsonIgnore] public int GroupSize { get; set; }
}

/// <summary>
/// De bochten van een baan, gevonden uit de vorm van de gereden lijn.
///
/// De oude herkenning telde "rempunten": de zoveelste keer dat je remde én
/// stuurde. Remde je voor een bocht een keer niet, dan schoof de nummering van
/// alle bochten erna op, en snelle bochten zonder remmen bestonden niet. Het
/// nummer dat de coach noemde klopte dus met niets dat je zelf kon tellen.
///
/// Hier komt een bocht uit de geometrie: waar de koers van de auto merkbaar
/// draait (kromming boven 1/300 m, samen minstens 12°), is het een bocht. Dat
/// hangt niet af van hoe je rijdt, dus de nummering is elke ronde en elke
/// sessie hetzelfde. Bocht 1 is de eerste bocht na de start/finish-lijn, en
/// dat komt aardig overeen met hoe baankaarten tellen - een knik van een paar
/// graden telt niet mee, een snelle bocht die je vol gas neemt wel.
///
/// De kaart wordt één keer per baan gebouwd en bewaard; daarna verandert de
/// nummering niet meer, ook niet met een andere auto.
/// </summary>
public sealed class TrackCornerMap
{
    public const int CurrentVersion = 2;

    public int Version { get; set; } = CurrentVersion;
    public float TrackLength { get; set; }
    public List<TrackTurn> Turns { get; set; } = new();

    /// <summary>Gebouwd op een ronde die we later door een betere willen vervangen.</summary>
    public bool Provisional { get; set; }

    // Drempels voor de herkenning, gemeten op opnames van Spa, Monza, Cascais,
    // Barcelona en de Nürburgring. Een bocht is een stuk waar de koers draait
    // met een straal onder de 450 m. Scherp (straal onder 300 m): vanaf 12°.
    // Een lange snelle bocht haalt die scherpte soms net niet, afhankelijk van
    // de lijn; die telt als hij samen minstens 25° draait - anders verschijnt
    // en verdwijnt hij tussen twee ronden.
    private const float CurvatureSharp = 1f / 300f;
    private const float CurvatureOn = 1f / 450f;
    private const float CurvatureOff = 1f / 700f;
    private const float MinAngleSharpDeg = 12f;
    private const float MinAngleWideDeg = 25f;
    private const int HeadingHalfWindow = 3;     // ±6 m voor de koers
    private const int CurvatureHalfWindow = 5;   // ±10 m voor de kromming
    private const int SmoothHalfWindow = 3;      // ±6 m gladstrijken

    public TrackTurn? TurnByNumber(int number) => Turns.FirstOrDefault(t => t.Number == number);

    /// <summary>
    /// The corners as the map draws them: one per number the driver hears (a chicane's parts can share the circuit's number),
    /// from the first part's turn-in through its apex to the last part's exit, in order along the lap. The Jack tab and the
    /// website draw the same list (the app sends it with the session's corner work).
    /// </summary>
    public List<DrawnCorner> DrawnCorners() => Turns
        .GroupBy(t => t.Label)
        .Select(g =>
        {
            var first = g.OrderBy(t => t.Apex).First();
            float start = g.Min(t => t.Start), end = g.Max(t => t.End);
            if (!(end > start)) (start, end) = (first.Apex, first.Apex);
            return new DrawnCorner(g.Key, first.Name ?? "", start, first.Apex, end);
        })
        .OrderBy(c => c.Apex)
        .ToList();

    /// <summary>
    /// Gives every turn the circuit's own number from the track guide (or clears it when there is none to trust), see
    /// TrackTurn.Official. Returns how many turns got one.
    /// </summary>
    public int ApplyOfficialNumbers(string? track, string? variation)
    {
        var official = TrackGuides.OfficialNumbers(track, variation, Turns, TrackLength);
        foreach (var t in Turns) t.Official = official.TryGetValue(t.Number, out int n) ? n : null;
        return official.Count;
    }

    public int IndexOf(TrackTurn turn) => Turns.IndexOf(turn);

    public TrackTurn Previous(TrackTurn turn) => Turns[(IndexOf(turn) - 1 + Turns.Count) % Turns.Count];

    public TrackTurn Next(TrackTurn turn) => Turns[(IndexOf(turn) + 1) % Turns.Count];

    /// <summary>Eind van het tijdvak: het begin van dat van de volgende bocht.</summary>
    public float SegmentEnd(TrackTurn turn) => Next(turn).SegmentStart;

    /// <summary>
    /// Afstand van a naar b vooruit over de baan, 0..lengte.
    /// </summary>
    public float Forward(float a, float b)
    {
        float d = (b - a) % TrackLength;
        return d < 0 ? d + TrackLength : d;
    }

    /// <summary>Kortste verschil b - a over de lus, -lengte/2..lengte/2.</summary>
    public float Delta(float a, float b)
    {
        float d = Forward(a, b);
        return d > TrackLength / 2 ? d - TrackLength : d;
    }

    /// <summary>
    /// Bouw de kaart uit één volledige ronde (een venster van lengte × 1 vanaf u = k·lengte).
    /// Null als de ronde geen posities heeft of niet rond is.
    /// </summary>
    public static TrackCornerMap? Build(TraceWindow lap, float trackLength)
    {
        int n = (int)MathF.Floor(trackLength / SessionTrace.Step);
        if (n < 100 || lap.Count < n || !lap.HasPositions) return null;

        // Een ronde waarin de auto bijna stilstond (spin, botsing) geeft nepbochten.
        if (!IsCleanReferenceLap(lap, n)) return null;

        // De gereden lijn moet ongeveer zo lang zijn als de baan, anders is het geen ronde.
        float pathLength = 0;
        for (int i = 1; i < n; i++)
            pathLength += MathF.Sqrt(Sq(lap.X[i] - lap.X[i - 1]) + Sq(lap.Z[i] - lap.Z[i - 1]));
        if (pathLength < trackLength * 0.85f || pathLength > trackLength * 1.15f) return null;

        int Wrap(int i) => ((i % n) + n) % n;

        var heading = new float[n];
        for (int i = 0; i < n; i++)
        {
            int a = Wrap(i - HeadingHalfWindow), b = Wrap(i + HeadingHalfWindow);
            heading[i] = MathF.Atan2(lap.Z[b] - lap.Z[a], lap.X[b] - lap.X[a]);
        }

        var raw = new float[n];
        for (int i = 0; i < n; i++)
        {
            float dh = WrapAngle(heading[Wrap(i + CurvatureHalfWindow)] - heading[Wrap(i - CurvatureHalfWindow)]);
            raw[i] = dh / (2 * CurvatureHalfWindow * SessionTrace.Step);
        }

        var k = new float[n];
        for (int i = 0; i < n; i++)
        {
            float sum = 0;
            for (int j = -SmoothHalfWindow; j <= SmoothHalfWindow; j++) sum += raw[Wrap(i + j)];
            k[i] = sum / (2 * SmoothHalfWindow + 1);
        }

        // Begin te zoeken op een recht stuk, zodat geen bocht over het beginpunt valt.
        int s0 = 0;
        for (int i = 0; i < n; i++)
        {
            bool straight = true;
            for (int j = 0; j < 10 && straight; j++) straight = MathF.Abs(k[Wrap(i + j)]) < CurvatureOff;
            if (straight) { s0 = i; break; }
        }

        // Twee rondes zoeken. Eerst de scherpe bochten (straal onder 300 m, en
        // uit elkaar zodra het onder 450 m zakt: zo blijven twee bochten dezelfde
        // kant op met een kort recht stuk ertussen twee bochten). Dan de lange
        // snelle bochten (straal onder 450 m, samen 25° of meer) op plekken waar
        // nog geen scherpe bocht ligt.
        var found = Scan(CurvatureSharp, CurvatureOn, MinAngleSharpDeg);
        foreach (var wide in Scan(CurvatureOn, CurvatureOff, MinAngleWideDeg))
        {
            bool overlaps = found.Any(f => Overlap(f.S, f.E, wide.S, wide.E));
            if (!overlaps) found.Add(wide);
        }

        List<(int S, int E, bool Left, float Angle)> Scan(float on, float off, float minAngle)
        {
            var list = new List<(int S, int E, bool Left, float Angle)>();
            int scanned = 0;
            while (scanned < n)
            {
                int i = Wrap(s0 + scanned);
                if (MathF.Abs(k[i]) <= on) { scanned++; continue; }

                bool left = k[i] > 0;
                int s = scanned, e = scanned;
                while (s > 0 && Same(k[Wrap(s0 + s - 1)], left, off)) s--;
                while (e + 1 < n && Same(k[Wrap(s0 + e + 1)], left, off)) e++;

                float angle = 0;
                for (int j = s; j <= e; j++) angle += k[Wrap(s0 + j)] * SessionTrace.Step;
                float angleDeg = MathF.Abs(angle) * 180f / MathF.PI;
                if (angleDeg >= minAngle)
                    list.Add((Wrap(s0 + s), Wrap(s0 + e), left, angleDeg));
                scanned = e + 1;
            }
            return list;
        }

        bool Overlap(int s1, int e1, int s2, int e2)
        {
            // Op de lus: ligt een van de punten van het ene stuk in het andere?
            bool In(int x, int s, int e) => Wrap(x - s) <= Wrap(e - s);
            return In(s2, s1, e1) || In(e2, s1, e1) || In(s1, s2, e2) || In(e1, s2, e2);
        }

        if (found.Count < 2) return null;

        var map = new TrackCornerMap { TrackLength = trackLength };
        foreach (var (s, e, left, angle) in found)
        {
            int len = Wrap(e - s) + 1;
            float entrySpeed = lap.Speed[s];
            int minIdx = s;
            int maxKIdx = s;
            for (int j = 0; j < len; j++)
            {
                int idx = Wrap(s + j);
                if (lap.Speed[idx] < lap.Speed[minIdx]) minIdx = idx;
                if (MathF.Abs(k[idx]) > MathF.Abs(k[maxKIdx])) maxKIdx = idx;
            }

            // Top van de bocht: waar je het langzaamst gaat, maar alleen als je
            // echt snelheid verliest. In een vol-gas-bocht zegt de laagste snelheid
            // niets; daar is het het punt waar de bocht het scherpst is.
            bool slowsDown = entrySpeed > 0 && (entrySpeed - lap.Speed[minIdx]) / entrySpeed >= 0.04f;
            int apex = slowsDown ? minIdx : maxKIdx;

            float minKph = lap.Speed[minIdx] * 3.6f;
            map.Turns.Add(new TrackTurn
            {
                Start = s * SessionTrace.Step,
                End = e * SessionTrace.Step,
                Apex = apex * SessionTrace.Step,
                Left = left,
                AngleDeg = angle,
                MinSpeedKph = minKph,
                Kind = minKph < 80 && angle >= 100 ? TurnKind.Hairpin
                     : minKph < 110 ? TurnKind.Slow
                     : minKph < 170 ? TurnKind.Medium
                     : TurnKind.Fast,
            });
        }

        // Bocht 1 is de eerste na de lijn.
        map.Turns = map.Turns.OrderBy(t => t.Apex).ToList();
        for (int i = 0; i < map.Turns.Count; i++) map.Turns[i].Number = i + 1;

        map.PlaceSegments(lap);
        map.MarkGroups();
        return map;

        static bool Same(float value, bool left, float off) =>
            MathF.Abs(value) > off && (value > 0) == left;
    }

    /// <summary>Nergens onder 20 km/h (na de eerste meters) en geen pits of ongeldig.</summary>
    public static bool IsCleanReferenceLap(TraceWindow lap, int n) => WhyNotClean(lap, n) == null;

    /// <summary>
    /// Why a lap cannot be the reference for the map (for the log), or null when it can. The invalid flag of the first metres is
    /// not this lap's: a trace point takes the flags of the nearer frame, so the verdict on the lap before reaches up to half a
    /// frame past the line (3.5 m at 10 Hz and 250 km/h). Every lap after an invalid one was refused for it (the AC EVO weekend
    /// of 22 October: "invalid from 0 m" on clean laps). With <paramref name="allowInvalid"/> a lap the game called invalid
    /// (track limits) still counts: its corners are where they are.
    /// </summary>
    public static string? WhyNotClean(TraceWindow lap, int n, bool allowInvalid = false)
    {
        const int carriedOver = 5;   // points, 10 m
        for (int i = 0; i < Math.Min(n, lap.Count); i++)
        {
            if ((lap.Flags[i] & SessionTrace.FlagInPit) != 0) return $"in the pits at {i * SessionTrace.Step:F0} m";
            if (!allowInvalid && i >= carriedOver && (lap.Flags[i] & SessionTrace.FlagInvalidated) != 0) return $"invalid from {i * SessionTrace.Step:F0} m";
            if (i > 25 && lap.Speed[i] < 20f / 3.6f) return $"below 20 km/h at {i * SessionTrace.Step:F0} m";
        }
        return null;
    }

    /// <summary>
    /// Leg per bocht het begin van zijn tijdvak vast, uit hoe de referentieronde
    /// er aankomt: remmen, gas los, of vol gas.
    /// </summary>
    private void PlaceSegments(TraceWindow lap)
    {
        int n = (int)MathF.Floor(TrackLength / SessionTrace.Step);
        int Wrap(int i) => ((i % n) + n) % n;
        int Idx(float d) => Wrap((int)MathF.Round(d / SessionTrace.Step));

        for (int t = 0; t < Turns.Count; t++)
        {
            var turn = Turns[t];
            var prev = Turns[(t - 1 + Turns.Count) % Turns.Count];

            int from = Idx(prev.End);
            int span = Wrap(Idx(turn.End) - from);

            // Een nieuw rempunt: de rem moet eerst los zijn geweest. Remmen dat
            // doorloopt uit de vorige bocht is geen rempunt voor deze.
            int? brake = null;
            bool released = lap.Brake[from] < 0.05f;
            for (int j = 0; j <= span && brake == null; j++)
            {
                int i = Wrap(from + j);
                if (!released) { released = lap.Brake[i] < 0.05f; continue; }
                if (lap.Brake[i] >= 0.10f && Sustained(i)) brake = i;
            }

            // Gas los telt alleen als je eerst (bijna) vol gas gaf.
            int liftFrom = Wrap(Idx(turn.Start) - 50);
            if (Wrap(liftFrom - from) > span) liftFrom = from;
            int liftSpan = Wrap(Idx(turn.Apex) - liftFrom);
            int? lift = null;
            bool sawFull = false;
            float minThrottle = 1f;
            for (int j = 0; j <= liftSpan; j++)
            {
                int i = Wrap(liftFrom + j);
                minThrottle = Math.Min(minThrottle, lap.Throttle[i]);
                if (lap.Throttle[i] >= 0.90f) sawFull = true;
                else if (sawFull && lift == null && lap.Throttle[i] < 0.85f) lift = i;
            }

            turn.Braked = brake != null;
            turn.Lifted = brake == null && lift != null;
            turn.Linked = brake == null && lift == null && minThrottle < 0.60f;

            float entry = brake != null ? brake.Value * SessionTrace.Step - 50f
                        : lift != null ? lift.Value * SessionTrace.Step - 25f
                        : turn.Start - 20f;

            // Niet vóór de top van de vorige bocht: die heeft zijn eigen vak.
            float minStart = prev.Apex + 4f;
            if (Delta(minStart, entry) < 0) entry = minStart;
            turn.SegmentStart = Normalize(entry);

            bool Sustained(int i)
            {
                float sum = 0;
                for (int j = 0; j < 4; j++) sum += lap.Brake[Wrap(i + j)];
                return sum / 4f >= 0.10f;
            }
        }
    }

    /// <summary>
    /// Chicanes en bochtcombinaties: bochten die direct op elkaar volgen, de
    /// andere kant op, zonder eigen rempunt voor de tweede. Alleen als het
    /// langzaam genoeg is - Eau Rouge is geen chicane.
    /// </summary>
    private void MarkGroups()
    {
        for (int t = 0; t + 1 < Turns.Count; t++)
        {
            var a = Turns[t];
            var b = Turns[t + 1];
            float gap = Forward(a.End, b.Start);
            a.GroupedWithNext = gap < 60f && a.Left != b.Left && !b.Braked
                                && (a.Braked || a.Linked || a.MinSpeedKph < 160f);
        }
        AssignGroupParts();
    }

    /// <summary>Na laden uit JSON (daar staan de delen niet in) of na het groeperen.</summary>
    public void AssignGroupParts()
    {
        foreach (var t in Turns) { t.GroupPart = 0; t.GroupSize = 0; }
        for (int t = 0; t < Turns.Count; t++)
        {
            if (!Turns[t].GroupedWithNext || (t > 0 && Turns[t - 1].GroupedWithNext)) continue;
            int end = t;
            while (end + 1 < Turns.Count && Turns[end].GroupedWithNext) end++;
            for (int k = t; k <= end; k++)
            {
                Turns[k].GroupPart = k - t + 1;
                Turns[k].GroupSize = end - t + 1;
            }
        }
    }

    /// <summary>Forgets every corner name, so they can be found again.</summary>
    public void ClearNames()
    {
        foreach (var t in Turns) t.Name = null;
    }

    /// <summary>
    /// Echte bochtnamen van de server erbij zetten (naam + begin/eind in meters).
    ///
    /// Die afstanden horen bij een bepaalde versie van de baan en een bepaalde
    /// start/finish-lijn; ze kloppen lang niet altijd met wat het spel meet.
    /// Daarom alleen als het merendeel van de namen op een bocht valt - anders
    /// liever geen namen dan verkeerde. "Turn 9" en dergelijke slaan we over:
    /// dat is geen naam, en het nummer botst met onze eigen telling.
    /// </summary>
    /// <param name="exact">De namen liggen op de afstanden van dit spel zelf (met de hand geplaatst): niet verschuiven.</param>
    public int ApplyNames(IEnumerable<(string Name, float StartM, float EndM)> names, bool exact = false)
    {
        var real = names
            .Where(n => !string.IsNullOrWhiteSpace(n.Name)
                        && !System.Text.RegularExpressions.Regex.IsMatch(n.Name, @"^\s*(turn|t|bocht)\s*\d+\s*$",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .ToList();
        if (real.Count == 0 || Turns.Count == 0) return 0;

        // A list for a longer layout of the same circuit does not fit this one: its names would wrap round the lap onto the
        // wrong corners (Speedland's kart layout of 989 m, 9 October: a list up to 1190 m put "Final Turn" on turn 3 and
        // "Gravel Section" on turn 9). No name is better than a wrong one.
        if (!exact && TrackLength > 0 && real.Any(n => n.EndM > TrackLength * 1.05f)) return 0;

        var bestMatches = Match(real, 0);
        bool fits = exact || bestMatches.Count >= Math.Ceiling(real.Count * 0.6);

        // De lijst kan vanaf een andere start/finish-lijn tellen dan het spel (AMS2 Spa ligt 709 m verder dan de lijst van
        // de server: daar paste niets, dus Fred en Jack zeiden nooit "La Source"). Zoek dan de verschuiving waarbij de meeste
        // namen op een bocht vallen. Streng: een korte lijst past bij een verkeerde verschuiving ook vaak genoeg (Brands
        // Hatch: Paddock Hill Bend op de GP-lus), en een verkeerde naam is erger dan geen naam.
        if (!fits && real.Count >= 6)
        {
            for (float offset = 5f; offset < TrackLength; offset += 5f)
            {
                var m = Match(real, offset);
                if (m.Count > bestMatches.Count
                    || m.Count == bestMatches.Count && m.Sum(x => x.Dist) < bestMatches.Sum(x => x.Dist) - 1f)
                    bestMatches = m;
            }
            fits = bestMatches.Count >= Math.Ceiling(real.Count * 0.75) && bestMatches.Average(x => x.Dist) <= 25f;
        }
        if (!fits || bestMatches.Count == 0) return 0;

        // Eén naam per bocht: valt er meer dan een op dezelfde bocht, dan de dichtste.
        int applied = 0;
        foreach (var group in bestMatches.GroupBy(x => x.Turn))
        {
            var pick = group.OrderBy(x => x.Dist).First();
            if (pick.Turn.Name == null) { pick.Turn.Name = pick.Name; applied++; }
        }
        return applied;
    }

    /// <summary>Zo ver (m) mag het midden van een naam buiten de bocht liggen: de lijsten zijn niet op de meter.</summary>
    private const float NameReach = 60f;

    private List<(TrackTurn Turn, string Name, float Dist)> Match(List<(string Name, float StartM, float EndM)> names, float offset)
    {
        var matches = new List<(TrackTurn, string, float)>();
        foreach (var n in names)
        {
            float mid = Normalize((n.StartM + n.EndM) / 2f + offset);
            TrackTurn? best = null;
            float bestDist = float.MaxValue;
            foreach (var t in Turns)
            {
                // Binnen de bocht telt als raak; anders de afstand tot het dichtste eind.
                float into = Forward(t.Start, mid), span = Forward(t.Start, t.End);
                float dist = into <= span ? 0 : MathF.Min(Forward(t.End, mid), Forward(mid, t.Start));
                if (dist < bestDist) { bestDist = dist; best = t; }
            }
            if (best != null && bestDist <= NameReach) matches.Add((best, n.Name, bestDist));
        }
        return matches;
    }

    public float Normalize(float d)
    {
        float r = d % TrackLength;
        return r < 0 ? r + TrackLength : r;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static TrackCornerMap? FromJson(string json)
    {
        try
        {
            var map = JsonSerializer.Deserialize<TrackCornerMap>(json, JsonOptions);
            if (map == null || map.Version != CurrentVersion || map.Turns.Count < 2) return null;
            map.AssignGroupParts();
            return map;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static float WrapAngle(float a)
    {
        while (a > MathF.PI) a -= 2 * MathF.PI;
        while (a < -MathF.PI) a += 2 * MathF.PI;
        return a;
    }

    private static float Sq(float v) => v * v;
}
