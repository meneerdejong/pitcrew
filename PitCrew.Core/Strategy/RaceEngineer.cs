using System.Globalization;
using System.Text;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Core.Strategy;

/// <summary>
/// Carlo als race engineer: setup, brandstof en tactiek.
///
/// <b>Training, kwalificatie, tijdrit.</b> Carlo verzamelt de hele stint
/// stilletjes. Setupadvies heeft alleen zin als je er iets mee kunt, dus hij
/// geeft het op twee momenten: als je in de box of de garage staat, en
/// ongeveer twee ronden voordat de tank leeg is - dan roept hij je binnen en
/// zegt hij alvast wat hij wil veranderen. Staat er een race gepland, dan
/// zegt hij in de box ook hoeveel brandstof daarvoor nodig is.
///
/// <b>Race.</b> Voor de start het plan: hoeveel ronden, hoeveel liter per
/// ronde, genoeg aan boord of wanneer we stoppen. Onderweg rekent hij elke
/// ronde opnieuw en roept hij de stop om: "Box in lap 12. We need 28 litres
/// and a fresh set of softs", en in de ronde zelf "Box, box". Verder: regen
/// (binnen voor regenbanden, met een scheut brandstof), opdrogen, besparen als
/// het net niet haalt, een undercut van de auto achter je dekken, profiteren
/// als de auto voor je naar binnen gaat, en een goedkope stop onder full
/// course yellow.
///
/// Carlo praat via <see cref="IEngineerOutput"/>; wanneer het echt klinkt
/// (niet door Jacks aftellen heen) regelt de app.
/// </summary>
public sealed class RaceEngineer
{
    private readonly IEngineerOutput _out;
    private static readonly CultureInfo Nl = CultureInfo.GetCultureInfo("nl-NL");

    public RaceEngineer(IEngineerOutput output)
    {
        _out = output;
    }

    // ── Instellingen van buiten ──

    public RacePlan Plan { get; private set; } = new();

    /// <summary>Tot waar een band mag slijten voor hij eraf moet (0..1).</summary>
    public float TyreWearLimit { get; set; } = 0.5f;

    public CarSetupProfile? Car { get; private set; }
    public SetupAdvice? LatestAdvice { get; private set; }
    public StrategySnapshot? LatestSnapshot { get; private set; }

    /// <summary>Wordt aangeroepen als er een nieuwe meting is die bewaard kan worden voor een volgende sessie.</summary>
    public event Action<EngineerHistory>? MeasurementUpdated;

    // ── Sessie ──
    private string _game = "", _track = "", _carName = "", _carClass = "";
    private EngineerSession _session;
    private EngineerHistory? _history;
    private float _sessionStart = float.NaN;
    private float _capacity;
    private float _lastFuel;
    private float _lastRain;
    private CompoundKind _compound;
    private readonly HashSet<CompoundKind> _compoundsSeen = new();

    private readonly FuelModel _fuel = new();
    private StintData _stint = new();
    private readonly Queue<float> _wearPerLap = new();
    private float _wearLapStart = float.NaN;
    private readonly List<float> _lapTimes = new();
    private int _lastLaps = -1;
    private bool _lapDirty = true;
    private float _glitchSince = float.NaN;

    // ── Pits ──
    private PitPhase _pit = PitPhase.None;
    /// <summary>A stop is going on (HandlePit): from the pit entry until the pit state stayed off; whether the car stood still in it.</summary>
    private bool _inStop, _stoppedInStop;
    private float _pitOffSince = float.NaN;
    private float _pitEnterTime = float.NaN, _pitEnterDistance;
    private float _fuelAtEntry, _wearAtEntry;
    private bool _penaltyAtEntry;
    private float _pitLoss = 25f;
    private bool _pitLossMeasured;

    // ── Training ──
    private bool _stintAdviceGiven, _adviceGivenOnTrack, _twoLapSaid, _runDrySaid, _raceFuelSaid, _fuelInfoSaid;
    /// <summary>Laps of the stint at the last advice on the track, and what it was (a second round only says what is new).</summary>
    private int _adviceLap;

    // Setupadvies over de stints heen. In de training van 1 oktober (Spa) zei Carlo vijf keer "raise the rear ride height":
    // na elke stint opnieuw en in elke boxstop, en verder niets. Nu: elk probleem een keer met zijn eerste oplossing;
    // is het er een stint later nog, dan een keer een vervolg ("zit nog niet in de auto", of de volgende stap).
    private sealed class GivenAdvice
    {
        public required SetupChange Change { get; set; }
        public int Stint { get; set; }
        public float Ride { get; set; }
        public bool FollowedUp { get; set; }
    }
    private readonly Dictionary<(Symptom, Axle), GivenAdvice> _given = new();
    private readonly List<(SetupParam P, Axle A)> _tried = new();
    private readonly List<SetupChange> _saidThisStint = new();
    private int _stintNo;
    private bool _checksSaid, _allGoodSaid;

    // The grip of the stint his last setup advice came from: a later stint is held against it (GripEnvelope.Compare), so the
    // driver hears whether the car has more grip, less, or the same as far as the laps can tell (owner, 26 Oct 2026: grip is
    // as important for the setup as for the driving).
    private GripEnvelope? _gripBefore;
    private int _gripBeforeStint = -1;
    /// <summary>
    /// The advice touched the brakes (bias, pressure, ABS, engine braking): only then is the grip under braking held against
    /// the stint before. Otherwise it is mostly the driver: in the Laguna Seca practice of 22 October it rose 11% from the first
    /// stint to the second after an anti-roll bar step, which does not do that to braking.
    /// </summary>
    private bool _gripBraking;

    // Traffic at the pit exit. Per car the lap it is on, when it began and how long the last one took: its pace, to predict
    // where it will be when you come out of the pits. In the multiclass race of 1 October (Spa) Carlo called the stop on the
    // lap planned before the start, and the driver came out right behind GT3 cars, with an LMDh closing in from behind.
    private readonly Dictionary<string, (int Laps, float At, float LapTime)> _carLaps = new();
    private int _heldForTraffic = -1;
    /// <summary>Held once already for this stop: then it is called, whatever the traffic (reset when a stop is made).</summary>
    private bool _trafficHoldUsed;

    // ── Race ──
    private StrategyResult? _race;
    private float _raceStart = float.NaN;
    private bool _preRaceSaid, _pushSaid, _criticalSaid, _skipStopOffered, _fcyCalled;
    /// <summary>The fuel range was said: in a race without a known length, once the consumption is measured.</summary>
    private bool _rangeSaid;
    private int _announcedStopLap = -1, _boxNowLap = -1, _lastSaveLap = -99, _lastInCarLap = -99;
    private int _forcedLap;
    private StopReason _forcedReason;
    private CompoundKind _forcedCompound;
    private int _mandatoryDone;

    // ── Weer ──
    private readonly Queue<(float T, float Rain)> _rainHistory = new();
    private bool _rainCallMade, _dryCallMade, _forecastWarned;
    /// <summary>The rain at Carlo's last call for wets, and how wet it must get before he calls again after the driver stayed out.</summary>
    private float _rainAtCall, _rainRecallAbove;
    private float _dryFrom = float.NaN;
    /// <summary>The lap from which a call for slicks may come again: the driver stayed out on wets, or came in and kept them.
    /// Without it the call came back every other lap: another player's drying Curitiba race (replayed 26 Oct 2026) had "it is
    /// drying out, next lap we box" and "box, box, fresh tyres" on 20 laps in a row.</summary>
    private int _dryRecallLap, _dryCallsLetPass;
    private const int DryRecallLaps = 5, DryCallsMax = 2;

    // ── Andere auto's ──
    private readonly Dictionary<string, bool> _carInPit = new();
    private readonly Dictionary<string, (int Pos, int MyPos)> _carBefore = new();
    private float _lastRivalCall = -1000f;

    public void SetPlan(RacePlan plan)
    {
        Plan = plan.Clone();
        _raceFuelSaid = false;
        // A stop Carlo was holding on to (a mandatory or tyre stop that was passed, called again on the next lap) belongs to the
        // plan as it was: the driver has just told him how the race is ("there is no pit stop in this race"). A stop forced
        // for the weather stays; that is not the plan's.
        if ((_forcedReason & StopReason.Weather) == 0)
        {
            _forcedLap = 0; _forcedReason = StopReason.None; _forcedCompound = CompoundKind.Unknown;
            _announcedStopLap = _boxNowLap = -1;
        }
        _stopsPassed = 0;
        if (_session == EngineerSession.Race) _race = null;
        Publish(null);
    }

    /// <summary>
    /// A mandatory or tyre stop the driver passed is called once more on the next lap, and then no more: he is staying out.
    /// Without this it came back on every lap to the flag (ACC at Spa, 11 November 2026: ten "box this lap" calls in a
    /// twenty-minute race). Fuel that really runs short keeps its own calls (CriticalFuel), and the weather its own recalls.
    /// </summary>
    private const int StopsPassedMost = 2;
    private int _stopsPassed;

    public void SetHistory(EngineerHistory? history)
    {
        _history = history;
        Publish(null);
    }

    public void SetCar(CarSetupProfile car) => Car = car;

    public void StartSession(string game, string track, string car, string carClass, EngineerSession session)
    {
        _game = game; _track = track; _carName = car; _carClass = carClass;
        _session = session;
        _sessionStart = float.NaN;
        _capacity = 0; _lastFuel = 0; _lastRain = 0;
        _compound = CompoundKind.Unknown;
        _compoundsSeen.Clear();
        _fuel.Reset();
        _stint = new StintData();
        _wearPerLap.Clear(); _wearLapStart = float.NaN;
        _lapTimes.Clear(); _lastLaps = -1; _lapDirty = true;
        _pit = PitPhase.None; _pitEnterTime = float.NaN;
        _inStop = _stoppedInStop = false; _pitOffSince = float.NaN;
        _stintAdviceGiven = _adviceGivenOnTrack = _twoLapSaid = _runDrySaid = _raceFuelSaid = _fuelInfoSaid = false;
        _adviceLap = 0;
        _given.Clear(); _tried.Clear(); _saidThisStint.Clear(); LastAdvised = null;
        _carLaps.Clear();
        _heldForTraffic = -1;
        _trafficHoldUsed = false;
        _stintNo = 0;
        _checksSaid = _allGoodSaid = false;
        _gripBefore = null; _gripBeforeStint = -1; _gripBraking = false;
        LatestAdvice = null;
        ResetRace();
        _rainHistory.Clear(); _rainCallMade = _dryCallMade = _forecastWarned = false; _dryFrom = float.NaN;
        _rainAtCall = _rainRecallAbove = 0f;
        _dryRecallLap = _dryCallsLetPass = 0;
        _carInPit.Clear(); _carBefore.Clear(); _lastRivalCall = -1000f;
        _out.Log($"Carlo: sessie {session} - {game} / {track} / {car} ({carClass}). Plan: {Plan.Describe()}");
    }

    private void ResetRace()
    {
        _race = null;
        _raceStart = float.NaN;
        _preRaceSaid = _pushSaid = _criticalSaid = _skipStopOffered = _fcyCalled = false;
        _rangeSaid = false;
        _announcedStopLap = _boxNowLap = -1;
        _stayingOut = false;
        _spokenKnown = false; _spokenStop = _pendingStop = null; _pendingCount = 0;
        _lastSaveLap = _lastInCarLap = -99;
        _forcedLap = 0; _forcedReason = StopReason.None; _forcedCompound = CompoundKind.Unknown;
        _stopsPassed = 0;
        _mandatoryDone = 0;
        _clockSeen = false; _expiryLap = 0;
        _leaderTrail.Clear();
    }

    /// <summary>The game clock of a timed race has been seen running, and the leader's lap that was running when it reached zero.</summary>
    private bool _clockSeen;
    private int _expiryLap;

    /// <summary>Where the leader was at each of the player's lap ends, to know the leader's pace.</summary>
    private readonly Queue<(float Time, float Progress)> _leaderTrail = new();

    private bool RaceLike => _session is EngineerSession.Race or EngineerSession.Formation;
    private bool PracticeLike => _session is EngineerSession.Practice or EngineerSession.Qualify or EngineerSession.TimeTrial;

    // ═══════════════════════════════════════════════════════════════
    // Schattingen
    // ═══════════════════════════════════════════════════════════════

    /// <summary>Liter per ronde voor de race: gemeten, anders van eerder (omgerekend naar de raceinstelling).</summary>
    public float LitresPerLap
    {
        get
        {
            if (Plan.FuelMultiplier <= 0) return 0f;
            // In de race telt hoe je nu rijdt (brandstof sparen werkt meteen
            // door); voor het plan van de race een gewone ronde.
            if (_fuel.HasEstimate) return RaceLike ? _fuel.LitresPerLap : _fuel.MedianLitresPerLap;
            if (_history is { LitresPerLap: > 0 } h)
                return h.LitresPerLap * Plan.FuelMultiplier / MathF.Max(h.FuelMultiplier, 0.1f);
            return 0f;
        }
    }

    public string FuelSource =>
        Plan.FuelMultiplier <= 0 ? "brandstofverbruik staat uit"
        : _fuel.HasEstimate ? "gemeten deze sessie"
        : _history is { LitresPerLap: > 0 } h ? h.Source
        : "nog niet gemeten";

    public float AvgLapTime
    {
        get
        {
            if (_lapTimes.Count > 0)
            {
                var recent = _lapTimes.TakeLast(5).OrderBy(x => x).ToList();
                return recent[recent.Count / 2];
            }
            return _history?.AvgLapTime ?? 0f;
        }
    }

    public float TyreWearPerLap
    {
        get
        {
            if (Plan.TyreWearMultiplier <= 0) return 0f;
            // De eerste ronden slijten meer (inrijden, koude banden); pas vanaf
            // drie ronden en met de mediaan is het een maat voor de stint.
            if (_wearPerLap.Count >= 3)
            {
                var sorted = _wearPerLap.OrderBy(x => x).ToList();
                return sorted[sorted.Count / 2];
            }
            if (_history is { TyreWearPerLap: > 0 } h)
                return h.TyreWearPerLap * Plan.TyreWearMultiplier / MathF.Max(h.TyreMultiplier, 0.1f);
            return 0f;
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Elk meetmoment
    // ═══════════════════════════════════════════════════════════════

    public void Update(EngineerSample s)
    {
        if (float.IsNaN(_sessionStart)) _sessionStart = s.Time;

        // De sessie kan wisselen zonder nieuwe start (opwarmronde → race).
        if (s.Session != _session && s.Session != EngineerSession.Other)
        {
            bool wasRace = RaceLike;
            _session = s.Session;
            if (RaceLike && !wasRace)
            {
                ResetRace();
                // The brief comes nine seconds after the race session begins, not nine seconds after the practice before it.
                _sessionStart = s.Time;
            }
        }

        // Haperingen in de telemetrie (een herstart, laden): de tank staat even
        // op nul of de rondeteller springt terug. Dat is geen lege tank. Houdt
        // het aan (een paar seconden), dan is het een echte herstart.
        bool glitch = (s.FuelLitres < 0.05f && _lastFuel > 2f)
                      || (_lastLaps > 0 && s.LapsCompleted < _lastLaps);
        if (glitch)
        {
            if (float.IsNaN(_glitchSince)) _glitchSince = s.Time;
            if (s.Time - _glitchSince < 3f) return;
            _out.Log("Carlo: telemetrie begint opnieuw - sessie herstart");
            // What was measured is still true for this car on this track: a practice that turns into the race must not
            // start the race without numbers ("no fuel data yet" with six laps behind us, the second real drive).
            if (_fuel.HasEstimate && Plan.FuelMultiplier > 0) _history = Measured();
            StartSession(_game, _track, _carName, _carClass, _session);
        }
        _glitchSince = float.NaN;

        if (s.FuelCapacity > 0) _capacity = s.FuelCapacity;
        var kind = TyreCompounds.Classify(s.Compound);
        if (kind != CompoundKind.Unknown) { _compound = kind; _compoundsSeen.Add(kind); }

        HandlePit(s);

        if (s.InCar && s.Pit == PitPhase.None) _stint.Add(s);
        if (s.InCar)
        {
            _fuel.Update(s.FuelLitres, s.LapsCompleted, s.LastLapTime, s.Pit != PitPhase.None);
            TrackLaps(s);
        }
        _lastFuel = s.FuelLitres;
        _lastRain = s.Rain;

        // Before the start the plan does not depend on what the tank holds, and the driver is usually in the menus: exactly
        // when the numbers can still be entered. Waiting for the car to be on the track meant hearing them at the lights.
        if (RaceLike && !s.RaceStarted && !_preRaceSaid && s.Time - _sessionStart > 9f) PreRaceBrief(s);

        if (!s.InCar) return;
        if (PracticeLike)
        {
            // Setup advice on the track is for a practice run. In qualifying nobody changes the car between two flying laps on
            // Carlo's word over the radio: there the advice waits for the box (PracticePitAdvice).
            if (_session != EngineerSession.Qualify) PracticeAdviceOnTrack(s);
            PracticeTick(s);
        }
        else if (RaceLike) RaceTick(s);
    }

    /// <summary>Rondetijden en bandenslijtage per ronde; ronden door de pits tellen niet.</summary>
    private void TrackLaps(EngineerSample s)
    {
        if (s.Pit != PitPhase.None) _lapDirty = true;
        float wear = s.WorstTyreWear;
        if (!float.IsNaN(_wearLapStart) && wear < _wearLapStart - 0.02f)
        {
            // Nieuwe banden.
            _wearPerLap.Clear();
            _wearLapStart = wear;
        }

        if (_lastLaps < 0) { _lastLaps = s.LapsCompleted; _wearLapStart = wear; return; }
        if (s.LapsCompleted <= _lastLaps) return;

        bool clean = !_lapDirty && s.LapsCompleted == _lastLaps + 1;
        bool firstRaceLap = RaceLike && s.LapsCompleted == 1;
        if (clean && !firstRaceLap && s.LastLapTime > 20f) _lapTimes.Add(s.LastLapTime);
        if (clean && !float.IsNaN(_wearLapStart))
        {
            float d = wear - _wearLapStart;
            // Een sprong in de slijtage (schade, een wissel in de box die het
            // spel pas later meldt) is geen gewone ronde.
            var known = _wearPerLap.OrderBy(x => x).ToList();
            bool outlier = known.Count >= 2 && d > 3f * known[known.Count / 2];
            if (d is > 0.00005f and < 0.2f && !outlier)
            {
                _wearPerLap.Enqueue(d);
                while (_wearPerLap.Count > 5) _wearPerLap.Dequeue();
            }
        }
        _wearLapStart = wear;
        _lapDirty = s.Pit != PitPhase.None;
        _lastLaps = s.LapsCompleted;

        OnLapCompleted(s);
    }

    private void OnLapCompleted(EngineerSample s)
    {
        if (_fuel.HasEstimate && Plan.FuelMultiplier > 0) MeasurementUpdated?.Invoke(Measured());

        if (RaceLike && s.RaceStarted) RaceLap(s);
        Publish(s);
    }

    private EngineerHistory Measured() => new()
    {
        LitresPerLap = _fuel.MedianLitresPerLap,
        FuelMultiplier = Plan.FuelMultiplier,
        AvgLapTime = AvgLapTime,
        BestLapTime = BestLapTime,
        TyreWearPerLap = _wearPerLap.Count > 0 ? _wearPerLap.Average() : 0f,
        TyreMultiplier = Plan.TyreWearMultiplier,
        Source = "",   // the app says "earlier this weekend" in the chosen language
    };

    // ═══════════════════════════════════════════════════════════════
    // Pits
    // ═══════════════════════════════════════════════════════════════

    private void HandlePit(EngineerSample s)
    {
        var before = _pit;
        var now = s.Pit;
        _pit = now;

        // One stop from the pit entry until the pit state has stayed off for PitExitSeconds. Assetto Corsa's pit state comes
        // partly from the pit limiter and flickers in the pit lane: in another player's Suzuka race (replayed 23 Oct 2026)
        // each flicker was a stop of its own, and Carlo said "No fuel went in" twenty times in 17 s while the car waited
        // for its fuel, then "Good stop" three times.
        if (now != PitPhase.None)
        {
            if (!_inStop)
            {
                _inStop = true;
                _stoppedInStop = false;
                _pitEnterTime = s.Time;
                _pitEnterDistance = s.LapDistance;
                _fuelAtEntry = _lastFuel > 0 ? _lastFuel : s.FuelLitres;
                _wearAtEntry = s.WorstTyreWear;
                _penaltyAtEntry = s.PenaltyPending;
            }
            _pitOffSince = float.NaN;
            if (s.Speed < 2f || now is PitPhase.InBox or PitPhase.Garage) _stoppedInStop = true;
        }
        else if (_inStop)
        {
            if (float.IsNaN(_pitOffSince)) _pitOffSince = s.Time;
            else if (s.Time - _pitOffSince >= PitExitSeconds)
            {
                _inStop = false;
                _pitOffSince = float.NaN;
                // Through the pit lane without stopping (a drive-through, the limiter on out on track): no stop to talk about
                if (_stoppedInStop) OnPitExit(s);
            }
        }

        if (now == before) return;
        bool stationary = now is PitPhase.InBox or PitPhase.Garage;
        bool wasStationary = before is PitPhase.InBox or PitPhase.Garage;
        if (stationary && !wasStationary && PracticeLike) PracticePitAdvice(s);
    }

    /// <summary>The pit state off this long before a stop is over (seconds).</summary>
    private const float PitExitSeconds = 3f;

    private void OnPitExit(EngineerSample s)
    {
        bool refuelled = s.FuelLitres > _fuelAtEntry + 1f;
        bool newTyres = s.WorstTyreWear < _wearAtEntry - 0.01f;

        // A penalty served (RaceRoom keeps the pit state "in the box" for the whole drive-through): no stop, no new stint, no
        // mandatory stop done. Carlo said "Clean stop, no more stops" after the drive-through at Imola (28 Oct 2026).
        if (_penaltyAtEntry && !refuelled && !newTyres)
        {
            LogInputs(s, "penalty served");
            if (RaceLike && s.RaceStarted)
                _out.Say(new CoachMessage { Priority = 2, Topic = "strategy", MaxDelay = 20 }.Add("ce_penalty_served"));
            return;
        }

        // Was this stop meant to bring fuel, and did the fuel go in? AMS2 only refuels what the pit menu asks for and
        // PitCrew cannot set that, so a stop can be perfectly clean and still add nothing. Saying "good stop" and planning
        // the next one a lap later (as Carlo did in the first real test race) sounds like he does not know what happened.
        var expected = _race?.NextStop;
        bool noFuelTaken = RaceLike && s.RaceStarted && !refuelled
                           && expected != null && expected.FuelToAdd >= 3f && expected.Lap <= s.LapInProgress;

        // Tijdverlies van de stop: de tijd in de pitstraat min wat die meters op de baan hadden gekost.
        if (!float.IsNaN(_pitEnterTime) && AvgLapTime > 0 && s.TrackLength > 0 && RaceLike && s.RaceStarted)
        {
            float lane = s.Time - _pitEnterTime;
            float meters = s.LapDistance - _pitEnterDistance;
            if (meters < 0) meters += s.TrackLength;
            float racing = meters / (s.TrackLength / AvgLapTime);
            float loss = lane - racing + 2f;
            if (loss is > 5f and < 120f) { _pitLoss = loss; _pitLossMeasured = true; }
        }

        // Een nieuwe stint: verzamelen begint opnieuw.
        _stint = new StintData();
        _stintNo++;
        _trafficHoldUsed = false;
        _saidThisStint.Clear();
        _stintAdviceGiven = _adviceGivenOnTrack = _twoLapSaid = _runDrySaid = false;
        _adviceLap = 0;
        _lapDirty = true;

        if (!RaceLike || !s.RaceStarted) return;

        // A game that gives no tyre wear at all (ACC, AC EVO: zero from start to finish) can never show new tyres: there a stop
        // in the box counts as the mandatory one, or it stayed "still to make" for the rest of the race.
        bool noWearData = _wearAtEntry < 0.0005f && s.WorstTyreWear < 0.0005f && s.LapsCompleted >= 2;
        if (Plan.MandatoryStops > 0 && (!Plan.MandatoryTyreChange || newTyres || noWearData)) _mandatoryDone++;
        _stopsPassed = 0;
        if (refuelled) _criticalSaid = false;
        _rainCallMade = false;
        if (_dryCallMade) DryCallLetPass(s);   // still on wets after this stop: not again at once
        _dryCallMade = false;
        _pushSaid = false;
        _skipStopOffered = false;
        _stayingOut = false;
        if (_forcedLap > 0 && _forcedLap <= s.LapInProgress + 1) { _forcedLap = 0; _forcedCompound = CompoundKind.Unknown; }
        _announcedStopLap = -1;
        _boxNowLap = -1;

        _spokenStop = null;
        Replan(s);
        _spokenStop = _race?.NextStop?.Lap;
        _spokenKnown = _race != null;
        var m = new CoachMessage { Priority = noFuelTaken ? 3 : 1, Topic = "strategy", MaxDelay = 30 };
        if (noFuelTaken) m.Add("ce_stop_no_fuel", new Litres(s.FuelLitres));
        else m.Add("ce_stop_done");
        LogInputs(s, noFuelTaken ? "stop without fuel" : "stop done");
        var next = _race?.NextStop;
        if (_race == null) { }
        else if (next == null) m.Add(_race.FuelSavePerLap > 0 ? "ce_stop_done_save" : "ce_stop_done_to_flag",
                                     new LitresPerLap(_race.FuelSavePerLap));
        else m.Add("ce_stop_done_next", new LapNumber(next.Lap), Work(next));
        _out.Say(m);
    }

    // ═══════════════════════════════════════════════════════════════
    // Training / kwalificatie / tijdrit
    // ═══════════════════════════════════════════════════════════════

    private void PracticeTick(EngineerSample s)
    {
        if (!_fuel.HasEstimate || s.Pit != PitPhase.None) return;
        float lapsLeft = _fuel.LapsTillEmpty(s.FuelLitres);
        if (lapsLeft < 0) return;

        if (!_runDrySaid && lapsLeft < 0.8f)
        {
            _runDrySaid = _twoLapSaid = true;
            _out.Say(new CoachMessage { Priority = 3, Topic = "fuel", MaxDelay = 10 }.Add("ce_practice_run_dry"));
            return;
        }

        if (_twoLapSaid || lapsLeft > 2.3f) return;
        _twoLapSaid = true;

        // Haalt hij deze ronde en de volgende nog, met wat marge? Dan aan het eind van de volgende.
        bool nextLap = lapsLeft >= (1f - s.LapFraction) + 1.15f;
        var m = new CoachMessage { Priority = 2, Topic = "fuel", MaxDelay = 20 };
        m.Add(nextLap ? "ce_practice_two_laps_next" : "ce_practice_two_laps_this", new LapCount(lapsLeft));

        // Said on the track already: the box repeats it briefly, no need to read it out a second time.
        var advice = _stintAdviceGiven ? null : AnalyseStint(s);
        var news = advice is { Enough: true } ? NewAdvice(advice) : null;
        if (news is { Count: > 0 })
        {
            m.Add("ce_setup_ready", new ChangeCount(news.Count));
            SayWithFirstChange(m, news);
            SayChecks(advice!);
            _adviceGivenOnTrack = true;
            _stintAdviceGiven = true;
        }
        else
        {
            _out.Say(m);
        }
    }

    /// <summary>In de box of de garage: nu kun je iets met setupadvies.</summary>
    private void PracticePitAdvice(EngineerSample s)
    {
        // What the driver told him since (talk-back in the setup screen) holds for the recap too: "gearing can't go lower" at
        // 18:48, and at 18:53 in the box "Shorten the final drive a step" all the same (LMU Monza, 23 October)
        _saidThisStint.RemoveAll(c => Car is { } car && (!car.Has(c.Param) || car.Blocked(c.Param, c.Axle, c.Direction)));
        SayGripVerdict(maxDelay: 40, minLaps: GripEnvelope.MinLaps);
        if (_stintAdviceGiven && _adviceGivenOnTrack && _saidThisStint.Count > 0)
        {
            // Onderweg al gezegd; nu kort herhalen, dit is het moment om het te doen.
            var recap = new CoachMessage { Priority = 1, Topic = "setup", MaxDelay = 40 };
            recap.Add("ce_setup_recap");
            foreach (var c in _saidThisStint.Take(3)) recap.Add("ce_change_short", new ChangeRef(c));
            _out.Say(recap);
            _adviceGivenOnTrack = false;
        }
        else if (!_stintAdviceGiven)
        {
            var advice = AnalyseStint(s);
            if (advice.Enough)
            {
                _stintAdviceGiven = true;
                var news = NewAdvice(advice);
                if (advice.Changes.Count == 0)
                    SayAllGood(advice, maxDelay: 40);
                else if (news.Count > 0)
                {
                    SayWithFirstChange(new CoachMessage { Priority = 1, Topic = "setup", MaxDelay = 40 }
                        .Add("ce_setup_opening", new ChangeCount(news.Count)), news);
                    SayChecks(advice);
                }
            }
        }

        SayRaceFuelPlan(s);
    }

    /// <summary>
    /// Advice on the track, once the stint is long enough to say something. Carlo used to speak only in the box or two
    /// laps before the tank ran dry, so a driver who leaves a practice through the menu, or who never boxes, got nothing
    /// (the second real drive: six laps and not a word). After that every eight laps, but only what is new.
    /// </summary>
    private void PracticeAdviceOnTrack(EngineerSample s)
    {
        if (s.Pit != PitPhase.None || _stint.Laps < 3 || _stint.Seconds < 150f) return;
        SayGripVerdict(maxDelay: 60, minLaps: 6);
        if (_adviceLap > 0 && _stint.Laps < _adviceLap + 8) return;

        var advice = AnalyseStint(s);
        if (!advice.Enough) return;
        _adviceLap = _stint.Laps;
        _stintAdviceGiven = true;

        // Alleen wat nieuw is: een probleem dat al gezegd is komt niet elke stint terug (zie NewAdvice).
        var news = NewAdvice(advice);
        if (advice.Changes.Count == 0)
        {
            SayAllGood(advice, maxDelay: 60);
        }
        else if (news.Count > 0)
        {
            _adviceGivenOnTrack = true;
            SayWithFirstChange(new CoachMessage { Priority = 1, Topic = "setup", MaxDelay = 60 }
                .Add("ce_setup_ready", new ChangeCount(news.Count)), news);
            SayChecks(advice);
        }
        SayRaceFuelPlan(s);
    }

    /// <summary>
    /// Once per session: what the race needs, from scratch. How much to put in the car and what to enter in the pit
    /// strategy of the game. What the tank holds now is left out on purpose: before the start it says nothing (AMS2 swaps
    /// the fuel of the setup for the fuel of its pit strategy when the race begins, and a practice ends on a nearly empty
    /// tank). The second real drive got "9.5 litres on board" from the practice tank while the car stood on the grid with 63.
    /// </summary>
    private void SayRaceFuelPlan(EngineerSample s, bool beforeStart = false)
    {
        float lpl = LitresPerLap;
        if (lpl <= 0 || _raceFuelSaid) return;

        // In the race session itself the game knows the length (laps, or the clock); before that the plan does.
        float total = RaceTotalLaps(beforeStart ? s : null, out bool timed);
        if (total <= 0)
        {
            if (Plan.IsSet || _fuelInfoSaid || !(_fuel.HasEstimate || beforeStart)) return;
            _fuelInfoSaid = true;
            _out.Say(new CoachMessage { Priority = 1, Topic = "raceplan", MaxDelay = 60 }
                .Add("ce_practice_fuel_info", new LitresPerLap(lpl)));
            return;
        }
        _raceFuelSaid = true;

        var r = StrategyCalculator.Plan(Input(null, total, preRace: true));
        var m = new CoachMessage { Priority = 1, Topic = "raceplan", MaxDelay = beforeStart ? 90 : 60 };
        m.Add("ce_plan_for_race");
        AddDistance(m, total, timed, lpl, beforeStart && s.SessionTimeRemaining > 0 ? s.SessionTimeRemaining / 60f : Plan.Minutes);
        if (r.FuelSavePerLap > 0)
        {
            m.Add("ce_plan_start_full_save", new Litres(r.StartFuel), new LitresPerLap(r.FuelSavePerLap));
        }
        else if (r.Stops.Count == 0)
        {
            m.Add("ce_plan_start_fuel", new Litres(r.StartFuel), new LapCount(Plan.ReserveLaps));
            m.Add("ce_plan_set_no_stop");
        }
        else
        {
            m.Add("ce_plan_start_fuel_stint", new Litres(r.StartFuel));
            AddStops(m, r, strategy: true);
        }
        if (Plan.Weather == WeatherForecast.RainExpected && Plan.WeatherChangeLap > 0)
            m.Add("ce_plan_forecast_rain", new LapNumber(Plan.WeatherChangeLap));
        _out.Say(m);
        Publish(s);
    }

    private SetupAdvice AnalyseStint(EngineerSample s)
    {
        var car = Car ?? SetupCatalog.For(_game, _carName, _carClass, telemetryHasAbs: s.Abs > 0, telemetryHasTc: s.Tc > 0);
        var advice = SetupAdvisor.Analyse(_stint, car, _track, s.Rain > 0.15f, _tried);
        LatestAdvice = advice;
        _out.AdviceReady(advice);
        if (_stint.Tyres.HasAny) _out.Log($"Carlo: wielen {_stint.Tyres.Describe()}");
        _out.Log($"Carlo: stint {_stint.Laps} ronden, {_stint.Seconds:F0} s, top {_stint.TopGearUsed}/{_stint.NumGears} "
                 + $"({_stint.TopGearMaxRpmFraction:P0}), vol gas {_stint.FullThrottleFraction:P0} -> {advice.Changes.Count} wijzigingen"
                 + (advice.NotAdjustable.Count > 0 ? $", niet verstelbaar: {string.Join(",", advice.NotAdjustable)}" : ""));
        return advice;
    }

    /// <summary>
    /// De berichten voor wat er nieuw is aan dit advies (hooguit drie). Een probleem dat nog niet genoemd is: de reden en
    /// de wijziging. Een probleem dat in een eerdere stint al genoemd is en er nog steeds is: een keer een vervolg. Bij de
    /// rijhoogte ziet Carlo of er iets veranderd is (de rijhoogte op snelheid); zo niet, dan zit de wijziging er nog niet
    /// in. Anders noemt hij de volgende stap. Daarna zwijgt hij erover; het scherm laat het advies wel zien.
    /// </summary>
    /// <summary>
    /// "I have three changes ready for you. Listen." and the first change in one breath, the rest after it. Said as separate
    /// lines, the queue waited for a quiet stretch between them and Jack could speak in between: at Barcelona (AMS2, 22
    /// November 2026) the first change came 12 seconds after the announcement, the last 36.
    /// </summary>
    private void SayWithFirstChange(CoachMessage announce, List<CoachMessage> news)
    {
        if (news.Count > 0) announce.Phrases.AddRange(news[0].Phrases);
        _out.Say(announce);
        foreach (var x in news.Skip(1)) _out.Say(x);
    }

    private List<CoachMessage> NewAdvice(SetupAdvice advice)
    {
        var said = new List<CoachMessage>();
        foreach (var c in advice.Changes.Take(3))
        {
            var key = (c.Why, c.Axle);
            float ride = RideAtSpeed(c.Axle);
            if (!_given.TryGetValue(key, out var g))
            {
                // The same change already advised for another reason (the rear tyres running hot after the exit oversteer) is
                // no news: said again as new it made five "soften the rear anti-roll bar" in one practice (Laguna Seca, 21 Oct).
                // It counts as given for this reason too, so a stint later the follow-up takes it further.
                if (HasAdvised(c.Param, c.Axle, c.Direction))
                {
                    _given[key] = new GivenAdvice { Change = c, Stint = _stintNo, Ride = ride };
                    continue;
                }
                _given[key] = new GivenAdvice { Change = c, Stint = _stintNo, Ride = ride };
                _saidThisStint.Add(c);
                LastAdvised = c;
                NoteGripBefore(c);
                said.Add(new CoachMessage { Priority = 1, Topic = "setup" + (said.Count + 1), MaxDelay = 60 }
                    .Add("ce_change", new SymptomRef(c), new ChangeRef(c)));
                continue;
            }
            if (g.Stint == _stintNo || g.FollowedUp) continue;
            g.FollowedUp = true;

            var m = new CoachMessage { Priority = 1, Topic = "setup" + (said.Count + 1), MaxDelay = 60 };
            float moved = g.Change.Direction == Adjust.Up ? ride - g.Ride : g.Ride - ride;
            if (g.Change.Param == SetupParam.RideHeight && ride > 0 && g.Ride > 0 && moved < 0.15f)
            {
                // De rijhoogte op snelheid is hetzelfde: de wijziging zit er nog niet in.
                m.Add("ce_change_not_in", new SymptomRef(c), new ChangeRef(g.Change));
                _saidThisStint.Add(g.Change);
            }
            else
            {
                _tried.Add((g.Change.Param, g.Change.Axle));
                var next = SetupAdvisor.Analyse(_stint, CarProfile(), _track, false, _tried).Changes
                    .FirstOrDefault(x => x.Why == c.Why && x.Axle == c.Axle);
                if (next == null) continue;
                m.Add("ce_still", new SymptomRef(next)).Add("ce_next_step", new ChangeRef(next));
                _given[key] = new GivenAdvice { Change = next, Stint = _stintNo, Ride = ride, FollowedUp = true };
                _saidThisStint.Add(next);
                LastAdvised = next;
                NoteGripBefore(next);
            }
            said.Add(m);
        }
        _out.Log($"Carlo: setup {advice.Changes.Count} wijzigingen, {said.Count} nieuw te zeggen, al gezegd {_given.Count}");
        return said;
    }

    private float RideAtSpeed(Axle axle) => axle == Axle.Front ? _stint.FrontRideAtSpeed : _stint.RearRideAtSpeed;

    /// <summary>A setup step was advised: this stint's grip is what the next one is held against.</summary>
    private void NoteGripBefore(SetupChange change)
    {
        bool brakes = change.Param is SetupParam.BrakeBias or SetupParam.BrakePressure or SetupParam.Abs or SetupParam.EngineBraking;
        _gripBraking = brakes || (_gripBeforeStint == _stintNo && _gripBefore != null && _gripBraking);
        _gripBefore = _stint.Grip;
        _gripBeforeStint = _stintNo;
    }

    /// <summary>
    /// Once a later stint has enough laps: has the car more grip than in the stint the last advice came from, or less? Only
    /// what is bigger than the noise is named (the laps of both stints and what stints change by themselves), the two
    /// biggest. "The same" is not said: grip moves about 2% between stints with nothing changed, so a stint cannot show that a
    /// step did nothing (experiment-sim, 30 October 2026). Carlo cannot see whether the step went in, so the line says what it
    /// compares with: the stint before his advice. Practice only: in a race nothing changes on the car. On the track he waits
    /// for <paramref name="minLaps"/> laps (more laps, less noise); in the box the stint is what it is.
    /// </summary>
    private void SayGripVerdict(float maxDelay, int minLaps)
    {
        if (_gripBefore is not { } before || _stintNo <= _gripBeforeStint) return;
        var after = _stint.Grip;
        if (!GripBands.Any(b => after.Laps(b) >= minLaps)) return;
        _gripBefore = null;

        var shifts = GripEnvelope.Compare(before, after, out float noise,
            GripBands.Where(b => b != GripBand.Braking || _gripBraking));
        _out.Log($"Carlo: grip tegen stint {_gripBeforeStint}: " + string.Join(", ", GripBands.Select(b =>
                     $"{b} {before.Value(b) / 9.81f:F2}->{after.Value(b) / 9.81f:F2} g ({before.Laps(b)}/{after.Laps(b)} ronden)"))
                 + $"; ruis {noise:F1}%, " + (shifts.Count > 0 ? string.Join(", ", shifts.Select(x => $"{x.Band} {x.Percent:+0.0;-0.0}%")) : "geen verschil"));
        if (shifts.Count == 0) return;
        var m = new CoachMessage { Priority = 1, Topic = "setup-grip", MaxDelay = maxDelay };
        m.Add("ce_grip_intro");
        foreach (var x in shifts.Take(2))
            m.Add($"ce_grip_{(x.Percent > 0 ? "more" : "less")}_{x.Band.ToString().ToLowerInvariant()}", new Percent(MathF.Abs(x.Percent)));
        _out.Say(m);
    }

    private static readonly GripBand[] GripBands = Enum.GetValues<GripBand>();

    /// <summary>The last setup step Carlo advised in this session (for his memory of it next time), or null.</summary>
    public SetupChange? LastAdvised { get; private set; }

    /// <summary>The stint of this session: one more at every exit from the pits (the setup test cuts its laps there).</summary>
    public int StintNumber => _stintNo;

    /// <summary>Has Carlo advised this change in this session, for whatever reason?</summary>
    public bool HasAdvised(SetupParam param, Axle axle, Adjust direction) =>
        _given.Values.Any(g => g.Change.Param == param && g.Change.Axle == axle && g.Change.Direction == direction);

    /// <summary>Niets aan te passen: een keer zeggen, met wat er nagekeken is.</summary>
    private void SayAllGood(SetupAdvice advice, float maxDelay)
    {
        if (_allGoodSaid) return;
        _allGoodSaid = true;
        _out.Say(new CoachMessage { Priority = 1, Topic = "setup", MaxDelay = maxDelay }
            .Add(advice.Wet ? "ce_setup_all_good_wet" : "ce_setup_all_good"));
        SayChecks(advice);
    }

    /// <summary>
    /// Een keer per sessie: wat Carlo nakeek en goed vond (banden, remmen, balans), met de cijfers. Zo weet de coureur
    /// dat spanning, camber en veren bekeken zijn, ook als hij daar niets aan hoeft te doen.
    /// </summary>
    private void SayChecks(SetupAdvice advice)
    {
        if (_checksSaid || advice.Checks.Count == 0) return;
        _checksSaid = true;
        var m = new CoachMessage { Priority = 1, Topic = "setup-ok", MaxDelay = 90 };
        foreach (var c in advice.Checks)
        {
            switch (c.Area)
            {
                case CheckArea.Tyres:
                    m.Add("ce_ok_tyres", (int)MathF.Round(c.A), (int)MathF.Round(c.B), (int)MathF.Round(c.C));
                    break;
                case CheckArea.Brakes:
                    m.Add("ce_ok_brakes", (int)(MathF.Round(c.A / 10) * 10), (int)(MathF.Round(c.B / 10) * 10));
                    break;
                case CheckArea.Balance:
                    m.Add("ce_ok_balance");
                    break;
            }
        }
        _out.Say(m);
    }

    private CarSetupProfile CarProfile() => Car ?? SetupCatalog.For(_game, _carName, _carClass, telemetryHasAbs: false, telemetryHasTc: false);

    // ═══════════════════════════════════════════════════════════════
    // Race
    // ═══════════════════════════════════════════════════════════════

    private void RaceTick(EngineerSample s)
    {
        // While the game loads or restarts a race the tank reads empty (ACC: fuel 0, engine off, for up to 75 seconds after a
        // restart, 11 November 2026). A brief made then said "0.0 litres in the tank" and planned a stop on lap 1. A tank that
        // really is empty shows while the car moves.
        // The same reading made "fuel critical, box now" and a stop for 11 litres at the moment of the restart: nothing is
        // planned or called until the tank can be read.
        bool fuelReadable = s.FuelLitres >= 0.5f || s.Speed > 5f;
        if (!fuelReadable) return;
        if (!_preRaceSaid && s.Time - _sessionStart > 9f) PreRaceBrief(s);
        if (!s.RaceStarted) return;
        if (float.IsNaN(_raceStart)) _raceStart = s.Time;
        if (!_preRaceSaid) PreRaceBrief(s);

        if (_race == null && LitresPerLap > 0 && s.LapsCompleted >= 1) Replan(s);

        TrackCarLaps(s);
        Forecast(s);
        Weather(s);
        Rivals(s);
        FullCourseYellow(s);
        StopCalls(s);
        CriticalFuel(s);
    }

    private void PreRaceBrief(EngineerSample s)
    {
        _preRaceSaid = true;
        float lpl = LitresPerLap;

        // Already out on the grid (or on the formation lap): nothing can go in the car any more, so the plan is the one with what
        // is on board, and only when there is something to do (a stop to enter in the pit strategy, fuel to save): the lights are
        // near. AC EVO starts the race session on the grid, 16 s before the lights go out, and "start with 41 litres" came during
        // the lights with 120 on board (Spa, 22 October). Enough on board: the plan follows after the first lap (Replan).
        bool onGrid = !s.RaceStarted && s.InCar && s.Pit == PitPhase.None;

        // Before the start: what to put in the car and what to enter in the pit strategy, whatever the tank holds now.
        if (!s.RaceStarted && !onGrid)
        {
            if (Plan.FuelMultiplier <= 0 || lpl <= 0)
                _out.Say(new CoachMessage { Priority = 1, Topic = "strategy", MaxDelay = 90 }
                    .Add(Plan.FuelMultiplier <= 0 ? "ce_prerace_fuel_off" : "ce_prerace_no_data"));
            else
                SayRaceFuelPlan(s, beforeStart: true);
            return;
        }

        float total = RaceTotalLaps(s, out bool timed);
        var m = new CoachMessage { Priority = 1, Topic = "strategy", MaxDelay = 45 };

        if (Plan.FuelMultiplier <= 0 || lpl <= 0 || total <= 0)
        {
            if (onGrid) return;
            m.Add(Plan.FuelMultiplier <= 0 ? "ce_prerace_fuel_off" : "ce_prerace_no_data");
            _out.Say(m);
            return;
        }

        var plan = StrategyCalculator.Plan(Input(s, total, preRace: false));
        if (onGrid && plan.Stops.Count == 0 && plan.FuelSavePerLap <= 0) return;
        _race = plan;
        _spokenKnown = true;
        _spokenStop = _race.NextStop?.Lap;
        if (_race.FuelSavePerLap > 0) _lastSaveLap = s.LapsCompleted;
        m.Add("ce_plan_race_intro");
        AddDistance(m, total, timed, lpl, s.SessionTimeRemaining > 0 ? s.SessionTimeRemaining / 60f : Plan.Minutes);
        AddLiveBody(m, _race, s.FuelLitres);
        if (Plan.Weather == WeatherForecast.RainExpected && Plan.WeatherChangeLap > 0)
            m.Add("ce_plan_forecast_rain", new LapNumber(Plan.WeatherChangeLap));
        _out.Say(m);
        Publish(s);
    }

    private void AddDistance(CoachMessage m, float total, bool timed, float lpl, float minutes)
    {
        if (timed) m.Add("ce_plan_minutes", new Minutes(minutes), new LapCount(total), new LitresPerLap(lpl));
        else m.Add("ce_plan_laps", new LapCount(total), new LitresPerLap(lpl));
    }

    /// <summary>Het plan met de brandstof die er nu in zit.</summary>
    private void AddLiveBody(CoachMessage m, StrategyResult r, float fuelOnBoard)
    {
        if (r.FuelSavePerLap > 0)
        {
            m.Add("ce_plan_short_no_refuel", new Litres(r.LitresShortWithoutStop), new LitresPerLap(r.FuelSavePerLap));
            return;
        }
        if (r.Stops.Count == 0)
        {
            m.Add("ce_plan_onboard_ok", new Litres(fuelOnBoard), new Litres(MathF.Max(0f, r.MarginAtFlag)));
            m.Add("ce_plan_no_stop");
            return;
        }
        m.Add("ce_plan_onboard", new Litres(fuelOnBoard));
        AddStops(m, r);
    }

    /// <param name="strategy">Before the start: worded as what to enter in the pit strategy of the game.</param>
    private void AddStops(CoachMessage m, StrategyResult r, bool strategy = false)
    {
        var first = r.Stops[0];
        if (r.Stops.Count == 1) m.Add(strategy ? "ce_plan_set_one_stop" : "ce_plan_one_stop", new LapNumber(first.Lap), Work(first));
        else m.Add(strategy ? "ce_plan_set_stops" : "ce_plan_stops", new StopCount(r.Stops.Count), new LapNumber(first.Lap), Work(first));
    }

    private StopWork Work(PlannedStop? stop) =>
        stop == null ? new StopWork(0, false, CompoundKind.Unknown, LitresPerLap)
                     : new StopWork(stop.FuelToAdd, stop.ChangeTyres, stop.Compound, LitresPerLap);

    /// <summary>The race plan as it stands now (null outside a race, or before Carlo knows the length and the usage): for the driver's questions (TalkBack).</summary>
    public StrategyResult? RacePlanNow => RaceLike ? _race : null;

    /// <summary>What happens at <paramref name="stop"/>, as Carlo says it when he calls it.</summary>
    public StopWork WorkFor(PlannedStop? stop) => Work(stop);

    /// <summary>Elke ronde: klopt het plan nog? Grote verschuivingen worden gemeld.</summary>
    private void RaceLap(EngineerSample s)
    {
        var (leader, _) = Leader(s, Progress(s));
        if (_leaderTrail.Count > 0 && leader < _leaderTrail.Last().Progress) _leaderTrail.Clear();
        _leaderTrail.Enqueue((s.Time, leader));
        while (_leaderTrail.Count > 6) _leaderTrail.Dequeue();

        // Een aangekondigde stop die niet gemaakt is: de coureur blijft buiten.
        bool missed = _announcedStopLap > 0 && _announcedStopLap < s.LapInProgress && s.Pit == PitPhase.None;
        bool missedFuelOnly = false;
        if (missed)
        {
            var skipped = _race?.Stops.FirstOrDefault(x => x.Lap == _announcedStopLap);
            missedFuelOnly = skipped == null || FuelOnly(skipped);
            if (missedFuelOnly) _stayingOut = true;
            // Buiten gebleven terwijl het regent (of opdroogt): opnieuw bekijken en omroepen.
            // Not on the next lap, though: only once it is clearly wetter than at the last call (RainRecallStep). In another player's
            // Silverstone race (replayed 23 Oct 2026) the rain rose slowly, the slicks held their pace until about 0.35, and
            // "box for wets" came on seventeen laps in a row.
            if (skipped != null && (skipped.Reason & StopReason.Weather) != 0)
            {
                if (_dryCallMade) DryCallLetPass(s);
                _rainCallMade = false;
                _dryCallMade = false;
                _rainRecallAbove = _rainAtCall + RainRecallStep;
            }
            // A mandatory or tyre stop that was not made is still due: the plan must not slide it to the middle of what is left. The
            // third real drive: "box in lap 12", missed by one lap, and Carlo moved it to lap 16 of 22.
            else if (skipped != null && (skipped.Reason & (StopReason.Mandatory | StopReason.Tyres)) != 0)
            {
                // Once more on this lap, and after that the driver is staying out (StopsPassedMost)
                if (++_stopsPassed < StopsPassedMost) Force(s.LapInProgress, skipped.Reason, CompoundKind.Unknown);
                else
                {
                    _stayingOut = true;
                    _out.Log($"Carlo: stop passed {_stopsPassed} times, not called again (fuel and weather keep their own calls)");
                }
            }
            _announcedStopLap = -1;
            _boxNowLap = -1;
        }

        // The line crossed in the pit lane: the stop is being made. Its own "stop done" replans once it is over; a plan made
        // now still has the stop ahead and moved it on (28 Oct 2026, RaceRoom Imola: "New plan, we pit in lap 8" while the car
        // stood in its box for the mandatory stop).
        if (s.Pit != PitPhase.None) return;

        Replan(s);
        var after = _race;
        if (after == null)
        {
            // No race length (the game gives none and the race plan is empty): "two clean laps and I will give you the plan" was
            // followed by nothing for the whole race (Assetto Corsa replays, 17 Oct). Then at least how far the fuel goes.
            if (!_rangeSaid && LitresPerLap > 0 && s.FuelLitres > 0 && Plan.FuelMultiplier > 0 && RaceTotalLaps(s, out _) <= 0)
            {
                _rangeSaid = true;
                _out.Say(new CoachMessage { Priority = 1, Topic = "strategy", MaxDelay = 40 }
                    .Add("ce_fuel_range", new LitresPerLap(LitresPerLap), new LapCount(MathF.Floor(s.FuelLitres / LitresPerLap))));
            }
            return;
        }
        int? now = after.NextStop?.Lap;

        // Nog niets gezegd over het plan (voor de start waren er geen cijfers): nu wel.
        if (!_spokenKnown)
        {
            _spokenKnown = true;
            _spokenStop = now;
            var m = new CoachMessage { Priority = 1, Topic = "strategy", MaxDelay = 40 };
            m.Add("ce_plan_race_intro");
            AddLiveBody(m, after, s.FuelLitres);
            _out.Say(m);
            if (after.FuelSavePerLap > 0) _lastSaveLap = s.LapsCompleted;
            return;
        }

        // Buiten gebleven voor een brandstofstop: dat is zijn keus. Eén keer
        // zeggen wat het kost om het zo te halen, en dan niet elke ronde
        // opnieuw "box" roepen - alleen nog als het echt op is (CriticalFuel).
        if (_stayingOut && FuelOnly(after.NextStop))
        {
            if (missed)
            {
                // Wat er echt tekort is tot de streep (zonder de marge), per ronde.
                float margin = MathF.Max(0.3f, Plan.ReserveLaps * 0.5f) * LitresPerLap;
                float short0 = MathF.Max(0f, after.LitresShortWithoutStop - margin);
                float perLap = short0 / MathF.Max(after.LapsToGo, 1f);
                var m = new CoachMessage { Priority = 2, Topic = "strategy", MaxDelay = 25 };
                if (perLap > 0.3f * LitresPerLap)
                {
                    // Zoveel sparen lukt niet: dan toch naar binnen, deze ronde.
                    _stayingOut = false;
                    m.Add("ce_stay_out_impossible", new LitresPerLap(perLap));
                }
                else if (short0 <= 0.05f) m.Add("ce_stay_out_ok");
                else m.Add("ce_stay_out_save", new Litres(short0), new LitresPerLap(perLap));
                _out.Say(m);
            }
            _spokenStop = now;
            FinalStint(s, after);
            return;
        }

        // Is het plan echt anders dan wat Carlo zei? Pas melden als het twee
        // ronden zo blijft (bij een tijdrace schuift de afstand mee met de
        // rondetijd, en dan wil je geen heen-en-weer), tenzij de stop dichtbij is.
        bool differs = (now == null) != (_spokenStop == null)
                       || (now != null && _spokenStop != null && Math.Abs(now.Value - _spokenStop.Value) >= 2);
        // Saving to skip the stop was offered and still does it: no "new plan, box in lap 24" over it (the Laguna Seca race of
        // 21 October had both within 80 seconds). The stop comes back once the saving can no longer close the gap.
        if (differs && _skipStopOffered && now != null && _spokenStop == null && FuelOnly(after.NextStop)
            && after.LitresShortWithoutStop / MathF.Max(after.LapsToGo, 1f) <= 0.1f * LitresPerLap)
            differs = false;
        if (!differs) { _pendingCount = 0; }
        else if (missed && !missedFuelOnly)
        {
            // Een verplichte of bandenstop gemist: de nieuwe "box" volgt vanzelf.
            _spokenStop = now;
            _pendingCount = 0;
        }
        else
        {
            _pendingCount = _pendingStop == now ? _pendingCount + 1 : 1;
            _pendingStop = now;
            bool urgent = now != null && now.Value - s.LapInProgress <= 2;
            // Een stop erbij meld je snel; een stop eraf pas als het ruim
            // haalt (een ronde marge) en dat drie ronden zo blijft. Anders gaat
            // het bij een krappe race heen en weer.
            bool dropping = now == null && _spokenStop != null;
            bool ready = dropping
                ? _pendingCount >= 3 && after.MarginAtFlag >= LitresPerLap
                : _pendingCount >= 2 || urgent;
            if (ready)
            {
                _pendingCount = 0;
                _spokenStop = now;
                var m = new CoachMessage { Priority = 2, Topic = "strategy", MaxDelay = 25 };
                if (now == null && after.FuelSavePerLap <= 0 && after.LapsToGo >= 1.5f)
                    m.Add(after.MarginAtFlag < 0.3f * LitresPerLap ? "ce_plan_changed_no_stop_tight" : "ce_plan_changed_no_stop",
                          new Litres(MathF.Max(0f, after.MarginAtFlag)));
                if (now == null) _announcedStopLap = -1;
                else
                {
                    m.Add("ce_plan_changed_stop", new LapNumber(now.Value), Work(after.NextStop));
                    // Dit is meteen de aankondiging; niet vlak erna nog eens "box in lap ...".
                    _announcedStopLap = now.Value;
                }
                if (m.Phrases.Count > 0) _out.Say(m);
            }
        }

        FuelSaving(s, after);
        FinalStint(s, after);
        InCarAdjustments(s);
    }

    // Wat Carlo het laatst over de volgende stop zei (null: geen stop nodig).
    private bool _spokenKnown;
    private int? _spokenStop, _pendingStop;
    private int _pendingCount;

    private bool _stayingOut;

    /// <summary>Een stop alleen voor brandstof (geen banden, geen verplichting, geen weer).</summary>
    private static bool FuelOnly(PlannedStop? stop) =>
        stop != null && stop.Reason == StopReason.Fuel && !stop.ChangeTyres;

    private void Replan(EngineerSample s)
    {
        float total = RaceTotalLaps(s, out _);
        if (total <= 0 || LitresPerLap <= 0) { _race = null; return; }

        if (_forcedLap > 0 && _forcedLap < s.LapInProgress) _forcedLap = 0;
        _race = StrategyCalculator.Plan(Input(s, total, preRace: false));

        // Een aangekondigde (of in het plan genoemde) stop blijft staan zolang het plan nog een stop in
        // de buurt nodig heeft en de brandstof hem haalt: niet elke ronde een
        // andere ronde omroepen omdat het verbruik een tiende schommelt. Is er
        // geen stop meer nodig, dan vervalt hij (dat meldt RaceLap).
        int anchor = _announcedStopLap >= s.LapInProgress ? _announcedStopLap
                   : _spokenStop is int spoken && spoken >= s.LapInProgress ? spoken : -1;
        // A mandatory stop that was announced is held longer than the three laps of a fuel stop: without a fuel need it is placed in
        // the middle of what is left, and that middle slides on with every lap that is driven ("box in 12" became "box in 16" at the
        // start of lap 12 in the third real drive).
        int tolerance = _race.NextStop is { } nxt && (nxt.Reason & StopReason.Mandatory) != 0 ? 8 : 3;
        if (_forcedLap == 0 && anchor > 0
            && _race.NextStop is { } next && next.Lap != anchor
            && Math.Abs(next.Lap - anchor) <= tolerance)
        {
            float reach = (s.FuelLitres - Plan.ReserveLaps * 0.5f * LitresPerLap) / LitresPerLap;
            if (anchor - Progress(s) <= reach)
            {
                _forcedLap = anchor;
                _forcedReason = next.Reason;
                _forcedCompound = CompoundKind.Unknown;
                _race = StrategyCalculator.Plan(Input(s, total, preRace: false));
                _forcedLap = 0;
                _forcedReason = StopReason.None;
            }
        }
    }

    private float Progress(EngineerSample s)
    {
        if (RaceLike && !s.RaceStarted) return 0f;
        float frac = s.LapFraction;
        // Op de grid (voor de streep) staat de afstand nog op het eind van de vorige ronde.
        if (s.LapsCompleted == 0 && frac > 0.8f && (float.IsNaN(_raceStart) || s.Time - _raceStart < 60f)) frac = 0f;
        return s.LapsCompleted + frac;
    }

    /// <summary>
    /// De raceafstand in ronden. In de race zelf weet het spel het (ronden, of
    /// de klok); daarvoor komt het uit het plan, en bij een tijdrace uit de
    /// rondetijd.
    /// </summary>
    private float RaceTotalLaps(EngineerSample? s, out bool timed)
    {
        timed = false;
        if (s != null && RaceLike)
        {
            if (s.LapsInEvent > 0) return s.LapsInEvent;
            // The clock has run out: what is left is the lap that is running and, in AMS2, the one after it. The plan-based estimate
            // further down does not know that time is up: on its last lap the third real drive was told "box for a splash of
            // fuel" and "fuel critical, one lap left" thirty seconds before the flag, because Carlo counted one lap more.
            // The clock and the flag belong to the leader: the race ends when the leader finishes the lap after the one that was
            // running at zero, and everybody on the lead lap drives that many laps. Counting from the player's own position was a
            // lap short whenever the leader crossed the line before zero and the player after it: Spa, 27 September, P5, Carlo said
            // "15 laps, 4.5 litres to spare, push" with 104 seconds on the clock; the race was 16 laps and the car took the flag
            // with 1.0 litre. The day before at Daytona (P5, "about 18 laps", 20 run) it ran dry on the last lap.
            float progress = Progress(s);
            var (leader, lapsDown) = Leader(s, progress);
            // The plan says whether the race ends one lap after the clock. When it is not filled in (the first real
            // test race was "30 min +1 lap" with an empty plan and Carlo promised 5 litres to spare, then ran the car
            // to 0.0), plan for the extra lap: a lap of fuel too many costs a little weight, one too few a stranded car.
            float extra = Plan.IsSet ? (ExtraLapAfterClock ? 1 : 0) : 1;
            if (_clockSeen && s.RaceStarted && s.SessionTimeRemaining <= 0)
            {
                if (_expiryLap == 0) _expiryLap = (int)MathF.Floor(leader) + 1;
                timed = true;
                return _expiryLap + extra - lapsDown;
            }
            float pace = RaceLengthPace(s);
            if (s.SessionTimeRemaining > 0 && pace > 0)
            {
                _clockSeen = true;
                timed = true;
                // A leader clearly quicker than you (another class, or you are being lapped) laps you again and again: your laps
                // are counted at your own pace, up to the moment the leader takes the flag. Counted as the leader's laps minus the
                // laps you are down now, a GT3 in the LMDh-led Laguna Seca race of 21 October was planned two or three laps too
                // many: "3.5 litres short" and "new plan, box in lap 24" early on, "we make the end, 3.5 litres to spare" later.
                float own = OwnRacePace();
                float leaderPace = LeaderPace;
                if (own > 0 && leaderPace > 0 && own > leaderPace * 1.04f)
                {
                    float leaderAtZero = leader + s.SessionTimeRemaining / leaderPace;
                    float leaderFlagIn = s.SessionTimeRemaining + (MathF.Ceiling(leaderAtZero) - leaderAtZero + extra) * leaderPace;
                    float fracMine = progress - MathF.Floor(progress);
                    return progress + MathF.Ceiling(fracMine + leaderFlagIn / own) - fracMine;
                }
                float frac = leader - MathF.Floor(leader);
                float toGo = MathF.Ceiling(frac + s.SessionTimeRemaining / pace) - frac;
                return leader + toGo + extra - lapsDown;
            }
        }
        if (!Plan.IsSet) return 0f;
        if (Plan.LengthKind == RaceLength.Laps) return Plan.Laps;
        timed = true;
        float planPace = RaceLengthPace(null);
        return planPace > 0 ? MathF.Ceiling(Plan.Minutes * 60f / planPace) + (ExtraLapAfterClock ? 1 : 0) : 0f;
    }

    /// <summary>
    /// The leader's progress in laps (laps completed plus the part of the lap driven) and how many whole laps the player is behind.
    /// Without a usable leader in the list (the player leads, no participant data, a bogus entry) it is the player's own progress.
    /// </summary>
    private (float Progress, int LapsDown) Leader(EngineerSample s, float playerProgress)
    {
        if (!RaceLike || !s.RaceStarted || s.Position <= 1 || s.TrackLength <= 0) return (playerProgress, 0);
        foreach (var c in s.Cars)
        {
            if (c.Position != 1 || c.IsPlayer) continue;
            float frac = Math.Clamp(c.LapDistance / s.TrackLength, 0f, 0.999f);
            // On the grid (before the line) the distance is still at the end of the previous lap, as for the player.
            if (c.LapsCompleted == 0 && frac > 0.8f && (float.IsNaN(_raceStart) || s.Time - _raceStart < 60f)) frac = 0f;
            float lead = c.LapsCompleted + frac;
            // Behind the player (the lap counter and the distance change on different ticks at the line) or far ahead: not trusted.
            if (lead < playerProgress || lead - playerProgress > 5f) return (playerProgress, 0);
            return (lead, (int)MathF.Floor(lead - playerProgress));
        }
        return (playerProgress, 0);
    }

    /// <summary>The leader's lap time over the last laps, from where the leader was at each of the player's lap ends; 0 if unknown.</summary>
    private float LeaderPace
    {
        get
        {
            if (_leaderTrail.Count < 2) return 0f;
            var (t0, p0) = _leaderTrail.Peek();
            var (t1, p1) = _leaderTrail.Last();
            return p1 - p0 >= 1.5f ? (t1 - t0) / (p1 - p0) : 0f;
        }
    }

    /// <summary>
    /// The lap time that decides how many laps a timed race has: the faster of the player's recent laps and the leader's pace, or,
    /// until the leader's pace is known (before the start and the first laps), the best clean lap. The median of the last five
    /// practice laps at Spa was 136 seconds because of a slow lap and the cool-down (the laps were 125), and made a 16-lap race 15;
    /// at Daytona the median of the race before (107 s, traffic) made a 20-lap race 18.
    /// </summary>
    private float RaceLengthPace(EngineerSample? s)
    {
        float avg = AvgLapTime;
        float leader = s is { RaceStarted: true } ? LeaderPace : 0f;
        float other = leader > 0 ? leader : BestLapTime;
        if (avg <= 0) return other;
        return other > 0 ? MathF.Min(avg, other) : avg;
    }

    /// <summary>Your own lap time for counting your laps: the recent laps, but no slower than your best by more than 1% (a spin
    /// in the last laps would make the race a lap shorter than it is, and running dry costs more than a litre too many).</summary>
    private float OwnRacePace()
    {
        float avg = AvgLapTime, best = BestLapTime;
        if (avg <= 0) return best;
        return best > 0 ? MathF.Min(avg, best * 1.01f) : avg;
    }

    /// <summary>The best clean lap of this session, or of the history when this session has none yet; 0 if unknown.</summary>
    public float BestLapTime
    {
        get
        {
            float mine = _lapTimes.Count > 0 ? _lapTimes.Min() : 0f;
            float before = _history?.BestLapTime ?? 0f;
            if (mine <= 0) return before;
            return before > 0 ? MathF.Min(mine, before) : mine;
        }
    }

    /// <summary>
    /// A timed race in AMS2 goes on for one more lap after the lap that is running when the clock reaches zero (the white flag
    /// lap). Both real test races did, and the second one had "30 minutes" in the plan without the extra lap: Carlo promised
    /// 6.5 litres to spare with the flag five laps away, and the car finished with 4.7. The plan's checkbox still counts
    /// for other games.
    /// </summary>
    private bool ExtraLapAfterClock =>
        Plan.ExtraLap || _game.Contains("Automobilista", StringComparison.OrdinalIgnoreCase)
                      || _game.Contains("AMS2", StringComparison.OrdinalIgnoreCase);

    private StrategyInput Input(EngineerSample? s, float totalLaps, bool preRace)
    {
        float lpl = LitresPerLap;
        var dry = _compoundsSeen.Where(c => !TyreCompounds.IsWet(c)).ToList();
        if (Car != null) dry.AddRange(Car.Compounds.Where(c => !TyreCompounds.IsWet(c) && !dry.Contains(c)));
        bool wetNow = s != null ? s.Rain > 0.15f || TyreCompounds.IsWet(_compound) : Plan.Weather == WeatherForecast.Wet;

        var i = new StrategyInput
        {
            TotalLaps = totalLaps,
            Progress = preRace || s == null ? 0f : Progress(s),
            LitresPerLap = lpl,
            TankCapacity = _capacity,
            FuelNow = preRace || s == null ? float.NaN : s.FuelLitres,
            // Vooraf een hele ronde marge in de tank; onderweg is een halve ronde
            // aan de vlag genoeg om te beslissen of er gestopt moet worden.
            ReserveLaps = preRace || s == null ? Plan.ReserveLaps : MathF.Max(0.3f, Plan.ReserveLaps * 0.5f),
            PreStartLitres = Plan.FormationLap ? 0.6f * lpl : 0f,
            RefuellingAllowed = Plan.RefuellingAllowed,
            MandatoryStopsLeft = Math.Max(0, Plan.MandatoryStops - _mandatoryDone),
            MandatoryTyreChange = Plan.MandatoryTyreChange,
            TyreWearNow = preRace || s == null ? 0f : s.WorstTyreWear,
            TyreWearPerLap = TyreWearPerLap,
            TyreWearLimit = TyreWearLimit,
            Compound = _compound,
            DryCompounds = dry,
            WetCompound = WetCompoundFor(s?.Rain ?? 0.3f),
            WetNow = wetNow,
            ForcedStopLap = preRace ? 0 : _forcedLap,
            ForcedStopReason = _forcedReason,
            ForcedCompound = _forcedCompound,
        };

        // De voorspelling telt alleen voor het plan vooraf. In de race gaat
        // Carlo af op wat er echt valt.
        if (preRace && Plan.WeatherChangeLap > 0)
        {
            if (Plan.Weather == WeatherForecast.RainExpected) { i.WeatherChangeLap = Plan.WeatherChangeLap; i.TurnsWet = true; }
            if (Plan.Weather == WeatherForecast.DryingExpected) { i.WeatherChangeLap = Plan.WeatherChangeLap; i.TurnsWet = false; i.WetNow = true; }
        }
        return i;
    }

    /// <summary>Lichte regen en de auto heeft inters: inters. Anders regenbanden.</summary>
    private CompoundKind WetCompoundFor(float rain) =>
        rain < 0.35f && (_compoundsSeen.Contains(CompoundKind.Inter) || Car?.Compounds.Contains(CompoundKind.Inter) == true)
            ? CompoundKind.Inter : CompoundKind.Wet;

    /// <summary>"Box in lap 12" een paar ronden vooruit, en "box, box" in de ronde zelf.</summary>
    private void StopCalls(EngineerSample s)
    {
        var next = _race?.NextStop;
        if (next == null || s.Pit != PitPhase.None) return;
        if (_stayingOut && FuelOnly(next)) return;
        // The driver passed this kind of stop twice: not again, unless the weather asks for it
        if (_stayingOut && _stopsPassed >= StopsPassedMost && (next.Reason & StopReason.Weather) == 0) return;
        int lapsUntil = next.Lap - s.LapInProgress;

        if (lapsUntil is >= 1 and <= 3 && _announcedStopLap != next.Lap && s.LapFraction is > 0.05f and < 0.7f)
        {
            _announcedStopLap = next.Lap;
            _spokenStop = next.Lap;
            _out.Say(new CoachMessage { Priority = 2, Topic = "stop", MaxDelay = 25 }
                .Add("ce_box_in", new LapNumber(next.Lap), Work(next)));
        }

        // Not on the grid: there the car stands just before the line, at 95% of a lap that has not begun, and games that call
        // the race started as soon as the session is live (Assetto Corsa, ACC) had "box this lap" two seconds after the
        // session began (11 November 2026). The race has to be under way: a lap done, or 45 seconds of driving.
        bool underway = s.LapsCompleted > 0 || (!float.IsNaN(_raceStart) && s.Time - _raceStart >= 45f && s.Speed > 15f);
        if (lapsUntil == 0 && _boxNowLap != next.Lap && s.LapFraction > 0.35f && underway)
        {
            _boxNowLap = next.Lap;
            _announcedStopLap = next.Lap;

            // Would you come out in traffic now, and is it clearly better a lap later? Then stay out one more lap, once.
            var now = ForecastRejoin(s, 0);
            if (now is { Cost: >= 1.6f } && !_trafficHoldUsed && CanWaitALap(s, next)
                && ForecastRejoin(s, 1) is { } later && later.Cost <= now.Cost - 1.2f)
            {
                _heldForTraffic = next.Lap + 1;
                _trafficHoldUsed = true;
                Force(next.Lap + 1, next.Reason, next.Compound);
                Replan(s);
                _announcedStopLap = next.Lap + 1;
                _spokenStop = next.Lap + 1;
                LogInputs(s, $"stop a lap later for traffic: {now.Cost:F1} s lost now, {later.Cost:F1} s next lap");
                _out.Say(new CoachMessage { Priority = 3, Topic = "stop", MaxDelay = 15 }
                    .Add("ce_hold_traffic", now.Traffic));
                return;
            }

            var m = new CoachMessage { Priority = 3, Topic = "stop", MaxDelay = 15 };
            m.Add("ce_box_now", Work(next));
            int rejoin = RejoinPosition(s);
            if (rejoin > 0) m.Add("ce_rejoin", new RacePosition(rejoin));
            if (now is { Cost: >= 0.8f }) m.Add("ce_rejoin_traffic", now.Traffic);
            _out.Say(m);
        }
    }

    /// <summary>The lap each car is on and how long its last lap took.</summary>
    private void TrackCarLaps(EngineerSample s)
    {
        foreach (var c in s.Cars)
        {
            if (string.IsNullOrEmpty(c.Name)) continue;
            if (!_carLaps.TryGetValue(c.Name, out var v)) { _carLaps[c.Name] = (c.LapsCompleted, s.Time, 0f); continue; }
            if (c.LapsCompleted == v.Laps) continue;
            float took = s.Time - v.At;
            float lap = c.LapsCompleted == v.Laps + 1 && took is > 10f and < 1200f && !c.InPit ? took : v.LapTime;
            _carLaps[c.Name] = (c.LapsCompleted, s.Time, lap);
        }
    }

    private sealed record RejoinForecast(float Cost, TrafficRef Traffic);

    /// <summary>
    /// Where the others are when you come out of the pits at the end of this lap (or <paramref name="laterLaps"/> later), and
    /// roughly what that costs you: slower-class cars just ahead (you pass them on cold tyres, about a second each), a car of
    /// your own class just ahead (stuck behind it), faster-class cars arriving right behind (you give way). Null without
    /// the field or a lap time.
    /// </summary>
    private RejoinForecast? ForecastRejoin(EngineerSample s, int laterLaps)
    {
        float lap = AvgLapTime;
        if (s.Cars.Count < 2 || lap <= 0 || s.TrackLength <= 0) return null;
        float speed = s.TrackLength / lap;
        float untilStop = (s.TrackLength - s.LapDistance) / speed + laterLaps * lap;
        bool multi = Multiclass(s);

        int slower = 0, faster = 0;
        string slowerClass = "";
        string? rival = null;
        float rivalGap = float.MaxValue;
        foreach (var c in s.Cars)
        {
            if (c.IsPlayer || c.InPit || string.IsNullOrEmpty(c.Name)) continue;
            float pace = _carLaps.TryGetValue(c.Name, out var v) && v.LapTime > 0 ? v.LapTime : lap;
            // How far he is behind you on the track (seconds), and how that changes until you stop.
            float forward = (s.LapDistance - c.LapDistance) % s.TrackLength;
            if (forward < 0) forward += s.TrackLength;
            float behind = forward / speed + (pace - lap) * (untilStop / lap);
            // After the stop: how far he is ahead of you (negative: behind), within half a lap either way.
            float ahead = _pitLoss - behind;
            ahead -= MathF.Round(ahead / lap) * lap;

            bool same = !multi || c.Class.Length == 0 || c.Class == _carClass;
            if (!same && pace > lap * 1.03f && ahead is > 0f and <= 4f)
            {
                slower++;
                if (slowerClass.Length == 0) slowerClass = c.Class;
            }
            else if (same && ahead is > 0f and <= 1.5f && ahead < rivalGap) { rival = c.Name; rivalGap = ahead; }
            else if (!same && pace < lap * 0.97f && ahead is <= 0f and > -1.5f) faster++;
        }
        float cost = slower * 0.9f + (rival != null ? 1.5f : 0f) + faster * 0.5f;
        return new RejoinForecast(cost, new TrafficRef(slower, slowerClass, slower == 0 ? rival : null));
    }

    /// <summary>
    /// Can the stop wait one lap: not for rain, enough fuel for this lap and the next with a little margin, the tyres stay
    /// within their limit, and the race is not nearly over.
    /// </summary>
    private bool CanWaitALap(EngineerSample s, PlannedStop next)
    {
        if ((next.Reason & StopReason.Weather) != 0) return false;
        float lapsOfFuel = _fuel.LapsTillEmpty(s.FuelLitres);
        if (lapsOfFuel >= 0 && lapsOfFuel < (1f - s.LapFraction) + 1.3f) return false;
        if (TyreWearPerLap > 0 && s.WorstTyreWear + 1.2f * TyreWearPerLap > TyreWearLimit) return false;
        return RaceTotalLaps(s, out _) - Progress(s) > 3f;
    }

    /// <summary>More than one class in the field (and we know our own).</summary>
    private bool Multiclass(EngineerSample s) =>
        _carClass.Length > 0 && s.Cars.Select(c => c.Class).Where(c => c.Length > 0).Distinct().Count() >= 2;

    /// <summary>
    /// Waar je terugkomt na de stop: iedereen die minder dan het tijdverlies achter je rijdt, gaat erlangs. In een race met
    /// meer klassen alleen je eigen klasse, en de plaats in die klasse.
    /// </summary>
    private int RejoinPosition(EngineerSample s)
    {
        if (s.Cars.Count < 2 || s.Position <= 0 || AvgLapTime <= 0 || s.TrackLength <= 0) return 0;
        float speed = s.TrackLength / AvgLapTime;
        float me = s.LapsCompleted * s.TrackLength + s.LapDistance;
        bool multi = Multiclass(s);
        int myPlace = multi ? 1 + s.Cars.Count(c => !c.IsPlayer && c.Class == _carClass && c.Position > 0 && c.Position < s.Position)
                            : s.Position;
        int passing = 0;
        foreach (var c in s.Cars)
        {
            if (c.IsPlayer || c.InPit || multi && c.Class != _carClass) continue;
            float gap = (me - (c.LapsCompleted * s.TrackLength + c.LapDistance)) / speed;   // >0: achter ons
            if (gap > 0 && gap < _pitLoss) passing++;
        }
        return myPlace + passing;
    }

    private void CriticalFuel(EngineerSample s)
    {
        float lpl = LitresPerLap;
        if (_criticalSaid || lpl <= 0 || s.Pit != PitPhase.None || !Plan.RefuellingAllowed) return;
        float lapsLeft = s.FuelLitres / lpl;
        float toGo = RaceTotalLaps(s, out _) - Progress(s);
        if (lapsLeft < 1.3f && toGo > lapsLeft + 0.1f)
        {
            _criticalSaid = true;
            _out.Say(new CoachMessage { Priority = 3, Topic = "fuel", MaxDelay = 10 }
                .Add("ce_fuel_critical", new LapCount(lapsLeft)));
        }
    }

    /// <summary>
    /// Net niet genoeg: besparen. Is het tekort klein en mag er bijgetankt
    /// worden, dan is besparen goedkoper dan een stop - dat biedt Carlo aan.
    /// </summary>
    private void FuelSaving(EngineerSample s, StrategyResult r)
    {
        float lpl = LitresPerLap;
        float toGo = r.LapsToGo;
        if (lpl <= 0 || toGo < 2) return;

        if (r.FuelSavePerLap > 0 && s.LapsCompleted - _lastSaveLap >= 5)
        {
            _lastSaveLap = s.LapsCompleted;
            _out.Say(new CoachMessage { Priority = 1, Topic = "fuel", MaxDelay = 30 }
                .Add("ce_fuel_save", new Litres(r.LitresShortWithoutStop), new LitresPerLap(r.FuelSavePerLap)));
            return;
        }

        // Alleen een stop voor brandstof, en maar een klein beetje tekort.
        bool onlyFuel = r.Stops.Count == 1 && r.Stops[0].Reason == StopReason.Fuel && Plan.MandatoryStops <= _mandatoryDone;
        float perLap = r.LitresShortWithoutStop / MathF.Max(toGo, 1f);
        if (onlyFuel && !_skipStopOffered && toGo >= 5 && r.LitresShortWithoutStop > 0 && perLap <= 0.08f * lpl)
        {
            _skipStopOffered = true;
            _out.Say(new CoachMessage { Priority = 1, Topic = "fuel", MaxDelay = 30 }
                .Add("ce_fuel_skip_stop", new Litres(r.LitresShortWithoutStop), new LitresPerLap(perLap)));
        }
    }

    /// <summary>One line with the inputs of a strategy statement, so a wrong call can be explained afterwards.</summary>
    private void LogInputs(EngineerSample s, string why)
    {
        try
        {
            float total = RaceTotalLaps(s, out bool timed);
            var (leader, down) = Leader(s, Progress(s));
            _out.Log($"{why}: ronde {s.LapInProgress} van {total:F1}{(timed ? " (tijdrace)" : "")}, tank {s.FuelLitres:F1} l, "
                     + $"{LitresPerLap:F2} l/ronde, gemiddelde ronde {AvgLapTime:F1} s, tempo voor de lengte {RaceLengthPace(s):F1} s, "
                     + $"P{s.Position}, leider op {leader:F2}{(down > 0 ? $" ({down} ronde(n) achter)" : "")}, tijd over {s.SessionTimeRemaining:F0} s, "
                     + $"plan {Plan.Describe()}, volgende stop {(_race?.NextStop is { } n ? $"ronde {n.Lap} +{n.FuelToAdd:F0} l" : "geen")}");
        }
        catch (Exception) { /* logging must never disturb the engineer */ }
    }

    private void FinalStint(EngineerSample s, StrategyResult r)
    {
        float lpl = LitresPerLap;
        if (_pushSaid || r.Stops.Count > 0 || lpl <= 0 || _forcedLap >= s.LapInProgress) return;
        if (s.Rain >= 0.12f && !TyreCompounds.IsWet(_compound)) return;
        if (r.LapsToGo > 5 || r.LapsToGo < 1.5f) return;
        if (r.MarginAtFlag < 0.5f * lpl) return;
        if (!float.IsNaN(r.TyreWearAtFlag) && r.TyreWearAtFlag > TyreWearLimit) return;
        _pushSaid = true;
        LogInputs(s, $"final push ({r.MarginAtFlag:F1} l spare, {r.LapsToGo:F1} laps to go)");
        _out.Say(new CoachMessage { Priority = 1, Topic = "strategy", MaxDelay = 30 }
            .Add("ce_final_push", new Litres(r.MarginAtFlag)));
    }

    /// <summary>
    /// In de race kan alleen wat in de auto zelf verstelbaar is: remverdeling,
    /// TC, ABS, motorrem. Alleen bij duidelijk bewijs, en niet te vaak.
    /// </summary>
    private void InCarAdjustments(EngineerSample s)
    {
        if (s.LapsCompleted < 3 || s.LapsCompleted - _lastInCarLap < 8) return;
        var car = Car ?? SetupCatalog.For(_game, _carName, _carClass, telemetryHasAbs: s.Abs > 0, telemetryHasTc: s.Tc > 0);
        var advice = SetupAdvisor.Analyse(_stint, car, _track, s.Rain > 0.15f);
        var inCar = advice.Changes.FirstOrDefault(c => c.Severity >= 2 && c.Param is SetupParam.BrakeBias
            or SetupParam.TractionControl or SetupParam.Abs or SetupParam.EngineBraking);
        if (inCar == null) return;
        _lastInCarLap = s.LapsCompleted;
        _out.Say(new CoachMessage { Priority = 1, Topic = "incar", MaxDelay = 30 }
            .Add("ce_incar", new SymptomRef(inCar), new ChangeRef(inCar)));
    }

    // ── Weer ──

    private void Forecast(EngineerSample s)
    {
        if (_forecastWarned || Plan.Weather != WeatherForecast.RainExpected || Plan.WeatherChangeLap <= 0) return;
        if (TyreCompounds.IsWet(_compound)) return;
        if (s.LapInProgress == Plan.WeatherChangeLap - 2 && s.LapFraction > 0.2f)
        {
            _forecastWarned = true;
            _out.Say(new CoachMessage { Priority = 1, Topic = "weather", MaxDelay = 30 }.Add("ce_forecast_soon"));
        }
    }

    private void Weather(EngineerSample s)
    {
        _rainHistory.Enqueue((s.Time, s.Rain));
        while (_rainHistory.Count > 0 && s.Time - _rainHistory.Peek().T > 90f) _rainHistory.Dequeue();
        float old = _rainHistory.Count > 0 && s.Time - _rainHistory.Peek().T >= 45f ? _rainHistory.Peek().Rain : s.Rain;
        float rising = s.Rain - old;
        float toGo = RaceTotalLaps(s, out _) - Progress(s);
        bool onWets = TyreCompounds.IsWet(_compound);

        var limits = RainLimitsFor(_game);
        if (!onWets && !_rainCallMade && s.Pit == PitPhase.None && toGo >= 2f && s.Rain >= _rainRecallAbove)
        {
            bool heavy = s.Rain >= limits.Heavy;
            bool front = s.Rain >= limits.Front || (s.Rain >= limits.Damp && rising >= RainRising);
            if (heavy || front)
            {
                _rainCallMade = true;
                _rainAtCall = s.Rain;
                _dryFrom = float.NaN;
                int lap = heavy && s.LapFraction < 0.7f ? s.LapInProgress : s.LapInProgress + 1;
                Force(lap, StopReason.Weather, WetCompoundFor(s.Rain));
                Replan(s);
                var stop = _race?.Stops.FirstOrDefault(x => x.Lap == lap);
                var work = stop != null ? Work(stop) : new StopWork(0, true, WetCompoundFor(s.Rain), LitresPerLap);
                if (lap == s.LapInProgress) _boxNowLap = lap;
                _announcedStopLap = lap;
                _spokenStop = lap;
                _out.Say(new CoachMessage { Priority = heavy ? 3 : 2, Topic = "stop", MaxDelay = 20 }
                    .Add(heavy ? "ce_rain_box_now" : "ce_rain_front", work));
            }
        }

        if (onWets)
        {
            if (s.Rain < limits.Dry) { if (float.IsNaN(_dryFrom)) _dryFrom = s.Time; }
            else _dryFrom = float.NaN;

            if (!_dryCallMade && !float.IsNaN(_dryFrom) && s.Time - _dryFrom > 180f && toGo >= 3f && s.Pit == PitPhase.None
                && s.LapInProgress >= _dryRecallLap)
            {
                _dryCallMade = true;
                int lap = s.LapInProgress + 1;
                Force(lap, StopReason.Weather, CompoundKind.Unknown);
                _forcedCompound = BestDryForRest(s);
                Replan(s);
                var stop = _race?.Stops.FirstOrDefault(x => x.Lap == lap);
                _announcedStopLap = lap;
                _spokenStop = lap;
                _out.Say(new CoachMessage { Priority = 2, Topic = "stop", MaxDelay = 20 }
                    .Add("ce_drying", stop != null ? Work(stop) : new StopWork(0, true, _forcedCompound, LitresPerLap)));
            }
        }
    }

    /// <summary>The driver let a call for slicks pass: again after DryRecallLaps, and after DryCallsMax not at all (his choice).</summary>
    private void DryCallLetPass(EngineerSample s) =>
        _dryRecallLap = ++_dryCallsLetPass >= DryCallsMax ? int.MaxValue : s.LapInProgress + DryRecallLaps;

    /// <summary>How much wetter it must get before Carlo calls for wets again after the driver stayed out (rain 0..1).</summary>
    private const float RainRecallStep = 0.1f;

    /// <summary>
    /// Rain (0..1) from which Carlo calls for wets this lap (RainHeavy), next lap (RainFront, or RainDamp when it rose by
    /// RainRising in 45 s or more); on wets, below RainDry for three minutes he calls the slicks. The talk-back answer to
    /// "wets or slicks?" uses the same limits (<see cref="RainLimitsFor"/>), so it never says other than his call.
    /// </summary>
    public const float RainHeavy = 0.25f, RainFront = 0.12f, RainDamp = 0.04f, RainRising = 0.03f, RainDry = 0.02f;

    /// <summary>The rain limits of one game (see RainHeavy...).</summary>
    public readonly record struct RainLimits(float Heavy, float Front, float Damp, float Dry);

    public static readonly RainLimits DefaultRain = new(RainHeavy, RainFront, RainDamp, RainDry);

    /// <summary>
    /// AMS2 gives light rain as 0.2 and puts it on as steps (0.2, 0.4, 0.6, 0.8). In 66 races of other players (27 Oct 2026),
    /// on the tyres they started on, the slicks were as fast as their own dry laps up to 0.25 (0.0 to +0.7 %, 100 laps) and
    /// 2.5 to 3.7 % slower above it. The default limits called for wets from 0.12, and from 0.04 when it rose: in 17 of the
    /// 30 races where it rose like that the rain never went past 0.2, and most of those calls were not taken (a stop costs
    /// 25-60 s). Here the rising rain has no limit of its own: it goes past RainFront first.
    /// </summary>
    public static readonly RainLimits Ams2Rain = new(Heavy: 0.40f, Front: 0.25f, Damp: 0.25f, Dry: RainDry);

    public static RainLimits RainLimitsFor(string? game) =>
        game != null && (game.Contains("Automobilista", StringComparison.OrdinalIgnoreCase) || game.Contains("AMS2", StringComparison.OrdinalIgnoreCase))
            ? Ams2Rain : DefaultRain;

    private CompoundKind BestDryForRest(EngineerSample s)
    {
        var dry = _compoundsSeen.Where(c => !TyreCompounds.IsWet(c)).ToList();
        if (dry.Count == 0) return CompoundKind.Unknown;
        return dry.Contains(CompoundKind.Soft) ? CompoundKind.Soft : dry[0];
    }

    private void Force(int lap, StopReason reason, CompoundKind compound)
    {
        _forcedLap = lap;
        _forcedReason = reason;
        _forcedCompound = compound;
    }

    // ── Tactiek tegen anderen ──

    private void Rivals(EngineerSample s)
    {
        if (s.Cars.Count == 0 || AvgLapTime <= 0 || s.TrackLength <= 0 || s.Position <= 0) return;
        float speed = s.TrackLength / AvgLapTime;
        float me = s.LapsCompleted * s.TrackLength + s.LapDistance;

        foreach (var c in s.Cars)
        {
            if (c.IsPlayer || string.IsNullOrEmpty(c.Name)) continue;
            bool was = _carInPit.TryGetValue(c.Name, out var w) && w;
            _carInPit[c.Name] = c.InPit;
            if (!c.InPit) _carBefore[c.Name] = (c.Position, s.Position);
            if (!c.InPit || was || s.Pit != PitPhase.None) continue;
            if (s.Time - _lastRivalCall < 60f) continue;

            // Ahead or behind is decided by where he was before he boxed: from the pit entry on the order shuffles, and a
            // leader who boxes drops behind the player in the very sample that tells us he boxed (Carlo called that "behind
            // us has boxed for the undercut" and sent the player in a lap early, the second real drive).
            (int Pos, int MyPos) before = _carBefore.TryGetValue(c.Name, out var b) ? b : (c.Position, s.Position);
            float gap = Math.Abs(((c.LapsCompleted * s.TrackLength + c.LapDistance) - me) / speed);
            var next = _race?.NextStop;

            if (before.Pos == before.MyPos - 1 && gap < 5f && (next == null || next.Lap > s.LapInProgress))
            {
                _lastRivalCall = s.Time;
                _out.Say(new CoachMessage { Priority = 1, Topic = "rival", MaxDelay = 10 }
                    .Add("ce_rival_ahead_pitted", new DriverName(c.Name)));
            }
            else if (before.Pos == before.MyPos + 1 && gap < 5f && next != null
                     && next.Lap - s.LapInProgress is >= 1 and <= 3)
            {
                _lastRivalCall = s.Time;
                int lap = s.LapFraction < 0.5f ? s.LapInProgress : s.LapInProgress + 1;
                Force(lap, StopReason.Tyres | (next.Reason & StopReason.Fuel), CompoundKind.Unknown);
                Replan(s);
                if (lap == s.LapInProgress) _boxNowLap = lap;
                _announcedStopLap = lap;
                _spokenStop = lap;
                var stop = _race?.Stops.FirstOrDefault(x => x.Lap == lap);
                _out.Say(new CoachMessage { Priority = 2, Topic = "stop", MaxDelay = 15 }
                    .Add(lap == s.LapInProgress ? "ce_rival_undercut_now" : "ce_rival_undercut_next",
                         new DriverName(c.Name), Work(stop)));
            }
        }
    }

    private void FullCourseYellow(EngineerSample s)
    {
        if (!s.FullCourseYellow) { _fcyCalled = false; return; }
        if (_fcyCalled || !s.PitsOpen || s.Pit != PitPhase.None) return;
        var next = _race?.NextStop;
        float toGo = RaceTotalLaps(s, out _) - Progress(s);
        if (next == null || next.Lap - s.LapInProgress > 5 || toGo < 3f) return;

        _fcyCalled = true;
        int lap = s.LapFraction < 0.7f ? s.LapInProgress : s.LapInProgress + 1;
        Force(lap, next.Reason, CompoundKind.Unknown);
        Replan(s);
        if (lap == s.LapInProgress) _boxNowLap = lap;
        _announcedStopLap = lap;
        _spokenStop = lap;
        var stop = _race?.Stops.FirstOrDefault(x => x.Lap == lap);
        _out.Say(new CoachMessage { Priority = 3, Topic = "stop", MaxDelay = 12 }
            .Add(lap == s.LapInProgress ? "ce_fcy_box_now" : "ce_fcy_box_next", Work(stop)));
    }

    // ═══════════════════════════════════════════════════════════════
    // Voor het scherm en de AI-chat
    // ═══════════════════════════════════════════════════════════════

    private void Publish(EngineerSample? s)
    {
        float lpl = LitresPerLap;
        bool live = RaceLike && s is { RaceStarted: true };
        StrategyResult? result = null;
        float total = 0f;
        bool timed = false;

        if (RaceLike && _race != null) { result = _race; total = _race.TotalLaps; }
        else if (lpl > 0 && Plan.IsSet)
        {
            total = RaceTotalLaps(null, out timed);
            if (total > 0) result = StrategyCalculator.Plan(Input(null, total, preRace: true));
        }

        var nl = new StringBuilder();
        var en = new StringBuilder();
        nl.AppendLine($"Plan: {Plan.Describe()}" + (Plan.Source.Length > 0 ? $" ({Plan.Source})" : ""));
        en.AppendLine($"Race plan: {DescribeEnglish()}");

        if (lpl > 0)
        {
            nl.AppendLine(string.Format(Nl, "Verbruik: {0:0.00} l/ronde ({1})", lpl, FuelSource));
            en.AppendLine(string.Format(CultureInfo.InvariantCulture, "Fuel use: {0:0.00} L/lap ({1})", lpl, _fuel.HasEstimate ? "measured this session" : "from earlier sessions"));
        }
        else
        {
            nl.AppendLine($"Verbruik: {FuelSource}");
            en.AppendLine("Fuel use: not measured yet");
        }
        if (AvgLapTime > 0)
        {
            nl.AppendLine($"Rondetijd: {LapTime(AvgLapTime)}");
            en.AppendLine($"Average lap: {LapTime(AvgLapTime)}");
        }
        if (TyreWearPerLap > 0)
        {
            nl.AppendLine(string.Format(Nl, "Banden: {0:0.00}% slijtage per ronde (slechtste band)", TyreWearPerLap * 100));
            en.AppendLine(string.Format(CultureInfo.InvariantCulture, "Tyre wear: {0:0.00}% per lap (worst tyre)", TyreWearPerLap * 100));
        }

        if (result != null)
        {
            if (!result.PreRace)
            {
                float fuelNow = s?.FuelLitres ?? _lastFuel;
                int inProgress = s?.LapInProgress ?? Math.Max(1, _lastLaps + 1);
                int lap = Math.Min(inProgress, (int)MathF.Ceiling(total));
                nl.AppendLine(string.Format(Nl, "Nu: {0:0.0} l in de tank, ronde {1} van {2:0}", fuelNow, lap, total));
                en.AppendLine(string.Format(CultureInfo.InvariantCulture, "Now: {0:0.0} L in the tank, lap {1} of {2:0}", fuelNow, lap, total));
            }
            else
            {
                nl.AppendLine(string.Format(Nl, "Race: {0:0} ronden → start met {1:0} l", total, result.StartFuel));
                en.AppendLine(string.Format(CultureInfo.InvariantCulture, "Race: {0:0} laps, start with {1:0} L", total, result.StartFuel));
            }

            if (result.FuelSavePerLap > 0)
            {
                nl.AppendLine(string.Format(Nl, "Te kort: {0:0.0} l → {1:0.00} l per ronde besparen", result.LitresShortWithoutStop, result.FuelSavePerLap));
                en.AppendLine(string.Format(CultureInfo.InvariantCulture, "Short by {0:0.0} L: save {1:0.00} L per lap", result.LitresShortWithoutStop, result.FuelSavePerLap));
            }
            else if (result.Stops.Count == 0)
            {
                nl.AppendLine(string.Format(Nl, "Geen stop nodig, {0:0.0} l over aan de finish", MathF.Max(0, result.MarginAtFlag)));
                en.AppendLine(string.Format(CultureInfo.InvariantCulture, "No stop needed, {0:0.0} L left at the flag", MathF.Max(0, result.MarginAtFlag)));
            }
            foreach (var stop in result.Stops)
            {
                nl.AppendLine($"Stop ronde {stop.Lap}: {DescribeStopNl(stop)}");
                en.AppendLine($"Stop at the end of lap {stop.Lap}: {DescribeStopEn(stop)}");
            }
        }
        if (_pitLossMeasured) { nl.AppendLine($"Tijdverlies pitstop: {_pitLoss:0} s"); en.AppendLine($"Pit stop time loss: {_pitLoss:0} s"); }

        int nowLap = 0;
        if (result is { PreRace: false })
            nowLap = Math.Min(s?.LapInProgress ?? Math.Max(1, _lastLaps + 1), (int)MathF.Ceiling(total));
        var sourceKind = Plan.FuelMultiplier <= 0 ? FuelSourceKind.Off
            : _fuel.HasEstimate ? FuelSourceKind.Measured
            : _history is { LitresPerLap: > 0 } ? FuelSourceKind.History
            : FuelSourceKind.None;

        LatestSnapshot = new StrategySnapshot
        {
            Plan = Plan.Clone(), Result = result, LitresPerLap = lpl, FuelSource = FuelSource,
            AvgLapTime = AvgLapTime, TyreWearPerLap = TyreWearPerLap, Live = live,
            FuelNow = s?.FuelLitres ?? _lastFuel, LapInProgress = s?.LapInProgress ?? 0,
            Summary = nl.ToString().TrimEnd(), SummaryEnglish = en.ToString().TrimEnd(),
            FuelSourceKind = sourceKind, HistorySource = _history?.Source ?? "",
            TotalLaps = total, NowLap = nowLap, PitLoss = _pitLossMeasured ? _pitLoss : 0f,
        };
        _out.StrategyReady(LatestSnapshot);
    }

    private static string DescribeStopNl(PlannedStop s)
    {
        var parts = new List<string>();
        if (s.FuelToAdd > 0) parts.Add($"{s.FuelToAdd:0} l");
        if (s.ChangeTyres) parts.Add(s.Compound switch
        {
            CompoundKind.Soft => "softs", CompoundKind.Medium => "mediums", CompoundKind.Hard => "hards",
            CompoundKind.Inter => "inters", CompoundKind.Wet => "regenbanden", _ => "nieuwe banden",
        });
        if (parts.Count == 0) parts.Add("alleen de verplichte stop");
        return string.Join(" + ", parts);
    }

    private static string DescribeStopEn(PlannedStop s)
    {
        var parts = new List<string>();
        if (s.FuelToAdd > 0) parts.Add($"{s.FuelToAdd:0} L fuel");
        if (s.ChangeTyres) parts.Add(s.Compound == CompoundKind.Unknown ? "fresh tyres" : $"{s.Compound} tyres");
        if (parts.Count == 0) parts.Add("mandatory stop only");
        return string.Join(" + ", parts);
    }

    private string DescribeEnglish()
    {
        if (!Plan.IsSet) return "not set";
        var p = new List<string> { Plan.LengthKind == RaceLength.Laps ? $"{Plan.Laps} laps" : $"{Plan.Minutes} minutes" };
        if (Plan.FuelMultiplier != 1) p.Add($"fuel usage {Plan.FuelMultiplier:0.#}x");
        if (Plan.TyreWearMultiplier != 1) p.Add($"tyre wear {Plan.TyreWearMultiplier:0.#}x");
        if (!Plan.RefuellingAllowed) p.Add("no refuelling");
        if (Plan.MandatoryStops > 0) p.Add($"{Plan.MandatoryStops} mandatory stop(s)");
        if (Plan.Weather == WeatherForecast.RainExpected) p.Add(Plan.WeatherChangeLap > 0 ? $"rain expected around lap {Plan.WeatherChangeLap}" : "rain expected");
        if (Plan.Weather == WeatherForecast.Wet) p.Add("wet race");
        return string.Join(", ", p);
    }

    private static string LapTime(float seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
    }
}
