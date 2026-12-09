using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Core.Setup;

/// <summary>Deel van de bocht: insturen (remmen), midden, uitkomen (gas).</summary>
public enum CornerPart { Entry, Mid, Exit }

/// <summary>
/// Wat Carlo over een stint verzamelt om er daarna setupadvies uit te halen.
///
/// Alleen op de baan en op snelheid, met de tijd als gewicht (een meetmoment
/// telt voor zo lang als het duurde). Wat het meet:
///  - bandentemperatuur binnen/midden/buiten per band (spanning, camber) en
///    voor tegen achter (balans);
///  - blokkeren en doorslippen uit de wielsnelheden: een wiel dat onder het
///    remmen veel langzamer draait dan de auto rijdt blokkeert, een achterwiel
///    dat onder vol gas veel sneller draait slipt door;
///  - tegensturen (overstuur) per deel van de bocht: stuur en draaiing van de
///    auto de verkeerde kant op ten opzichte van gewoon bochtenwerk. Welke kant
///    "gewoon" is leert hij uit de stint zelf, want dat verschilt per spel;
///  - rijhoogte (op de bodem), remtemperaturen per ronde, watertemperatuur,
///    de begrenzer in de hoogste versnelling;
///  - hoeveel van de ronde vol gas is: zegt of dit een baan voor weinig of
///    veel downforce is.
/// </summary>
public sealed class StintData
{
    public float Seconds { get; private set; }
    public int Laps { get; private set; }
    public float MaxSpeed { get; private set; }
    public float FullThrottleSeconds { get; private set; }

    // Banden
    private readonly double[] _tyre = new double[4], _inner = new double[4], _centre = new double[4], _outer = new double[4];
    private double _tyreWeight;

    // Remmen: hoogste temperatuur per ronde, per wiel
    private readonly float[] _lapPeak = new float[4];
    private readonly List<float[]> _lapPeaks = new();
    private int _lap = -1;

    // Rijhoogte: tijd op de bodem per as
    public float FrontLowSeconds { get; private set; }
    public float RearLowSeconds { get; private set; }
    public float FrontMinRide { get; private set; } = float.MaxValue;
    public float RearMinRide { get; private set; } = float.MaxValue;
    private const float LowRideCm = 0.3f;

    // Waar in de ronde de auto de grond raakt, per vak van 50 m, per as (seconden).
    private readonly Dictionary<int, float> _frontLowAt = new(), _rearLowAt = new();
    private const float SpotBucket = 50f;

    // Rijhoogte op snelheid, rechtuit: verandert die tussen twee stints, dan is er aan de auto gedraaid.
    private double _frontRideSum, _rearRideSum, _rideWeight;
    public float FrontRideAtSpeed => _rideWeight > 1 ? (float)(_frontRideSum / _rideWeight) : 0f;
    public float RearRideAtSpeed => _rideWeight > 1 ? (float)(_rearRideSum / _rideWeight) : 0f;

    // Motor
    public float WaterMax { get; private set; }
    private double _waterSum, _waterWeight;

    // Versnellingen
    public float LimiterTopGearSeconds { get; private set; }
    public int TopGearUsed { get; private set; }
    public int NumGears { get; private set; }
    public float TopGearMaxRpmFraction { get; private set; }

    // Wielsnelheden: wat is normaal (rechtuit, beetje gas)
    private double _kFront, _kRear;
    private int _kCount;
    public float BrakingSeconds { get; private set; }
    public float FrontLockSeconds { get; private set; }
    public float RearLockSeconds { get; private set; }
    public float PowerSeconds { get; private set; }
    public float WheelspinSeconds { get; private set; }

    // Tegensturen: tijd met stuur en draaiing gelijk / tegengesteld, per deel en snelheid
    private readonly float[,] _same = new float[3, 2], _opposite = new float[3, 2], _corner = new float[3, 2];
    private float _mismatchRun;

    // Omstandigheden
    private double _rainSum, _trackSum, _condWeight;

    // Laatste standen uit de telemetrie
    public float BrakeBias { get; private set; }
    public float WingFront { get; private set; }
    public float WingRear { get; private set; }
    public int Tc { get; private set; } = -1;
    public int Abs { get; private set; } = -1;

    private float _lastTime = float.NaN;

    /// <summary>The car's grip lap by lap (corners by speed, braking), from the second lap of the stint: to compare stints.</summary>
    public GripEnvelope Grip { get; } = new();

    /// <summary>Slip angle, load and camber per wheel where the game gives them, for the camber and balance advice to come.</summary>
    public TyreGripStats Tyres { get; } = new();

    public void Add(EngineerSample s)
    {
        float dt = float.IsNaN(_lastTime) ? 0f : Math.Clamp(s.Time - _lastTime, 0f, 0.25f);
        _lastTime = s.Time;
        if (!s.InCar || s.Pit != PitPhase.None || s.Speed < 8f) return;

        // Rondes tellen en de piek van de vorige ronde opslaan.
        if (_lap != s.LapsCompleted)
        {
            if (_lap >= 0 && _lapPeak.Any(p => p > 0)) { _lapPeaks.Add((float[])_lapPeak.Clone()); Laps++; }
            Array.Clear(_lapPeak);
            _lap = s.LapsCompleted;
        }
        if (dt <= 0f) return;

        Seconds += dt;
        MaxSpeed = MathF.Max(MaxSpeed, s.Speed);
        if (s.Throttle > 0.95f) FullThrottleSeconds += dt;

        BrakeBias = s.BrakeBias; WingFront = s.WingFront; WingRear = s.WingRear; Tc = s.Tc; Abs = s.Abs;
        _rainSum += s.Rain * dt; _trackSum += s.TrackTemp * dt; _condWeight += dt;

        // Bandentemperaturen pas na de eerste ronde van de stint: de uitloop met koude banden trok het gemiddelde naar
        // 75 graden terwijl ze daarna op 90 liepen.
        if (Laps >= 1) AddTyres(s, dt);
        if (Laps >= 1) Grip.Add(s.LapsCompleted, s.Speed, s.LateralAccel, s.LongitudinalAccel, s.Brake);
        if (Laps >= 1) Tyres.Add(s.TyreSlipAngle, s.TyreLoad, s.TyreCamber, s.LateralAccel, s.Steering, s.Throttle, s.Brake, dt);
        for (int w = 0; w < 4; w++) _lapPeak[w] = MathF.Max(_lapPeak[w], s.BrakeTemp[w]);
        AddRideHeight(s, dt);
        AddEngine(s, dt);
        AddWheelSpeeds(s, dt);
        AddCornering(s, dt);
    }

    private void AddTyres(EngineerSample s, float dt)
    {
        if (s.TyreTemp.All(t => t <= 1f)) return;
        for (int w = 0; w < 4; w++)
        {
            // Links/rechts is die van de auto. Bij de linkerbanden is rechts de binnenkant.
            bool leftWheel = w is 0 or 2;
            float inner = leftWheel ? s.TyreTempRight[w] : s.TyreTempLeft[w];
            float outer = leftWheel ? s.TyreTempLeft[w] : s.TyreTempRight[w];
            _tyre[w] += s.TyreTemp[w] * dt;
            _inner[w] += inner * dt;
            _centre[w] += s.TyreTempCentre[w] * dt;
            _outer[w] += outer * dt;
        }
        _tyreWeight += dt;
    }

    private void AddRideHeight(EngineerSample s, float dt)
    {
        var rh = s.RideHeight;
        if (rh[0] + rh[1] + rh[2] + rh[3] <= 0.01f) return;   // spel geeft het niet
        FrontMinRide = MathF.Min(FrontMinRide, MathF.Min(rh[0], rh[1]));
        RearMinRide = MathF.Min(RearMinRide, MathF.Min(rh[2], rh[3]));
        int bucket = s.TrackLength > 0 ? (int)(s.LapDistance / SpotBucket) : -1;
        if (MathF.Min(rh[0], rh[1]) < LowRideCm)
        {
            FrontLowSeconds += dt;
            if (bucket >= 0) _frontLowAt[bucket] = _frontLowAt.GetValueOrDefault(bucket) + dt;
        }
        if (MathF.Min(rh[2], rh[3]) < LowRideCm)
        {
            RearLowSeconds += dt;
            if (bucket >= 0) _rearLowAt[bucket] = _rearLowAt.GetValueOrDefault(bucket) + dt;
        }
        if (s.Speed > 42f && MathF.Abs(s.Steering) < 0.03f && s.Brake < 0.05f)
        {
            _frontRideSum += (rh[0] + rh[1]) / 2 * dt;
            _rearRideSum += (rh[2] + rh[3]) / 2 * dt;
            _rideWeight += dt;
        }
    }

    /// <summary>Zelfde, met hoeveel seconden (over de stint) het op elke plek gebeurde.</summary>
    public List<(float Center, float Seconds)> LowSpotTimes(Axle axle)
    {
        var at = axle == Axle.Front ? _frontLowAt : _rearLowAt;
        float minPerSpot = 0.05f * Math.Max(1, Laps);
        var spots = new List<(float Center, float Seconds)>();
        foreach (var b in at.Keys.OrderBy(k => k))
        {
            if (at[b] < minPerSpot * 0.5f) continue;
            if (spots.Count > 0 && b * SpotBucket - spots[^1].Center <= 1.5f * SpotBucket)
            {
                var last = spots[^1];
                float sec = last.Seconds + at[b];
                spots[^1] = ((last.Center * last.Seconds + (b + 0.5f) * SpotBucket * at[b]) / sec, sec);
            }
            else spots.Add(((b + 0.5f) * SpotBucket, at[b]));
        }
        return spots.Where(x => x.Seconds >= minPerSpot).OrderByDescending(x => x.Seconds).ToList();
    }

    private void AddEngine(EngineerSample s, float dt)
    {
        if (s.WaterTemp > 1f)
        {
            WaterMax = MathF.Max(WaterMax, s.WaterTemp);
            _waterSum += s.WaterTemp * dt; _waterWeight += dt;
        }
        // Alleen echte versnellingen: een losse meetfout ("versnelling 36") telt niet.
        if (s.NumGears <= 0 || s.MaxRpm <= 0 || s.Gear < 1 || s.Gear > s.NumGears) return;
        NumGears = s.NumGears;
        TopGearUsed = Math.Max(TopGearUsed, s.Gear);
        if (s.Gear == s.NumGears)
        {
            TopGearMaxRpmFraction = MathF.Max(TopGearMaxRpmFraction, s.Rpm / s.MaxRpm);
            if (s.Rpm >= 0.985f * s.MaxRpm && s.Throttle > 0.9f) LimiterTopGearSeconds += dt;
        }
    }

    private void AddWheelSpeeds(EngineerSample s, float dt)
    {
        var r = s.TyreRps;
        if (r[0] == 0 && r[2] == 0) return;
        float v = s.Speed;

        // Rechtuit, zonder remmen, met een beetje gas: zo draait een wiel normaal.
        if (s.Brake < 0.01f && s.Throttle is > 0.15f and < 0.85f && MathF.Abs(s.Steering) < 0.03f && v > 20f)
        {
            _kFront += (MathF.Abs(r[0]) + MathF.Abs(r[1])) / 2 / v;
            _kRear += (MathF.Abs(r[2]) + MathF.Abs(r[3])) / 2 / v;
            _kCount++;
        }
        if (_kCount < 40 || v < 15f) return;
        double kf = _kFront / _kCount, kr = _kRear / _kCount;

        if (s.Brake > 0.3f)
        {
            BrakingSeconds += dt;
            if (MathF.Min(MathF.Abs(r[0]), MathF.Abs(r[1])) / v < 0.8 * kf) FrontLockSeconds += dt;
            if (MathF.Min(MathF.Abs(r[2]), MathF.Abs(r[3])) / v < 0.8 * kr) RearLockSeconds += dt;
        }
        else if (s.Throttle > 0.7f && s.Gear >= 1)
        {
            PowerSeconds += dt;
            if (MathF.Max(MathF.Abs(r[2]), MathF.Abs(r[3])) / v > 1.10 * kr) WheelspinSeconds += dt;
        }
    }

    private void AddCornering(EngineerSample s, float dt)
    {
        if (s.Speed < 15f || (MathF.Abs(s.LateralAccel) < 4f && MathF.Abs(s.YawRate) < 0.1f))
        {
            _mismatchRun = 0; _matchRun = 0;
            return;
        }

        int part = s.Brake > 0.1f ? 0 : s.Throttle > 0.5f ? 2 : 1;
        int band = s.Speed * 3.6f > 140f ? 1 : 0;
        _corner[part, band] += dt;

        if (MathF.Abs(s.Steering) < 0.03f || MathF.Abs(s.YawRate) < 0.25f) { _mismatchRun = 0; _matchRun = 0; return; }
        bool same = (s.Steering > 0) == (s.YawRate > 0);

        // Een wissel van links naar rechts (chicane) geeft heel even een verkeerde
        // kant; tegensturen houdt aan. Pas na 0,2 s telt het mee - voor beide
        // kanten, want welke kant "gewoon" is verschilt per spel.
        if (same) { _mismatchRun += dt; _matchRun = 0; if (_mismatchRun >= 0.2f) _same[part, band] += dt; }
        else { _matchRun += dt; _mismatchRun = 0; if (_matchRun >= 0.2f) _opposite[part, band] += dt; }
    }

    private float _matchRun;

    // ── Uitkomsten ──

    public bool HasTyres => _tyreWeight > 5;
    public float TyreAvg(int w) => (float)(_tyre[w] / Math.Max(_tyreWeight, 1e-6));
    public float Inner(int w) => (float)(_inner[w] / Math.Max(_tyreWeight, 1e-6));
    public float Centre(int w) => (float)(_centre[w] / Math.Max(_tyreWeight, 1e-6));
    public float Outer(int w) => (float)(_outer[w] / Math.Max(_tyreWeight, 1e-6));

    /// <summary>
    /// The tread is one temperature across every tyre, all stint long: the game gives no real profile, so the pressures and the
    /// camber cannot be read from it. Assetto Corsa EVO has inner, centre and outer within 0.6 °C at every wheel over the whole
    /// Spa weekend (22 October 2026), and Carlo asked for more negative camber after every stint.
    /// </summary>
    public bool FlatTread => HasTyres && Enumerable.Range(0, 4).All(w =>
        MathF.Abs(Inner(w) - Outer(w)) < FlatTreadDegrees && MathF.Abs(Centre(w) - (Inner(w) + Outer(w)) / 2) < FlatTreadDegrees);

    public const float FlatTreadDegrees = 1f;

    /// <summary>Gemiddelde van de hoogste remtemperatuur per ronde.</summary>
    public float BrakePeak(int w) => _lapPeaks.Count == 0 ? 0f : _lapPeaks.Average(p => p[w]);
    public int BrakeLaps => _lapPeaks.Count;

    public float WaterAvg => _waterWeight > 0 ? (float)(_waterSum / _waterWeight) : 0f;
    public float RainAvg => _condWeight > 0 ? (float)(_rainSum / _condWeight) : 0f;
    public float FullThrottleFraction => Seconds > 0 ? FullThrottleSeconds / Seconds : 0f;
    public bool WheelSpeedsKnown => _kCount >= 40;

    /// <summary>
    /// Deel van de bochtentijd dat er tegengestuurd werd, per deel van de bocht
    /// (en optioneel alleen snelle of langzame bochten). "Gewoon" is de kant
    /// die het meest voorkomt; de andere is tegensturen.
    /// </summary>
    public float CountersteerShare(CornerPart part, bool? fast = null)
    {
        // Welke kant is normaal? Over de hele stint bekeken.
        float allSame = 0, allOpp = 0;
        for (int p = 0; p < 3; p++) for (int b = 0; b < 2; b++) { allSame += _same[p, b]; allOpp += _opposite[p, b]; }
        if (allSame + allOpp < 5f) return 0f;
        bool normalIsOpposite = allOpp >= allSame;

        float minority = 0, corner = 0;
        for (int b = 0; b < 2; b++)
        {
            if (fast.HasValue && (b == 1) != fast.Value) continue;
            minority += normalIsOpposite ? _same[(int)part, b] : _opposite[(int)part, b];
            corner += _corner[(int)part, b];
        }
        return corner > 2f ? minority / corner : 0f;
    }

    public float CornerSeconds(CornerPart part) => _corner[(int)part, 0] + _corner[(int)part, 1];
    public float FastCornerShare
    {
        get
        {
            float fast = 0, all = 0;
            for (int p = 0; p < 3; p++) { fast += _corner[p, 1]; all += _corner[p, 0] + _corner[p, 1]; }
            return all > 0 ? fast / all : 0f;
        }
    }
}
