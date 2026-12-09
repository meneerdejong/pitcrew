namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Eén meetmoment zoals de bochtcoach het nodig heeft. Uit de live telemetrie
/// of uit een rij van de lokale database - dezelfde velden, zodat een opgenomen
/// sessie precies zo door de coach gaat als een live sessie.
/// </summary>
public readonly record struct CoachSample(
    float LapDistance,
    float LapTime,
    float Speed,        // m/s
    float Throttle,     // 0..1
    float Brake,        // 0..1
    float Steering,     // -1..1
    int Gear,
    float X,
    float Z,
    bool LapInvalidated,
    bool InPit,
    bool Traffic = false,        // another car within about a second: its line and pace, not yours
    bool OffTrack = false,       // two wheels on grass or gravel (TrackSurface)
    bool Wide = false,           // all four wheels beyond the edge of the track
    bool Yellow = false,         // a yellow flag: the driver has to slow down
    bool TrafficAhead = false,   // a car close in front: no countdown to a brake point you cannot use
    float LatAccel = float.NaN,  // m/s², across the car (the sign does not matter here); NaN: not given
    float LonAccel = float.NaN,  // m/s², along the car, positive braking (AMS2's local z); NaN: not given
    // m/s², up through the car's roof, without gravity (0 on a flat straight in every game that gives it; measured on the
    // archive, 10 November 2026): positive in a compression and on a banking, where the tyres carry more than the car's
    // weight and hold more; negative over a crest. NaN: not given.
    float VertAccel = float.NaN);

/// <summary>
/// De hele sessie als één doorlopend spoor over de afstand, niet per ronde.
///
/// Waarom doorlopend: een bocht houdt zich niet aan de start/finish-lijn. Het
/// rempunt voor bocht 1 ligt vaak vóór de lijn, dus in de vorige ronde. Hier
/// telt de afstand door ("uitgerolde" afstand u = ronde × baanlengte + afstand
/// in de ronde), zodat elke bocht één stuk spoor is met de juiste tijd erbij.
///
/// Het spoor ligt op een vast raster van <see cref="Step"/> meter: dan zijn twee
/// doorkomsten van dezelfde bocht punt voor punt te vergelijken, ongeacht met
/// welke frequentie het spel de telemetrie gaf.
///
/// De tijd komt uit de rondetijd van het spel, niet uit de klok van de pc: een
/// pauze in het spel telt dan niet mee. Waar de rondetijd bij de lijn op nul
/// springt, wordt het stukje overbrugd met afstand gedeeld door snelheid.
///
/// Een sprong in de afstand (terug naar de pits, teleport) of een gat van
/// seconden in de data breekt het spoor in blokken. Een bocht telt alleen als
/// hij helemaal binnen één blok valt.
/// </summary>
public sealed class SessionTrace
{
    public const float Step = 2f;

    /// <summary>Verder dan dit per meetmoment kan geen auto; het is een sprong.</summary>
    private const float MaxJumpMeters = 80f;

    /// <summary>Langer dan dit zonder data en het spoor is niet meer te vertrouwen.</summary>
    private const float MaxGapSeconds = 5f;

    public const byte FlagInvalidated = 1;
    public const byte FlagInPit = 2;
    public const byte FlagTraffic = 4;
    public const byte FlagOffTrack = 8;
    public const byte FlagWide = 16;
    public const byte FlagYellow = 32;
    /// <summary>A car close in front (CoachSample.TrafficAhead): its tow or its braking may have made the run.</summary>
    public const byte FlagTow = 64;

    public float TrackLength { get; }

    private readonly List<Block> _blocks = new();
    private bool _hasPrevious;
    private float _prevDistance;
    private float _prevLapTime;
    private int _lapIndex;
    private float _sessionTime;

    // Het laatst vastgelegde punt: het raster wordt tussen dit punt en het volgende ingevuld.
    private bool _hasRecorded;
    private float _lastU;
    private Point _last;

    public SessionTrace(float trackLength)
    {
        TrackLength = trackLength;
    }

    /// <summary>Uitgerolde afstand van het laatst vastgelegde punt, of NaN.</summary>
    public float LatestU => _hasRecorded ? _lastU : float.NaN;

    /// <summary>Sessietijd (s) van het laatste meetmoment.</summary>
    public float LatestTime => _sessionTime;

    /// <summary>Hoeveelste ronde het spoor nu is (0 = de eerste die we zagen).</summary>
    public int LapIndex => _lapIndex;

    public void Add(in CoachSample s)
    {
        if (TrackLength < 100f) return;
        // A negative lap time is no time: RaceRoom gives -1 for the rest of a lap once it is invalid (track limits). Those
        // samples are still the driving, so they stay in the trace with the time bridged as below; dropping them broke the
        // trace at every invalid lap, and no lap was whole for the corner map (Imola, 28 October: 7 of 11 laps invalid).
        if (s.LapDistance < -10f || s.LapDistance > TrackLength + 10f) return;

        float distance = Math.Clamp(s.LapDistance, 0f, TrackLength);

        if (!_hasPrevious)
        {
            _hasPrevious = true;
            _prevDistance = distance;
            _prevLapTime = s.LapTime;
            Record(distance, s, newBlock: true);
            return;
        }

        // Rondeteller: de afstand springt van bijna-rond naar bijna-nul.
        float delta = distance - _prevDistance;
        if (delta < -TrackLength / 2f) { _lapIndex++; delta += TrackLength; }
        else if (delta > TrackLength / 2f) { _lapIndex--; delta -= TrackLength; }

        // Tijd: gewoon het verschil in rondetijd, behalve waar die op nul sprong of onbekend is.
        float dt = s.LapTime - _prevLapTime;
        if (dt < -1f || s.LapTime < 0f || _prevLapTime < 0f)
        {
            float speed = Math.Max(1f, (s.Speed + _last.Speed) / 2f);
            dt = Math.Max(0f, delta) / speed;
        }

        bool jump = Math.Abs(delta) > MaxJumpMeters || dt > MaxGapSeconds;

        // Na een sprong (teleport naar de pits en weer eruit) mag de uitgerolde
        // afstand niet terug in de tijd: dan zou een oud blok voor een nieuw
        // stuk baan aangezien worden. Een ronde erbij tellen tot we voorbij zijn.
        if (jump && _hasRecorded)
            while (_lapIndex * TrackLength + distance <= _lastU + 1f) _lapIndex++;

        _prevDistance = distance;
        _prevLapTime = s.LapTime;

        if (dt > 0f && !jump) _sessionTime += dt;

        Record(distance, s, newBlock: jump);
    }

    private void Record(float distance, in CoachSample s, bool newBlock)
    {
        float u = _lapIndex * TrackLength + distance;
        var p = new Point(_sessionTime, s.Speed, s.Throttle, s.Brake, s.Steering, s.Gear,
            s.X, s.Z, (byte)((s.LapInvalidated ? FlagInvalidated : 0) | (s.InPit ? FlagInPit : 0) | (s.Traffic ? FlagTraffic : 0)
                             | (s.OffTrack ? FlagOffTrack : 0) | (s.Wide ? FlagWide : 0) | (s.Yellow ? FlagYellow : 0)
                             | (s.TrafficAhead ? FlagTow : 0)), s.LatAccel, s.LonAccel, s.VertAccel);

        if (newBlock || !_hasRecorded || _blocks.Count == 0)
        {
            var block = new Block((int)MathF.Ceiling(u / Step));
            _blocks.Add(block);
            if (block.StartK * Step - u < 0.001f) block.Add(p);
            _hasRecorded = true;
            _lastU = u;
            _last = p;
            return;
        }

        // Stilstaan of achteruit (spin): niet vastleggen tot we weer verder zijn.
        if (u <= _lastU + 0.05f) return;

        var current = _blocks[^1];
        int kFrom = current.StartK + current.Count;
        int kTo = (int)MathF.Floor(u / Step);
        for (int k = kFrom; k <= kTo; k++)
        {
            float gu = k * Step;
            float f = (gu - _lastU) / (u - _lastU);
            current.Add(Point.Lerp(_last, p, Math.Clamp(f, 0f, 1f)));
        }

        _lastU = u;
        _last = p;
    }

    /// <summary>
    /// Het stuk spoor van u0 tot u1, als het helemaal in één blok ligt.
    /// </summary>
    public bool TryGetWindow(float u0, float u1, out TraceWindow window)
    {
        window = default!;
        if (u1 <= u0) return false;
        int k0 = (int)MathF.Floor(u0 / Step);
        int k1 = (int)MathF.Ceiling(u1 / Step);
        foreach (var b in _blocks)
        {
            if (k0 >= b.StartK && k1 < b.StartK + b.Count)
            {
                window = b.Slice(k0, k1);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Komt de vlag ergens voor tussen u0 en u1, in welk blok dan ook? Ook
    /// waar het spoor onderbroken is (terug naar de pits en weer eruit).
    /// </summary>
    public bool AnyFlag(float u0, float u1, byte flag)
    {
        int k0 = (int)MathF.Floor(u0 / Step);
        int k1 = (int)MathF.Ceiling(u1 / Step);
        foreach (var b in _blocks)
        {
            int from = Math.Max(k0, b.StartK);
            int to = Math.Min(k1, b.StartK + b.Count - 1);
            for (int k = from; k <= to; k++)
                if ((b.FlagsAt(k) & flag) != 0) return true;
        }
        return false;
    }

    /// <summary>Oude stukken weggooien; runs die we willen bewaren hebben hun eigen kopie.</summary>
    public void TrimBefore(float u)
    {
        int k = (int)MathF.Floor(u / Step);
        if (_blocks.Count == 0) return;
        var current = _blocks[^1];
        _blocks.RemoveAll(b => b != current && b.StartK + b.Count <= k);
    }

    internal readonly record struct Point(float Time, float Speed, float Throttle, float Brake,
        float Steering, int Gear, float X, float Z, byte Flags, float LatAccel = float.NaN, float LonAccel = float.NaN,
        float VertAccel = float.NaN)
    {
        public static Point Lerp(in Point a, in Point b, float f) => new(
            a.Time + (b.Time - a.Time) * f,
            a.Speed + (b.Speed - a.Speed) * f,
            a.Throttle + (b.Throttle - a.Throttle) * f,
            a.Brake + (b.Brake - a.Brake) * f,
            a.Steering + (b.Steering - a.Steering) * f,
            f < 0.5f ? a.Gear : b.Gear,
            a.X + (b.X - a.X) * f,
            a.Z + (b.Z - a.Z) * f,
            f < 0.5f ? a.Flags : b.Flags,
            a.LatAccel + (b.LatAccel - a.LatAccel) * f,
            a.LonAccel + (b.LonAccel - a.LonAccel) * f,
            a.VertAccel + (b.VertAccel - a.VertAccel) * f);
    }

    private sealed class Block
    {
        public readonly int StartK;
        private readonly List<Point> _points = new();

        public Block(int startK) { StartK = startK; }
        public int Count => _points.Count;
        public void Add(in Point p) => _points.Add(p);
        public byte FlagsAt(int k) => _points[k - StartK].Flags;

        public TraceWindow Slice(int k0, int k1)
        {
            int n = k1 - k0 + 1;
            var w = new TraceWindow(k0 * Step, n);
            for (int i = 0; i < n; i++)
            {
                var p = _points[k0 - StartK + i];
                w.Time[i] = p.Time;
                w.Speed[i] = p.Speed;
                w.Throttle[i] = p.Throttle;
                w.Brake[i] = p.Brake;
                w.Steering[i] = p.Steering;
                w.Gear[i] = p.Gear;
                w.X[i] = p.X;
                w.Z[i] = p.Z;
                w.Flags[i] = p.Flags;
                w.LatAccel[i] = p.LatAccel;
                w.LonAccel[i] = p.LonAccel;
                w.VertAccel[i] = p.VertAccel;
            }
            return w;
        }
    }
}

/// <summary>
/// Een stuk spoor op het vaste raster, vanaf uitgerolde afstand <see cref="StartU"/>.
/// Een eigen kopie: blijft geldig als het sessiespoor later ingekort wordt.
/// </summary>
public sealed class TraceWindow
{
    public float StartU { get; }
    public int Count { get; }
    public float[] Time { get; }
    public float[] Speed { get; }
    public float[] Throttle { get; }
    public float[] Brake { get; }
    public float[] Steering { get; }
    public int[] Gear { get; }
    public float[] X { get; }
    public float[] Z { get; }
    public byte[] Flags { get; }
    /// <summary>m/s² across the car (either sign) and along it (positive braking); NaN where the game gave none.</summary>
    public float[] LatAccel { get; }
    public float[] LonAccel { get; }
    /// <summary>m/s² up through the car without gravity (CoachSample.VertAccel); NaN where the game gave none.</summary>
    public float[] VertAccel { get; }

    public TraceWindow(float startU, int count)
    {
        StartU = startU;
        Count = count;
        Time = new float[count];
        Speed = new float[count];
        Throttle = new float[count];
        Brake = new float[count];
        Steering = new float[count];
        Gear = new int[count];
        X = new float[count];
        Z = new float[count];
        Flags = new byte[count];
        LatAccel = new float[count];
        LonAccel = new float[count];
        VertAccel = new float[count];
        Array.Fill(LatAccel, float.NaN);
        Array.Fill(LonAccel, float.NaN);
        Array.Fill(VertAccel, float.NaN);
    }

    public float EndU => StartU + (Count - 1) * SessionTrace.Step;

    public float UAt(int i) => StartU + i * SessionTrace.Step;

    /// <summary>Rasterindex bij afstand u, begrensd tot het venster.</summary>
    public int IndexAt(float u) =>
        Math.Clamp((int)MathF.Round((u - StartU) / SessionTrace.Step), 0, Count - 1);

    public bool Contains(float u) => u >= StartU - 0.01f && u <= EndU + 0.01f;

    /// <summary>Tijd op afstand u, lineair tussen de rasterpunten.</summary>
    public float TimeAt(float u)
    {
        float f = (u - StartU) / SessionTrace.Step;
        int i = Math.Clamp((int)MathF.Floor(f), 0, Count - 2);
        float frac = Math.Clamp(f - i, 0f, 1f);
        return Time[i] + (Time[i + 1] - Time[i]) * frac;
    }

    public bool HasPositions
    {
        get
        {
            for (int i = 0; i < Count; i += 10)
                if (X[i] != 0f || Z[i] != 0f) return true;
            return false;
        }
    }
}
