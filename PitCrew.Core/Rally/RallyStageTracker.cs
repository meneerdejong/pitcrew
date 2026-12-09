using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.Rally;

/// <summary>Hoe de auto erbij staat, zoals de rally-HUD het laat zien.</summary>
public enum CarCondition { Good, Damaged, Critical }

/// <summary>Waar de ergste schade zit.</summary>
public enum ConditionArea { None, Body, Suspension, Tyre, Wheel, Engine }

/// <summary>
/// Eén frame voor de rally-telling. Games die zelf een proef timen (DiRT Rally 2.0, Richard Burns
/// Rally) geven tijd, afstand en lengte; BeamNG niet (NaN), dan timet de telling zelf: van
/// wegrijden tot stilstaan.
/// </summary>
/// <param name="Dt">Seconden sinds het vorige frame.</param>
/// <param name="StageTime">Proeftijd volgens de game (s), NaN als de game geen proef timet.</param>
/// <param name="StageDistance">Afgelegd op de proef (m), NaN als onbekend.</param>
/// <param name="StageLength">Lengte van de proef (m), NaN als onbekend.</param>
/// <param name="GameFinished">De game zegt dat de proef uitgereden is.</param>
/// <param name="FinishTime">De eindtijd volgens de game (s), NaN als die er (nog) niet is.</param>
/// <param name="Recoveries">Keren dat de game de auto op de weg terugzette deze proef (BeamNG), anders 0.</param>
public readonly record struct RallyFrame(
    float Dt,
    float SpeedKmh,
    float StageTime,
    float StageDistance,
    float StageLength,
    bool GameFinished,
    float FinishTime,
    float CollisionMagnitude,
    CarCondition Condition,
    ConditionArea ConditionArea,
    int Recoveries = 0);

/// <summary>De beste eerdere run op dezelfde proef: tussentijden per kilometer en de eindtijd.</summary>
public sealed record RallyReference(IReadOnlyList<float> Splits, float FinishTime, float Length);

/// <summary>
/// Houdt een rallyproef bij: tijd, afstand, tussentijden (elke kilometer) met het verschil met de
/// beste eerdere run op die proef, klappen en de staat van de auto. Los van game en HUD.
/// </summary>
public sealed class RallyStageTracker
{
    public enum State { Waiting, Running, Finished }

    /// <summary>Om de zoveel meter een tussentijd.</summary>
    public const float SplitDistance = 1000f;
    public const float LaunchSpeedKmh = 5f;
    public const float StandstillKmh = 2f;
    /// <summary>Zelf getimed (BeamNG): zo lang stilstaan na de finish is het einde van de proef.</summary>
    public const float FinishStopSeconds = 6f;
    /// <summary>Zelf getimed: korter dan dit is geen proef, maar even rijden.</summary>
    public const float MinStageMeters = 300f;

    /// <summary>Klap vanaf deze grootte (LastCollisionMagnitude) telt mee.</summary>
    public float CollisionThreshold { get; set; } = 500f;

    /// <summary>
    /// Vertraging waarboven het een klap is (m/s²), ook zonder botsingswaarde: DiRT Rally 2.0 en
    /// Richard Burns Rally melden geen botsingen. Remmen haalt nooit 4,5 g.
    /// </summary>
    public const float ImpactDeceleration = 45f;
    private const float ImpactMinSpeedKmh = 25f;

    /// <summary>Zo lang stil midden op de proef is een uitstapje (van de weg, gespind).</summary>
    public const float OffStopSeconds = 3f;
    private const float OffMinDistance = 100f;
    /// <summary>Na het terugzetten door de game is weer wegrijden geen apart uitstapje.</summary>
    public const float AfterRecoverySeconds = 15f;

    public State Phase { get; private set; } = State.Waiting;
    /// <summary>Tijdt de game de proef zelf?</summary>
    public bool GameTimed { get; private set; }
    public float Time { get; private set; }
    public float Distance { get; private set; }
    public float Length { get; private set; } = float.NaN;
    /// <summary>Deel van de proef dat gereden is (0..1), NaN zonder lengte.</summary>
    public float Progress => float.IsNaN(Length) || Length <= 0 ? float.NaN : Math.Clamp(Distance / Length, 0f, 1f);
    public IReadOnlyList<float> Splits => _splits;
    /// <summary>Verschil bij de laatste tussentijd met de referentie (s, + = langzamer), NaN zonder.</summary>
    public float LastSplitDelta { get; private set; } = float.NaN;
    /// <summary>Verschil nu met de referentie op dezelfde afstand (s), NaN zonder.</summary>
    public float LiveDelta { get; private set; } = float.NaN;
    public CarCondition Condition { get; private set; }
    public ConditionArea ConditionArea { get; private set; }
    public RallyReference? Reference { get; set; }
    public RallyStageStats Stats { get; private set; } = new();

    public event EventHandler<RallyEvent>? Event;

    private readonly List<float> _splits = new();
    private float _stoppedTime;
    // Stil midden op de proef (s), voor het uitstapje.
    private float _offStopped;
    // Terugzetten door de game: de stand van de teller (-1: nog geen), en de proeftijd van de laatste keer.
    private int _recoveries = -1;
    private float _recoveredAt = float.NaN;
    /// <summary>Proeftijd van de laatste klap (s), NaN zonder.</summary>
    public float LastHitTime { get; private set; } = float.NaN;
    private float _lastCollision = float.NaN;
    private float _lastGameTime = float.NaN;
    private float _lastSpeed = float.NaN;
    // Net gestart: bij het eerste frame kijken of de proef al onderweg was (app later gestart,
    // modus later gekozen). De kilometers die al voorbij zijn hebben dan geen tussentijd.
    private bool _checkLateStart;
    private bool _startedLate;

    public void Reset()
    {
        Phase = State.Waiting;
        GameTimed = false;
        ClearStage();
        _lastCollision = float.NaN;
        _lastGameTime = float.NaN;
        _lastSpeed = float.NaN;
        Condition = CarCondition.Good;
        ConditionArea = ConditionArea.None;
    }

    public void Update(RallyFrame f)
    {
        if (f.Dt <= 0 || f.Dt > 1f) return;
        TrackCondition(f);
        bool hit = !float.IsNaN(_lastCollision) && f.CollisionMagnitude >= CollisionThreshold
                   && MathF.Abs(f.CollisionMagnitude - _lastCollision) > 0.001f;
        _lastCollision = f.CollisionMagnitude;
        if (!float.IsNaN(_lastSpeed) && _lastSpeed >= ImpactMinSpeedKmh
            && (_lastSpeed - f.SpeedKmh) / 3.6f / f.Dt > ImpactDeceleration)
            hit = true;
        _lastSpeed = f.SpeedKmh;

        // Een herstart zet de snelheid ook in één frame op nul: dat is geen klap op de nieuwe proef.
        var stage = Stats;
        if (!float.IsNaN(f.StageTime)) UpdateGameTimed(f);
        else UpdateSelfTimed(f);

        if (Phase == State.Running)
        {
            if (!float.IsNaN(f.StageLength) && f.StageLength > 0) Length = f.StageLength;
            // Eén klap geeft vaak twee frames met een grote vertraging (30-09: 18,2 en 18,5 s): één klap.
            if (hit && ReferenceEquals(stage, Stats) && !(Time - LastHitTime < 1f))
            {
                Stats.Hits++;
                LastHitTime = Time;
                Raise(new RallyEvent(RallyEventKind.Hit, Time, Stats.Hits));
            }
            Stats.TopSpeedKmh = MathF.Max(Stats.TopSpeedKmh, f.SpeedKmh);
            TrackRecovery(f);
            TrackOff(f);
            TrackSplits();
            LiveDelta = ReferenceTimeAt(Distance) is var reference && !float.IsNaN(reference) ? Time - reference : float.NaN;
        }
    }

    // ─── de game timet ────────────────────────────────────────────────────

    private void UpdateGameTimed(RallyFrame f)
    {
        GameTimed = true;
        float time = f.StageTime;
        bool restarted = !float.IsNaN(_lastGameTime) && time < _lastGameTime - 1f;
        _lastGameTime = time;

        switch (Phase)
        {
            case State.Waiting:
                if (time > 0.05f && !f.GameFinished) StartStage();
                break;
            case State.Running:
                // Eerst de finish: DiRT Rally 2.0 zet in hetzelfde pakket de ronde op 1 en de klok op 0,
                // en dat werd als herstart gezien (30-09: elke proef "afgebroken" op de finishlijn).
                if (f.GameFinished)
                {
                    // Some games only report the finish distance in this last packet; others reset
                    // it to zero. Keep the furthest valid measurement before sealing the result.
                    if (float.IsFinite(f.StageDistance)) Distance = MathF.Max(Distance, MathF.Max(0f, f.StageDistance));
                    float finish = !float.IsNaN(f.FinishTime) && f.FinishTime > 0 ? f.FinishTime
                                 : time < Time ? Time : time;
                    FinishStage(finish, true);
                    return;
                }
                if (restarted)
                {
                    Raise(new RallyEvent(RallyEventKind.StageAbandoned, Time, Distance));
                    Phase = State.Waiting;
                    ClearStage();
                    if (time > 0.05f) StartStage();
                    break;
                }
                break;
            case State.Finished:
                // Opnieuw starten (restart of volgende proef): de klok begint weer bij nul.
                if (restarted || (!f.GameFinished && time > 0.05f && time < Time - 1f))
                {
                    Phase = State.Waiting;
                    ClearStage();
                    if (time > 0.05f) StartStage();
                }
                break;
        }
        if (Phase == State.Running)
        {
            Time = time;
            if (!float.IsNaN(f.StageDistance)) Distance = MathF.Max(Distance, MathF.Max(0f, f.StageDistance));
            else Distance += f.SpeedKmh / 3.6f * f.Dt;
            if (_checkLateStart)
            {
                _checkLateStart = false;
                int passed = (int)(Distance / SplitDistance);
                if (passed > 0)
                {
                    // Al onderweg: de kilometers die voorbij zijn krijgen geen (verkeerde) tussentijd.
                    _startedLate = true;
                    for (int i = 0; i < passed; i++) _splits.Add(float.NaN);
                }
            }
        }
    }

    // ─── zelf timen (BeamNG) ──────────────────────────────────────────────

    private void UpdateSelfTimed(RallyFrame f)
    {
        GameTimed = false;
        switch (Phase)
        {
            case State.Waiting:
            case State.Finished:
                if (f.SpeedKmh >= LaunchSpeedKmh)
                {
                    if (Phase == State.Finished) ClearStage();
                    StartStage();
                }
                break;
            case State.Running:
                Time += f.Dt;
                Distance += f.SpeedKmh / 3.6f * f.Dt;
                if (f.SpeedKmh < StandstillKmh)
                {
                    _stoppedTime += f.Dt;
                    if (_stoppedTime >= FinishStopSeconds)
                    {
                        if (Distance >= MinStageMeters)
                            FinishStage(Time - _stoppedTime, false);
                        else
                        {
                            // Even gereden en weer stil: geen proef.
                            Phase = State.Waiting;
                            ClearStage();
                        }
                    }
                }
                else
                {
                    _stoppedTime = 0f;
                }
                break;
        }
    }

    // ─── proef ────────────────────────────────────────────────────────────

    private void StartStage()
    {
        ClearStage();
        Phase = State.Running;
        _checkLateStart = true;
        Raise(new RallyEvent(RallyEventKind.StageStarted, 0f, 0f));
    }

    private void FinishStage(float time, bool byGame)
    {
        Phase = State.Finished;
        Time = time;
        // De game zegt: hier is de finish. Dan is wat gereden is de proef. Assetto Corsa Rally geeft de
        // lengte van de hele weg (Obersteigen: 4,7 km gereden, 9,5 km "lengte", gemiddeld 201 km/h).
        if (byGame)
        {
            if (Distance > 0) Length = Distance;
            else if (!float.IsNaN(Length)) Distance = Length;
        }
        Stats.Time = time;
        Stats.Distance = Distance;
        Stats.Length = Length;
        Stats.AverageSpeedKmh = time > 0 ? Distance / time * 3.6f : 0f;
        Stats.Splits = _splits.ToArray();
        Stats.GameTimed = GameTimed;
        Stats.FinishedByGame = byGame;
        Stats.Complete = !_startedLate;
        float reference = Reference?.FinishTime ?? float.NaN;
        Stats.DeltaToBest = !float.IsNaN(reference) && reference > 0 ? time - reference : float.NaN;
        // Het laatste stuk (laatste tussentijd tot de finish) telt ook mee voor "waar ging de tijd heen".
        if (Reference is { } r && r.Splits.Count == _splits.Count && reference > 0)
            NoteSector(_splits.Count + 1, SectorDelta(_splits.Count, time, reference));
        Raise(new RallyEvent(RallyEventKind.StageFinished, time, Distance));
    }

    private void ClearStage()
    {
        Time = 0f;
        Distance = 0f;
        Length = float.NaN;
        _splits.Clear();
        _stoppedTime = 0f;
        _offStopped = 0f;
        _recoveries = -1; // de eerste stand na een (her)start is het vertrekpunt
        _recoveredAt = float.NaN;
        LastHitTime = float.NaN;
        LastSplitDelta = float.NaN;
        LiveDelta = float.NaN;
        _checkLateStart = false;
        _startedLate = false;
        Stats = new RallyStageStats();
    }

    private void TrackSplits()
    {
        while (Distance >= (_splits.Count + 1) * SplitDistance
               && (float.IsNaN(Length) || (_splits.Count + 1) * SplitDistance < Length))
        {
            _splits.Add(Time);
            int index = _splits.Count - 1;
            var reference = Reference?.Splits;
            bool known = reference != null && index < reference.Count;
            LastSplitDelta = known ? Time - reference![index] : float.NaN;
            float sector = known ? SectorDelta(index, Time, reference![index]) : float.NaN;
            NoteSector(index + 1, sector);
            Raise(new RallyEvent(RallyEventKind.Split, Time, index + 1, LastSplitDelta, sector));
        }
    }

    /// <summary>
    /// Tijd verloren (+) of gewonnen (-) op één stuk tegen hetzelfde stuk van de referentie: van tussentijd
    /// <paramref name="index"/> - 1 tot <paramref name="index"/>. NaN als een van de beginpunten onbekend is.
    /// </summary>
    private float SectorDelta(int index, float time, float referenceTime)
    {
        var r = Reference!.Splits;
        float myStart = index == 0 ? 0f : _splits[index - 1];
        float refStart = index == 0 ? 0f : r[index - 1];
        if (float.IsNaN(myStart) || float.IsNaN(refStart) || float.IsNaN(referenceTime)) return float.NaN;
        return (time - myStart) - (referenceTime - refStart);
    }

    private void NoteSector(int km, float delta)
    {
        if (float.IsNaN(delta)) return;
        if (float.IsNaN(Stats.WorstSectorLoss) || delta > Stats.WorstSectorLoss)
        {
            Stats.WorstSectorLoss = delta;
            Stats.WorstSectorKm = km;
        }
    }

    /// <summary>De game zette de auto terug op de weg (BeamNG): een eigen gebeurtenis, met straftijd.</summary>
    private void TrackRecovery(RallyFrame f)
    {
        if (_recoveries >= 0 && f.Recoveries > _recoveries)
        {
            Stats.Recoveries += f.Recoveries - _recoveries;
            _recoveredAt = Time;
            _offStopped = 0f;
            Raise(new RallyEvent(RallyEventKind.Recovered, Time, f.Recoveries));
        }
        _recoveries = f.Recoveries;
    }

    /// <summary>Stil midden op de proef en weer weg: een uitstapje (van de weg, gespind).</summary>
    private void TrackOff(RallyFrame f)
    {
        bool midStage = Distance >= OffMinDistance && (float.IsNaN(Progress) || Progress < 0.97f);
        if (f.SpeedKmh < StandstillKmh)
        {
            if (midStage) _offStopped += f.Dt;
            return;
        }
        if (f.SpeedKmh >= LaunchSpeedKmh)
        {
            bool justRecovered = !float.IsNaN(_recoveredAt) && Time - _recoveredAt < AfterRecoverySeconds;
            if (_offStopped >= OffStopSeconds && !justRecovered)
            {
                Stats.Offs++;
                Raise(new RallyEvent(RallyEventKind.BackOnTheRoad, Time, _offStopped));
            }
            _offStopped = 0f;
        }
    }

    /// <summary>De tijd van de referentie op deze afstand, lineair tussen de tussentijden.</summary>
    private float ReferenceTimeAt(float distance)
    {
        var r = Reference;
        if (r == null || r.Splits.Count == 0 && float.IsNaN(r.FinishTime)) return float.NaN;
        float prevDist = 0f, prevTime = 0f;
        for (int i = 0; i < r.Splits.Count; i++)
        {
            float d = (i + 1) * SplitDistance;
            if (distance <= d) return prevTime + (r.Splits[i] - prevTime) * (distance - prevDist) / (d - prevDist);
            prevDist = d;
            prevTime = r.Splits[i];
        }
        if (!float.IsNaN(r.FinishTime) && r.Length > prevDist && distance <= r.Length)
            return prevTime + (r.FinishTime - prevTime) * (distance - prevDist) / (r.Length - prevDist);
        return float.NaN;
    }

    private void TrackCondition(RallyFrame f)
    {
        if (f.Condition > Condition || (f.Condition == Condition && f.ConditionArea != ConditionArea && f.Condition != CarCondition.Good))
        {
            bool worse = f.Condition > Condition;
            Condition = f.Condition;
            ConditionArea = f.ConditionArea;
            if (worse) Raise(new RallyEvent(RallyEventKind.ConditionWorse, Time, (float)f.Condition));
        }
        else if (f.Condition < Condition)
        {
            // Gerepareerd (service of reset).
            Condition = f.Condition;
            ConditionArea = f.ConditionArea;
        }
        if (Condition > Stats.WorstCondition) Stats.WorstCondition = Condition;
    }

    /// <summary>
    /// De staat van de auto uit wat de game geeft: schade per onderdeel (BeamNG), of de
    /// schadewaarden van de telemetrie (ophanging, motor, aero).
    /// </summary>
    public static (CarCondition Condition, ConditionArea Area) ConditionOf(TelemetryData t, VehicleDamage? d)
    {
        var condition = CarCondition.Good;
        var area = ConditionArea.None;
        void Worse(CarCondition c, ConditionArea a)
        {
            if (c > condition) { condition = c; area = a; }
        }

        if (d != null)
        {
            if (d.WheelsBroken != 0) Worse(CarCondition.Critical, ConditionArea.Wheel);
            if (d.TyresDeflated != 0) Worse(CarCondition.Critical, ConditionArea.Tyre);
            if (d.AlignmentDamage >= 0.3f) Worse(CarCondition.Critical, ConditionArea.Suspension);
            else if (d.AlignmentDamage >= 0.05f) Worse(CarCondition.Damaged, ConditionArea.Suspension);
            if (d.Destruction >= 0.3f) Worse(CarCondition.Critical, ConditionArea.Body);
            else if (d.Destruction >= 0.03f || d.PartsLost > 0) Worse(CarCondition.Damaged, ConditionArea.Body);
        }
        float suspension = t.SuspensionDamage is { Length: > 0 } s ? s.Max() : 0f;
        if (suspension >= 0.5f) Worse(CarCondition.Critical, ConditionArea.Suspension);
        else if (suspension >= 0.1f) Worse(CarCondition.Damaged, ConditionArea.Suspension);
        if (t.EngineDamage >= 0.5f) Worse(CarCondition.Critical, ConditionArea.Engine);
        else if (t.EngineDamage >= 0.1f) Worse(CarCondition.Damaged, ConditionArea.Engine);
        if (t.AeroDamage >= 0.3f) Worse(CarCondition.Damaged, ConditionArea.Body);
        return (condition, area);
    }

    private void Raise(RallyEvent e) => Event?.Invoke(this, e);
}

public enum RallyEventKind
{
    StageStarted,
    /// <summary>Tussentijd. Value = nummer (km), Delta = verschil met de referentie.</summary>
    Split,
    /// <summary>Proef uit. Time = eindtijd, Value = afstand (m).</summary>
    StageFinished,
    /// <summary>Opnieuw gestart voor de finish. Value = afstand (m).</summary>
    StageAbandoned,
    /// <summary>Klap. Value = aantal deze proef.</summary>
    Hit,
    /// <summary>De auto is er slechter aan toe. Value = de nieuwe CarCondition.</summary>
    ConditionWorse,
    /// <summary>Weer op weg na een uitstapje (midden op de proef stilgestaan). Value = seconden stil.</summary>
    BackOnTheRoad,
    /// <summary>De game zette de auto terug op de weg (BeamNG). Value = keren deze proef.</summary>
    Recovered,
}

/// <param name="Delta">Bij een tussentijd: verschil met de referentie tot hier (s, + = langzamer).</param>
/// <param name="SectorDelta">Bij een tussentijd: verschil op alleen deze kilometer (s, + = langzamer).</param>
public readonly record struct RallyEvent(RallyEventKind Kind, float Time, float Value, float Delta = float.NaN,
    float SectorDelta = float.NaN);

/// <summary>Uitslag van één proef.</summary>
public sealed class RallyStageStats
{
    public float Time { get; set; }
    public float Distance { get; set; }
    public float Length { get; set; } = float.NaN;
    public float AverageSpeedKmh { get; set; }
    public float TopSpeedKmh { get; set; }
    public int Hits { get; set; }
    /// <summary>Uitstapjes: midden op de proef stilgestaan en weer verder.</summary>
    public int Offs { get; set; }
    /// <summary>Keren dat de game de auto terugzette op de weg (BeamNG).</summary>
    public int Recoveries { get; set; }
    /// <summary>
    /// Het stuk (kilometer, 1 = de eerste; het laatste stuk tot de finish telt ook) waar het meest
    /// verloren werd tegen de referentie, en hoeveel (s, negatief: overal gewonnen). 0 / NaN zonder referentie.
    /// </summary>
    public int WorstSectorKm { get; set; }
    public float WorstSectorLoss { get; set; } = float.NaN;
    public CarCondition WorstCondition { get; set; }
    public float[] Splits { get; set; } = Array.Empty<float>();
    public bool GameTimed { get; set; }
    public bool FinishedByGame { get; set; }
    /// <summary>Verschil met de beste eerdere run (s, + = langzamer), NaN zonder.</summary>
    public float DeltaToBest { get; set; } = float.NaN;
    /// <summary>
    /// Van de start af gevolgd. Zo niet (de app kwam er halverwege bij), dan missen de eerste
    /// tussentijden (NaN): de eindtijd klopt, de tussentijden zijn geen referentie.
    /// </summary>
    public bool Complete { get; set; } = true;
}
