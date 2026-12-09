using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.Drift;

/// <summary>
/// Scoort driften, los van game, HUD en coach: er gaat telemetrie in, er komen
/// punten, statistieken en gebeurtenissen uit.
///
/// Begrippen:
///  - Drift: de auto staat dwars. Begint bij minstens 12° slip en 25 km/h, 0,25 s
///    lang (zo telt een korte schok niet). Eindigt als de hoek 0,5 s onder 8° blijft,
///    onder 20 km/h, bij een spin of bij een klap.
///  - Voorbij 110° is het geen gewone drift meer: of je gaat helemaal rond, of je
///    verliest hem. Dat is niet meteen een spin - pas als je daar langer dan 1,5 s
///    blijft hangen of onder de 25 km/h zakt. Draait de auto wél een hele slag door
///    en kom je er met snelheid uit, dan is het een 360 en levert het punten op.
///  - Ketting: drifts die elkaar binnen 1,5 s opvolgen. Elke overgang verhoogt de
///    vermenigvuldiger met 0,25, een richtingswissel (links ↔ rechts) met 1,5 keer
///    zoveel, tot hooguit ×5. Punten tellen tijdens de ketting op, maar worden pas
///    bijgeschreven als de ketting netjes eindigt. Spin of klap: ketting kwijt.
///  - Punten per seconde: 100 × hoekfactor × snelheidsfactor × vermenigvuldiger.
///    De hoekfactor is maximaal tussen 35° en 50°; de snelheidsfactor is km/h / 100,
///    begrensd op 2. Daarmee is 1000 punten per seconde het plafond, wat de server
///    als plausibiliteitsgrens gebruikt.
///  - Bonus: krap rijden levert extra punten. Vlak langs een muur telt tot +50%, dicht
///    op een andere auto die zelf ook dwars staat (tandem) tot +60%, en rakelings langs
///    een muur en er weer vandaan is een "near miss" met een eigen bonus. Die punten
///    worden apart bijgehouden (BonusPoints), zodat de server het basisdeel los kan
///    toetsen en een ranglijst kan laten zien waar ze vandaan komen. Alleen BeamNG meet
///    de omgeving; in een game die dat niet kan is de bonus nul.
///  - Schade (alleen als de game die per onderdeel kent, BeamNG): een plaatwerkdeel dat er
///    tijdens een ketting af gaat (de bumper tegen de muur) levert veel op, nieuwe schade aan
///    het plaatwerk een beetje. Een klap kost de ketting dan niet meer vanzelf: pas als de
///    ophanging of besturing geraakt is (een wiel uit het lood), een wiel eraf ligt of een
///    band lek is, is het een crash en is de ketting kwijt - of als de klap 40 km/h of meer
///    kost. Zonder die gegevens blijft elke klap de ketting kosten, zoals voorheen.
///
/// Slip-hoek: atan2(zijwaarts, vooruit) uit de lokale snelheid in AMS2-assen
/// (+x links, +z achteruit). Positief = de auto glijdt naar links weg. Bij achteruit
/// glijden loopt de hoek door tot 180°, zodat een spin herkenbaar is.
/// </summary>
public sealed class DriftScorer
{
    public const float StartAngleDeg = 12f;
    public const float StartSpeedKmh = 25f;
    public const float StartHoldSeconds = 0.25f;
    public const float EndAngleDeg = 8f;
    public const float EndHoldSeconds = 0.5f;
    public const float EndSpeedKmh = 20f;
    /// <summary>Voorbij deze hoek is het rondgaan of verliezen, geen gewone drift meer.</summary>
    public const float SpinAngleDeg = 110f;
    /// <summary>Zo lang voorbij die hoek blijven hangen is een spin.</summary>
    public const float SpinHoldSeconds = 1.5f;
    /// <summary>Daaronder sta je praktisch stil: ook een spin.</summary>
    public const float SpinSpeedKmh = 25f;
    /// <summary>Zoveel doordraaien in één richting telt als een hele slag.</summary>
    public const float Full360RotationDeg = 300f;
    /// <summary>En dan moet je er nog mee wegrijden ook.</summary>
    public const float Full360MinSpeedKmh = 40f;
    /// <summary>Punten voor een 360, maal de vermenigvuldiger.</summary>
    public const float Full360Points = 500f;
    public const float ChainGapSeconds = 1.5f;
    public const float MultiplierStep = 0.25f;
    public const float DirectionChangeBonus = 1.5f;
    public const float MaxMultiplier = 5f;
    public const float BasePointsPerSecond = 100f;
    public const float MaxSpeedFactor = 2f;
    public const float MaxPointsPerSecond = BasePointsPerSecond * MaxSpeedFactor * MaxMultiplier;

    /// <summary>Vanaf deze ruimte naast de auto telt een muur mee (m).</summary>
    public const float WallBonusDistance = 1.2f;
    /// <summary>Dichterbij dan dit levert de volle muurbonus op (m).</summary>
    public const float WallFullBonusDistance = 0.2f;
    public const float WallMaxBonus = 0.5f;

    /// <summary>Zo krap langs een muur en er weer vandaan: een near miss (m).</summary>
    public const float NearMissDistance = 0.5f;
    /// <summary>Pas boven deze ruimte is hij voorbij, zodat geschuifel niet meetelt (m).</summary>
    public const float NearMissClearDistance = 1.0f;
    public const float NearMissMinSpeedKmh = 40f;
    /// <summary>Closer than this the car touched the wall: no near miss.</summary>
    public const float NearMissContactDistance = 0.03f;
    /// <summary>Punten voor een near miss, maal de vermenigvuldiger en hoe krap het was.</summary>
    public const float NearMissPoints = 250f;

    /// <summary>Dichterbij dan dit levert de volle tandembonus op (m tussen de auto's).</summary>
    public const float TandemFullGap = 1f;
    public const float TandemMaxGap = 8f;
    public const float TandemMaxBonus = 0.6f;
    public const float TandemMinSpeedKmh = 30f;
    /// <summary>Zo lang samen dwars voordat het een tandem heet.</summary>
    public const float TandemMinSeconds = 1.5f;
    /// <summary>De ander moet zelf ook dwars staan; anders rijd je gewoon achter iemand.</summary>
    public const float TandemOtherSlipDeg = 10f;
    /// <summary>Zo lang uit elkaar voordat een volgende keer weer een nieuwe tandem is.</summary>
    private const float TandemBreakSeconds = 3f;

    /// <summary>Punten voor een plaatwerkdeel dat er tijdens een ketting af gaat, maal de vermenigvuldiger.</summary>
    public const float PartLostPoints = 1500f;
    /// <summary>Punten per hele auto aan nieuwe plaatwerkschade tijdens een ketting (de helft van de destructie-modus).</summary>
    public const float DamagePointsPerUnit = 5000f;
    /// <summary>Zoveel erger (0..1) moet de schade aan ophanging of besturing worden: een wiel uit het lood.</summary>
    public const float AlignmentCrashRise = 0.1f;
    /// <summary>Een klap die zoveel snelheid kost is een crash, ook als er niets kapot is (km/h).</summary>
    public const float HardHitSpeedLossKmh = 40f;
    /// <summary>Zo lang na een klap wordt gekeken wat hij gekost heeft (s).</summary>
    public const float ContactJudgeSeconds = 0.5f;
    /// <summary>
    /// Stijlpunten (maal de vermenigvuldiger) voor een tik die je overleeft: geen 40 km/h kwijt, geen spin. Gaat er een deel
    /// af en loopt de drift door, dan telt dat deel er nog eens bovenop.
    /// In het driften is de muur aantikken en doorgaan het mooiste wat er is (8 oktober: "hitting something without
    /// losing car control or ripping off your bumper should give style points").
    /// </summary>
    public const float CleanTouchPoints = 750f;

    /// <summary>Botsing vanaf deze grootte (LastCollisionMagnitude) kost de ketting.</summary>
    public float CollisionThreshold { get; set; } = 500f;

    /// <summary>
    /// Vertraging waarboven het wel een klap moet zijn geweest (m/s²).
    ///
    /// Elke game meldt botsingen anders - BeamNG in joules opgenomen energie, AMS2 en
    /// LMU in een eigen maat - en op een touge miste dat de meeste tikken: één sessie
    /// telde 11 spins en maar 2 klappen. Remmen haalt zelfs met slicks geen 4,5 g, dus
    /// zo'n snelheidsval binnen één frame komt van een muur, niet van het rempedaal.
    /// </summary>
    public float ImpactDeceleration { get; set; } = 45f;

    // Onder deze snelheid is een snelheidsval geen klap maar gewoon stilvallen.
    private const float ImpactMinSpeedKmh = 25f;

    // Gas los midden in een drift: pas na deze tijd als fout gezien.
    private const float ThrottleLiftSeconds = 0.35f;
    private const float ThrottleLiftLevel = 0.15f;
    private const float MinSlipSpeedMs = 3f;

    public enum State { Idle, Drifting, Linking }

    public State Phase { get; private set; } = State.Idle;
    public float SlipAngleDeg { get; private set; }
    public float Multiplier { get; private set; } = 1f;
    /// <summary>Punten van de lopende ketting (nog niet bijgeschreven).</summary>
    public float ChainPoints { get; private set; }
    public int ChainDrifts { get; private set; }
    public DriftRunStats Stats { get; } = new();

    public event EventHandler<DriftEvent>? Event;

    private float _startTimer;
    private float _endTimer;
    private float _gapTimer;
    private int _startSide;
    private int _driftSide;
    private float _driftTime;
    private float _driftAngleTime;
    private float _liftTimer;
    private bool _liftReported;
    private bool _spinning;
    private float _extremeTimer;
    private float _rotation;
    private float _prevSlip = float.NaN;
    private bool _full360Pending;
    private bool _full360ThisDrift;
    private float _lastSpeedKmh = float.NaN;
    private DriftProximity _proximity = DriftProximity.None;
    private bool _nearMissActive;
    private float _nearMissClosest = float.NaN;
    private float _tandemTimer;
    private float _tandemBreakTimer;
    private bool _tandemReported;
    // NaN = nog geen frame gezien. AMS2 laat LastCollisionMagnitude na een klap op de
    // oude waarde staan; alleen een verandering is een nieuwe klap.
    private float _lastCollision = float.NaN;
    // Schade (als de game die kent): het vorige frame, en wat er al was toen de ketting begon.
    private VehicleDamage? _lastDamage;
    private float _alignmentBase;
    private int _wheelsBase;
    // Na een klap: hoe lang we al kijken (-1 = geen klap in behandeling) en de snelheid ervoor.
    private float _contactTimer = -1f;
    private float _contactSpeedBefore;
    private bool _nearMissBlocked;
    // Wat de lopende ketting aan bonus, schadepunten en verloren delen heeft; pas bij het
    // bijschrijven naar Stats.
    private float _chainBonus, _chainDamage;
    private int _chainParts;

    public void Reset()
    {
        Phase = State.Idle;
        SlipAngleDeg = 0;
        Multiplier = 1f;
        ChainPoints = 0;
        ChainDrifts = 0;
        Stats.Clear();
        _startTimer = _endTimer = _gapTimer = 0;
        _startSide = _driftSide = 0;
        _spinning = false;
        _extremeTimer = _rotation = 0;
        _prevSlip = float.NaN;
        _full360Pending = _full360ThisDrift = false;
        _lastCollision = float.NaN;
        _lastSpeedKmh = float.NaN;
        _proximity = DriftProximity.None;
        _lastDamage = null;
        _alignmentBase = 0;
        _wheelsBase = 0;
        _contactTimer = -1f;
        _chainBonus = _chainDamage = 0f;
        _chainParts = 0;
        ResetProximityTracking();
        ResetDriftTracking();
    }

    public static float ComputeSlipAngleDeg(TelemetryData t)
    {
        if (t.LocalVelocity is not { Length: >= 3 }) return 0;
        float lateral = t.LocalVelocity[0];
        float forward = -t.LocalVelocity[2];
        if (MathF.Sqrt(lateral * lateral + forward * forward) < MinSlipSpeedMs) return 0;
        return MathF.Atan2(lateral, forward) * 180f / MathF.PI;
    }

    /// <summary>Verwerkt één telemetrieframe; dt in seconden sinds het vorige.</summary>
    public void Update(TelemetryData t, float dt) => Update(t, dt, DriftProximity.None);

    /// <param name="proximity">De ruimte om de auto heen, als de game die kent.</param>
    public void Update(TelemetryData t, float dt, DriftProximity proximity) =>
        Update(t, dt, proximity, null);

    /// <param name="damage">Schade per onderdeel, als de game die kent (BeamNG); anders null.</param>
    public void Update(TelemetryData t, float dt, DriftProximity proximity, VehicleDamage? damage) =>
        Update(dt, ComputeSlipAngleDeg(t), t.SpeedKph, t.Throttle, t.LastCollisionMagnitude, proximity, damage);

    public void Update(float dt, float slipDeg, float speedKmh, float throttle, float collisionMagnitude) =>
        Update(dt, slipDeg, speedKmh, throttle, collisionMagnitude, DriftProximity.None);

    public void Update(float dt, float slipDeg, float speedKmh, float throttle, float collisionMagnitude,
                       DriftProximity proximity) =>
        Update(dt, slipDeg, speedKmh, throttle, collisionMagnitude, proximity, null);

    public void Update(float dt, float slipDeg, float speedKmh, float throttle, float collisionMagnitude,
                       DriftProximity proximity, VehicleDamage? damage)
    {
        if (dt <= 0 || dt > 1f) return; // pauze of hapering: niet als rijtijd tellen
        _proximity = proximity;
        SlipAngleDeg = slipDeg;
        float angle = MathF.Abs(slipDeg);
        int side = MathF.Sign(slipDeg);

        // Spin en klap gaan voor alles: in een ketting kosten ze hem. Beide tellen één
        // keer per gebeurtenis, niet per frame dat ze duren.
        bool newHit = !float.IsNaN(_lastCollision)
                      && collisionMagnitude >= CollisionThreshold
                      && MathF.Abs(collisionMagnitude - _lastCollision) > 0.001f;
        _lastCollision = collisionMagnitude;

        // Tweede bewijs: een vertraging die geen rem kan veroorzaken.
        if (!float.IsNaN(_lastSpeedKmh) && _lastSpeedKmh >= ImpactMinSpeedKmh
            && (_lastSpeedKmh - speedKmh) / 3.6f / dt > ImpactDeceleration)
        {
            newHit = true;
        }
        float speedBefore = float.IsNaN(_lastSpeedKmh) ? speedKmh : _lastSpeedKmh;
        _lastSpeedKmh = speedKmh;

        // Met schade per onderdeel is een klap pas een crash als er iets aan de wielen kapot
        // is; dat komt hieronder uit TrackDamage. Hier alleen: kijken wat de klap kost.
        if (damage != null && TrackDamage(damage)) return; // crash: ketting kwijt
        // Een spel zonder schade per onderdeel (AC) beoordeelt de klap net zo, alleen op wat hij aan snelheid kost.
        if (_contactTimer >= 0f)
        {
            _contactTimer += dt;
            if (Phase != State.Idle && _contactSpeedBefore - speedKmh >= HardHitSpeedLossKmh)
            {
                _contactTimer = -1f;
                LoseChain(DriftEventKind.ChainLostHit);
                _startTimer = 0;
                return;
            }
            if (_contactTimer >= ContactJudgeSeconds)
            {
                _contactTimer = -1f;
                if (Phase != State.Idle && !_spinning)
                {
                    // Ook als er een deel afging: de drift ging door, dat is stijl (8 oktober). Het deel zelf telt daarbij
                    // apart (PartLostPoints).
                    float points = CleanTouchPoints * Multiplier;
                    ChainPoints += points;
                    _chainBonus += points;
                    Stats.CleanTouches++;
                    Raise(new DriftEvent(DriftEventKind.Contact, ChainPoints, Multiplier, points));
                }
            }
        }

        TrackRotation(slipDeg);

        // Voorbij de uiterste hoek: rondgaan of verliezen. Een spin is het pas als je
        // er te lang in blijft hangen of stil komt te staan - niet zodra je erin komt.
        bool extreme = angle > SpinAngleDeg;
        if (_spinning && angle < 90f) _spinning = false;

        // De hele slag is meestal pas vol als de auto alweer terug is onder de uiterste
        // hoek (300° verder dan 40° is 340°, oftewel -20°). Dus buiten de tak hieronder
        // bijhouden, anders wordt hij nooit gezien. Zoveel in één richting doordraaien
        // kan alleen via de uiterste hoek, dus dit gaat niet per ongeluk af.
        if (MathF.Abs(_rotation) >= Full360RotationDeg) _full360Pending = true;

        if (extreme)
        {
            _extremeTimer += dt;
        }
        else
        {
            // Er met snelheid uitgekomen na een hele slag: dat is een 360.
            if (_full360Pending && speedKmh >= Full360MinSpeedKmh && Phase == State.Drifting)
                BankFull360();
            _extremeTimer = 0;
            _full360Pending = false;
        }

        if (!_spinning && extreme && (_extremeTimer >= SpinHoldSeconds || speedKmh < SpinSpeedKmh))
        {
            _spinning = true;
            _extremeTimer = 0;
            _rotation = 0;
            _full360Pending = false;
            Stats.Spins++;
            if (Phase != State.Idle) LoseChain(DriftEventKind.ChainLostSpin);
        }
        if (newHit)
        {
            Stats.Hits++;
            // Geraakt is niet gemist: de lopende near miss vervalt zonder punten, en langs dezelfde muur komt er geen nieuwe
            // tot je er weer vandaan bent (een tik die de ketting laat staan kreeg anders meteen een near miss erachteraan).
            _nearMissActive = false;
            _nearMissClosest = float.NaN;
            _nearMissBlocked = true;
            if (Phase != State.Idle && speedBefore - speedKmh >= HardHitSpeedLossKmh)
            {
                // De klap kost in één frame al 40 km/h: geen tik maar een muur.
                _contactTimer = -1f;
                LoseChain(DriftEventKind.ChainLostHit);
                _startTimer = 0;
                return;
            }
            if (_contactTimer < 0f && Phase != State.Idle)
            {
                // Eerst kijken wat de klap kost (zie boven). Een klap buiten een ketting kost niets, en mag ook een ketting
                // die net begint niets kosten.
                _contactTimer = 0f;
                _contactSpeedBefore = speedBefore;
            }
        }
        if (_spinning)
        {
            _startTimer = 0;
            return;
        }
        // Tijdens het rondgaan geen nieuwe drift beginnen: dat is één beweging.
        if (extreme && Phase == State.Idle) return;

        switch (Phase)
        {
            case State.Idle:
            case State.Linking:
                if (Phase == State.Linking)
                {
                    _gapTimer += dt;
                    if (_gapTimer > ChainGapSeconds)
                    {
                        BankChain();
                        // valt door naar starten: een nieuwe drift kan meteen beginnen
                    }
                }
                if (angle >= StartAngleDeg && speedKmh >= StartSpeedKmh)
                {
                    if (_startTimer > 0 && side != _startSide) _startTimer = 0;
                    _startSide = side;
                    _startTimer += dt;
                    if (_startTimer >= StartHoldSeconds) StartDrift(side);
                }
                else
                {
                    _startTimer = 0;
                }
                break;

            case State.Drifting:
                Score(dt, angle, speedKmh);
                TrackThrottle(dt, throttle);
                TrackProximity(dt, speedKmh);

                // Richting omgegooid zonder onder de eindhoek te komen: telt als overgang.
                // Voorbij de uiterste hoek niet: daar wisselt het teken doordat de hoek
                // langs 180° gaat, en dat is dezelfde beweging, geen nieuwe drift.
                if (!extreme && side != 0 && side != _driftSide && angle >= StartAngleDeg)
                {
                    EndDrift();
                    StartDrift(side);
                    break;
                }

                if (speedKmh < EndSpeedKmh)
                {
                    EndDrift();
                    BankChain();
                    break;
                }
                if (angle < EndAngleDeg)
                {
                    _endTimer += dt;
                    if (_endTimer >= EndHoldSeconds)
                    {
                        EndDrift();
                        Phase = State.Linking;
                        _gapTimer = _endTimer; // de uitloop telt al mee als tussentijd
                    }
                }
                else
                {
                    _endTimer = 0;
                }
                break;
        }
    }

    /// <summary>Rondt de run af: een lopende ketting wordt nog bijgeschreven.</summary>
    public DriftRunStats Finish()
    {
        if (Phase == State.Drifting) EndDrift();
        if (Phase != State.Idle) BankChain();
        return Stats;
    }

    // ─── intern ───────────────────────────────────────────────────────────

    private void StartDrift(int side)
    {
        bool linked = Phase == State.Linking || (Phase == State.Drifting);
        if (linked && ChainDrifts > 0)
        {
            bool directionChange = side != 0 && _driftSide != 0 && side != _driftSide;
            float step = MultiplierStep * (directionChange ? DirectionChangeBonus : 1f);
            Multiplier = MathF.Min(MaxMultiplier, Multiplier + step);
            Stats.Transitions++;
            Raise(new DriftEvent(directionChange ? DriftEventKind.DirectionChange : DriftEventKind.Transition,
                ChainPoints, Multiplier));
        }
        else
        {
            Multiplier = 1f;
            ChainPoints = 0;
            ChainDrifts = 0;
            Raise(new DriftEvent(DriftEventKind.DriftStarted, 0, Multiplier));
        }

        Phase = State.Drifting;
        _driftSide = side;
        ChainDrifts++;
        _startTimer = 0;
        _endTimer = 0;
        _gapTimer = 0;
        ResetDriftTracking();
    }

    private void Score(float dt, float angle, float speedKmh)
    {
        float points = BasePointsPerSecond * AngleFactor(angle) * MathF.Min(speedKmh / 100f, MaxSpeedFactor)
                       * Multiplier * dt;
        float bonus = points * BonusFactor(speedKmh);
        ChainPoints += points + bonus;
        _chainBonus += bonus;

        // De uitloop onder de eindhoek (terwijl we nog wachten of de drift echt klaar
        // is) is geen dwarstijd: niet meetellen in tijd en gemiddelde hoek.
        if (angle < EndAngleDeg) return;
        _driftTime += dt;
        _driftAngleTime += angle * dt;
        Stats.DriftSeconds += dt;
        Stats.AngleSecondsSum += angle * dt;
        Stats.MaxAngleDeg = MathF.Max(Stats.MaxAngleDeg, angle);
        Stats.MaxSpeedKmh = MathF.Max(Stats.MaxSpeedKmh, speedKmh);
    }

    private void TrackThrottle(float dt, float throttle)
    {
        if (throttle < ThrottleLiftLevel)
        {
            _liftTimer += dt;
            if (!_liftReported && _liftTimer >= ThrottleLiftSeconds && _driftTime > 0.5f)
            {
                _liftReported = true;
                Raise(new DriftEvent(DriftEventKind.ThrottleLifted, ChainPoints, Multiplier));
            }
        }
        else
        {
            _liftTimer = 0;
        }
    }

    /// <summary>
    /// Houdt bij hoe ver de auto in één richting doordraait ten opzichte van zijn
    /// rijrichting. Tijdens een 360 loopt dat door tot een hele slag; bij gewoon driften
    /// slingert het heen en weer, en dan begint de telling opnieuw.
    /// </summary>
    private void TrackRotation(float slipDeg)
    {
        if (!float.IsNaN(_prevSlip))
        {
            float delta = slipDeg - _prevSlip;
            // De hoek springt van +180 naar -180 als de auto helemaal omdraait.
            if (delta > 180f) delta -= 360f;
            else if (delta < -180f) delta += 360f;

            if (_rotation != 0f && MathF.Abs(delta) > 0.5f && MathF.Sign(delta) != MathF.Sign(_rotation))
                _rotation = 0f;
            _rotation += delta;
        }
        _prevSlip = slipDeg;
    }

    /// <summary>Schrijft een 360 bij: helemaal rond en er met snelheid uit.</summary>
    private void BankFull360()
    {
        _full360Pending = false;
        _full360ThisDrift = true;
        _rotation = 0f;
        Stats.Full360s++;
        float points = Full360Points * Multiplier;
        ChainPoints += points;
        _chainBonus += points;
        Raise(new DriftEvent(DriftEventKind.Full360, ChainPoints, Multiplier, Stats.Full360s));
    }

    /// <summary>
    /// Schade tijdens een ketting: een wiel uit het lood, eraf of lek is een crash (true: ketting
    /// kwijt), een plaatwerkdeel eraf levert veel op, nieuwe plaatwerkschade een beetje. Schade van
    /// voor de ketting telt niet: buiten een ketting schuift de basis gewoon mee.
    /// </summary>
    private bool TrackDamage(VehicleDamage d)
    {
        var prev = _lastDamage;
        _lastDamage = d;
        int wheelBits = d.WheelsBroken | d.TyresDeflated;
        // Eerste frame, of het voertuig is gerepareerd (reset in het spel): wat er nu is, is de basis.
        bool repaired = prev != null && (d.PartsLost < prev.PartsLost || d.Destruction < prev.Destruction - 0.05f);
        if (prev == null || repaired || Phase == State.Idle)
        {
            _alignmentBase = d.AlignmentDamage;
            _wheelsBase = wheelBits;
            return false;
        }

        if (d.AlignmentDamage >= _alignmentBase + AlignmentCrashRise || (wheelBits & ~_wheelsBase) != 0)
        {
            Stats.Crashes++;
            _contactTimer = -1f;
            _alignmentBase = d.AlignmentDamage;
            _wheelsBase = wheelBits;
            LoseChain(DriftEventKind.ChainLostCrash);
            _startTimer = 0;
            return true;
        }

        int lost = d.PartsLost - prev.PartsLost;
        if (lost > 0)
        {
            float points = PartLostPoints * Multiplier * lost;
            ChainPoints += points;
            _chainBonus += points;
            _chainDamage += points;
            _chainParts += lost;
            Raise(new DriftEvent(DriftEventKind.PartLost, ChainPoints, Multiplier, lost, d.LastLostPart));
        }
        float rise = d.Destruction - prev.Destruction;
        if (rise > 0f)
        {
            float points = rise * DamagePointsPerUnit * Multiplier;
            ChainPoints += points;
            _chainBonus += points;
            _chainDamage += points;
        }
        return false;
    }

    /// <summary>Hoeveel er bovenop de punten komt omdat het krap is (0 = ruim baan).</summary>
    private float BonusFactor(float speedKmh)
    {
        float factor = 0f;
        if (_proximity.HasWall && _proximity.WallNearest < WallBonusDistance)
        {
            factor += WallMaxBonus * Math.Clamp(
                (WallBonusDistance - _proximity.WallNearest) / (WallBonusDistance - WallFullBonusDistance), 0f, 1f);
        }
        if (IsTandem(speedKmh))
        {
            factor += TandemMaxBonus * Math.Clamp(
                (TandemMaxGap - _proximity.OtherGap) / (TandemMaxGap - TandemFullGap), 0f, 1f);
        }
        return factor;
    }

    /// <summary>Samen dwars: dicht op een auto die zelf ook drift, allebei op snelheid.</summary>
    private bool IsTandem(float speedKmh) =>
        _proximity.HasOther
        && _proximity.OtherGap <= TandemMaxGap
        && speedKmh >= TandemMinSpeedKmh
        && _proximity.OtherSpeedKmh >= TandemMinSpeedKmh
        && MathF.Abs(_proximity.OtherSlipDeg) >= TandemOtherSlipDeg;

    private void TrackProximity(float dt, float speedKmh)
    {
        if (_proximity.HasWall)
        {
            float wall = _proximity.WallNearest;
            Stats.ClosestWall = float.IsNaN(Stats.ClosestWall) ? wall : MathF.Min(Stats.ClosestWall, wall);
            if (_nearMissBlocked)
            {
                if (wall >= NearMissClearDistance) _nearMissBlocked = false;
            }
            else if (wall <= NearMissDistance && speedKmh >= NearMissMinSpeedKmh)
            {
                _nearMissActive = true;
                _nearMissClosest = float.IsNaN(_nearMissClosest) ? wall : MathF.Min(_nearMissClosest, wall);
            }
            else if (_nearMissActive && wall >= NearMissClearDistance)
            {
                BankNearMiss();
            }
        }
        else if (_nearMissActive)
        {
            BankNearMiss(); // niets meer in de buurt: we zijn er langs
        }
        else
        {
            _nearMissBlocked = false;
        }

        if (IsTandem(speedKmh))
        {
            _tandemTimer += dt;
            _tandemBreakTimer = 0;
            Stats.TandemSeconds += dt;
            float gap = _proximity.OtherGap;
            Stats.ClosestTandemGap = float.IsNaN(Stats.ClosestTandemGap)
                ? gap : MathF.Min(Stats.ClosestTandemGap, gap);
            if (!_tandemReported && _tandemTimer >= TandemMinSeconds)
            {
                _tandemReported = true;
                Raise(new DriftEvent(DriftEventKind.Tandem, ChainPoints, Multiplier, gap));
            }
        }
        else
        {
            _tandemTimer = 0;
            _tandemBreakTimer += dt;
            // Pas na een tijd los van elkaar telt de volgende keer weer als nieuwe tandem.
            if (_tandemBreakTimer >= TandemBreakSeconds) _tandemReported = false;
        }
    }

    /// <summary>Schrijft een near miss bij: hoe krapper, hoe meer punten.</summary>
    private void BankNearMiss()
    {
        float closest = _nearMissClosest;
        _nearMissActive = false;
        _nearMissClosest = float.NaN;
        if (float.IsNaN(closest) || Phase == State.Idle) return;
        // 0 m is the wall touched, not missed (8 October: "ruimte=0,00m" paid the full near-miss bonus in AC and BeamNG).
        if (closest < NearMissContactDistance) return;

        Stats.NearMisses++;
        float points = NearMissPoints * Multiplier * MathF.Max(0.2f, 1f - closest / NearMissDistance);
        ChainPoints += points;
        _chainBonus += points;
        Raise(new DriftEvent(DriftEventKind.NearMiss, ChainPoints, Multiplier, closest));
    }

    private void ResetProximityTracking()
    {
        _nearMissBlocked = false;
        _nearMissActive = false;
        _nearMissClosest = float.NaN;
        _tandemTimer = 0;
        _tandemBreakTimer = 0;
        _tandemReported = false;
    }

    private void EndDrift()
    {
        // Nog langs de muur toen de drift eindigde: dan is hij gehaald.
        if (_nearMissActive) BankNearMiss();
        if (_driftTime >= 1f)
        {
            float avg = _driftAngleTime / _driftTime;
            if (avg < 20f) Raise(new DriftEvent(DriftEventKind.AngleTooShallow, ChainPoints, Multiplier, avg));
            // Na een 360 is een hoog gemiddelde geen fout maar de bedoeling.
            else if (avg > 70f && !_full360ThisDrift)
                Raise(new DriftEvent(DriftEventKind.AngleTooDeep, ChainPoints, Multiplier, avg));
        }
        ResetDriftTracking();
    }

    private void BankChain()
    {
        if (ChainDrifts > 0 && ChainPoints > 0)
        {
            Stats.TotalPoints += ChainPoints;
            // Het deel van de ketting dat bonus of schade was, gaat pas nu mee: een verloren
            // ketting telt nergens (anders kon de bonus groter worden dan het totaal).
            Stats.BonusPoints += _chainBonus;
            Stats.DamagePoints += _chainDamage;
            Stats.PartsLost += _chainParts;
            Stats.ChainsBanked++;
            bool best = ChainPoints > Stats.BestChainPoints;
            if (best) Stats.BestChainPoints = ChainPoints;
            Raise(new DriftEvent(DriftEventKind.ChainBanked, ChainPoints, Multiplier, ChainDrifts));
            if (best) Raise(new DriftEvent(DriftEventKind.NewBestChain, ChainPoints, Multiplier, ChainDrifts));
        }
        ClearChain();
    }

    private void LoseChain(DriftEventKind reason)
    {
        if (ChainDrifts > 0 && ChainPoints > 0)
        {
            Stats.ChainsLost++;
            Stats.PointsLost += ChainPoints;
        }
        Raise(new DriftEvent(reason, ChainPoints, Multiplier, ChainDrifts));
        ClearChain();
    }

    private void ClearChain()
    {
        _chainBonus = _chainDamage = 0f;
        _chainParts = 0;
        ResetProximityTracking();
        Phase = State.Idle;
        ChainPoints = 0;
        ChainDrifts = 0;
        Multiplier = 1f;
        _gapTimer = 0;
        _endTimer = 0;
        _driftSide = 0;
        ResetDriftTracking();
    }

    private void ResetDriftTracking()
    {
        _full360ThisDrift = false;
        _driftTime = 0;
        _driftAngleTime = 0;
        _liftTimer = 0;
        _liftReported = false;
    }

    /// <summary>0 onder de starthoek, oplopend tot 1 bij 35°, vol tot 50°, daarna
    /// aflopend: 0,5 bij 90° en 0 bij de spingrens. Veel hoek is mooi, maar dwars
    /// stilstaan is geen drift.</summary>
    public static float AngleFactor(float angleDeg)
    {
        if (angleDeg < StartAngleDeg) return 0f;
        if (angleDeg < 35f) return 0.3f + 0.7f * (angleDeg - StartAngleDeg) / (35f - StartAngleDeg);
        if (angleDeg <= 50f) return 1f;
        if (angleDeg <= 90f) return 1f - 0.5f * (angleDeg - 50f) / 40f;
        return MathF.Max(0f, 0.5f - 0.5f * (angleDeg - 90f) / (SpinAngleDeg - 90f));
    }

    private void Raise(DriftEvent e) => Event?.Invoke(this, e);
}

public enum DriftEventKind
{
    DriftStarted,
    Transition,
    DirectionChange,
    ChainBanked,
    NewBestChain,
    ChainLostSpin,
    ChainLostHit,
    ThrottleLifted,
    AngleTooShallow,
    AngleTooDeep,
    /// <summary>Rakelings langs een muur en er weer vandaan. Value = de kleinste ruimte (m).</summary>
    NearMiss,
    /// <summary>Samen dwars met een andere auto. Value = de ruimte ertussen (m).</summary>
    Tandem,
    /// <summary>Helemaal rond en er met snelheid uit. Value = het aantal deze run.</summary>
    Full360,
    /// <summary>Een plaatwerkdeel eraf tijdens de ketting. Value = aantal, Text = naam van het onderdeel.</summary>
    PartLost,
    /// <summary>Crash: een wiel uit het lood (ophanging of besturing geraakt), eraf of lek. Ketting kwijt.</summary>
    ChainLostCrash,
    /// <summary>Een klap die de ketting overleefde (alleen met schade per onderdeel).</summary>
    Contact,
}

/// <param name="Points">Kettingpunten op het moment van de gebeurtenis.</param>
/// <param name="Value">Extra: aantal drifts in de ketting, of de gemiddelde hoek.</param>
/// <param name="Text">Extra tekst, zoals de naam van een verloren onderdeel.</param>
public readonly record struct DriftEvent(DriftEventKind Kind, float Points, float Multiplier, float Value = 0,
                                         string? Text = null);

/// <summary>Statistieken van één drift-run (sessie in drift-modus).</summary>
public sealed class DriftRunStats
{
    public float TotalPoints { get; set; }
    public float BestChainPoints { get; set; }
    public int ChainsBanked { get; set; }
    public int ChainsLost { get; set; }
    public float PointsLost { get; set; }
    public int Transitions { get; set; }
    public int Spins { get; set; }
    public int Hits { get; set; }
    public float DriftSeconds { get; set; }
    public float AngleSecondsSum { get; set; }
    public float MaxAngleDeg { get; set; }
    public float MaxSpeedKmh { get; set; }

    /// <summary>Deel van de punten dat van krap rijden komt (muur en tandem).</summary>
    public float BonusPoints { get; set; }
    public int NearMisses { get; set; }
    /// <summary>Tikken die je overleefde, met stijlpunten (<see cref="DriftScorer.CleanTouchPoints"/>).</summary>
    public int CleanTouches { get; set; }
    /// <summary>Hele slagen die netjes afliepen (spins tellen apart).</summary>
    public int Full360s { get; set; }
    public float TandemSeconds { get; set; }
    /// <summary>Kleinste gemeten ruimte tot een muur, NaN als er niets gemeten is (m).</summary>
    public float ClosestWall { get; set; } = float.NaN;
    /// <summary>Kleinste ruimte tot de auto naast je tijdens een tandem (m).</summary>
    public float ClosestTandemGap { get; set; } = float.NaN;

    /// <summary>Plaatwerkdelen die er tijdens een ketting af gingen.</summary>
    public int PartsLost { get; set; }
    /// <summary>Kettingen die eindigden omdat een wiel uit het lood, eraf of lek was.</summary>
    public int Crashes { get; set; }
    /// <summary>Deel van de bonus dat van schade komt (verloren delen en plaatwerk).</summary>
    public float DamagePoints { get; set; }

    public float AverageAngleDeg => DriftSeconds > 0 ? AngleSecondsSum / DriftSeconds : 0;

    public void Clear()
    {
        TotalPoints = BestChainPoints = PointsLost = DriftSeconds = AngleSecondsSum = MaxAngleDeg = MaxSpeedKmh = 0;
        ChainsBanked = ChainsLost = Transitions = Spins = Hits = 0;
        BonusPoints = TandemSeconds = DamagePoints = 0;
        NearMisses = Full360s = PartsLost = Crashes = CleanTouches = 0;
        ClosestWall = ClosestTandemGap = float.NaN;
    }
}
