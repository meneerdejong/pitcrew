using System.Diagnostics;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services.Ocr;

namespace PitCrewSharp.Services;

/// <summary>
/// Carlo als race engineer (zie <see cref="RaceEngineer"/>): setupadvies op
/// het moment dat je er iets mee kunt, het brandstofplan voor de race, en de
/// strategie tijdens de race. Hier wordt hij aan de telemetrie en de stem
/// gehangen.
///
/// Carlo krijgt ook meetmomenten als het spel in het menu of de garage staat:
/// juist daar, als je de setup gaat aanpassen, heeft zijn advies zin.
///
/// Zijn berichten gaan via een eigen rij. Een stopoproep mag niet wachten
/// op de gewone 12 seconden tussen coaches ("box, box" twee seconden na Fred
/// is prima), maar hij praat nooit door Jacks aftellen heen en een bericht
/// dat te lang heeft gewacht vervalt: "box deze ronde" na de pitingang
/// klopt niet meer.
/// </summary>
public partial class CoachingEngine
{
    private RaceEngineer? _engineer;
    private CarloPhrases? _carloPhrases;
    private readonly EngineerSample _engineerSample = new();
    private readonly Stopwatch _engineerClock = Stopwatch.StartNew();
    private readonly List<(CoachMessage Msg, float At)> _carloQueue = new();

    public RaceEngineer? Engineer => _engineer;
    public CarloPhrases? CarloPhrases => _carloPhrases;
    public SetupCapabilityService? SetupCapabilities { get; set; }
    private int _setupCapabilitiesRevision;

    /// <summary>Carlo heeft na een stint zijn setupadvies klaar.</summary>
    public event EventHandler<SetupAdvice>? OnCarloSetupAdvice;

    /// <summary>De strategie is bijgewerkt (plan, verbruik, stops).</summary>
    public event EventHandler<StrategySnapshot>? OnCarloStrategy;

    /// <summary>Een nieuwe meting (verbruik, rondetijd, slijtage) om te bewaren voor een volgende sessie.</summary>
    public event EventHandler<EngineerHistory>? OnCarloMeasurement;

    /// <summary>Eigen aanvullingen op wat een auto kan verstellen (zie SetupCatalog). Tests point it at a scratch file.</summary>
    public static string CarloOverridesPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "carlo_setup_overrides.json");

    /// <summary>
    /// What the setup screens of AMS2 and RaceRoom showed, per car (their setup files are encrypted), and the pictures of the
    /// first ones, to check the reading against. Tests point it elsewhere.
    /// </summary>
    public static string CarloSetupScreensPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "carlo_setup_screens.json");
    public static string SetupScreenPictures { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "SetupScreens");

    private static SetupScreenWatcher? _setupScreenWatcher;
    private static readonly object SetupScreenLock = new();
    private static SetupScreenWatcher SetupScreens
    {
        get
        {
            lock (SetupScreenLock)
                return _setupScreenWatcher ??= new SetupScreenWatcher(CarloSetupScreensPath, SetupScreenPictures);
        }
    }

    private volatile bool _setupOptionsEdited;

    /// <summary>
    /// One line of the setup options on Carlo's tab (SetupOptions): saved for this car, in Carlo's picture of it from the next
    /// frame, and shared with the other drivers' knowledge of the car when the driver is signed in (SetupCapabilityService).
    /// Returns false when there is no car to save it for.
    /// </summary>
    public bool SetSetupOption(SetupOptionRow row, bool available, string low, string high)
    {
        if (_engineer?.Car is not { } car || string.IsNullOrWhiteSpace(car.Car)) return false;
        SetupOverrides.SetOption(CarloOverridesPath, car.Car, row.Param, row.Axle, available, low, high);
        _setupOptionsEdited = true;
        if (SetupCapabilities is { IsSignedIn: true } service
            && SetupCapabilityCar.From(car.Game, car.Car, car.CarClass) is { } identity)
        {
            var axles = Core.Setup.SetupCapabilities.Axles(row.Param).ToArray();
            foreach (var axle in row.Axle == Axle.Both ? axles : new[] { row.Axle })
                if (axles.Contains(axle))
                    _ = service.SetAsync(identity, row.Param, axle,
                        available ? SetupCapabilityState.Adjustable : SetupCapabilityState.Fixed);
        }
        return true;
    }

    /// <summary>The setup screen taught something about the car in use: rebuild Carlo's picture of it on the next tick.</summary>
    private volatile bool _setupScreenLearned;
    private bool _setupScreenHooked;
    private SetupCapabilityCar? _setupScreenCar;
    private static readonly Lazy<Core.SharedMemory.RaceRoom.RaceRoomNames> SetupScreenRaceRoomNames =
        new(() => Core.SharedMemory.RaceRoom.RaceRoomNames.Load());

    private float EngineerNow => CornerClock?.Invoke() ?? (float)_engineerClock.Elapsed.TotalSeconds;

    private void EnsureEngineer()
    {
        if (_engineer != null) return;
        _carloPhrases = new CarloPhrases(_responseManager) { PlaceName = CornerNameAt };
        _engineer = new RaceEngineer(new CarloOutput(this));
        _engineer.MeasurementUpdated += h => OnCarloMeasurement?.Invoke(this, h);
    }

    /// <summary>Het raceplan van de speler (of uit de kampioenschapskalender).</summary>
    public void SetRacePlan(RacePlan plan)
    {
        EnsureEngineer();
        _engineer!.SetPlan(plan);
    }

    /// <summary>Wat Carlo al weet van eerder dit weekend of eerdere sessies op deze baan.</summary>
    public void SetCarloHistory(EngineerHistory? history)
    {
        EnsureEngineer();
        _engineer!.SetHistory(history);
    }

    /// <summary>Geeft de huidige strategie als tekst, voor de AI-chat met Carlo.</summary>
    public string CarloStrategyContext() => _engineer?.LatestSnapshot?.SummaryEnglish ?? "";

    private static EngineerSession EngineerSessionFor(SessionState s) => s switch
    {
        SessionState.Practice or SessionState.Test => EngineerSession.Practice,
        SessionState.Qualify => EngineerSession.Qualify,
        SessionState.TimeAttack => EngineerSession.TimeTrial,
        SessionState.FormationLap => EngineerSession.Formation,
        SessionState.Race => EngineerSession.Race,
        _ => EngineerSession.Other,
    };

    /// <summary>Vanuit OnSessionStart.</summary>
    private void StartRaceEngineer(TelemetryData t, string gameName)
    {
        EnsureEngineer();
        lock (_carloQueue) _carloQueue.Clear();
        ResetSetupTest();
        ResetJackEvidence();
        var game = gameName ?? "";
        // A plan made by hand belongs to the race it was made for (RacePlan.MadeFor). The app drops it when the track or the
        // game changes; this is the same rule for a host that does not (and before the app's own plan arrives).
        var planHere = _engineer!.Plan.ForRace(RacePlan.RaceKey(game, t.TrackName, t.TrackVariation), out bool planChanged, out bool planDropped);
        if (planChanged)
        {
            if (planDropped) OnAwareness?.Invoke($"Carlo: the race plan was made for another race and is not used here ({_engineer.Plan.Describe()})");
            _engineer.SetPlan(planHere);
        }
        _engineer!.StartSession(game, t.TrackName, t.CarName, t.CarClass, EngineerSessionFor(t.SessionState));
        _engineer.SetCar(CarProfile(game, t));
    }

    /// <summary>
    /// Wat deze auto kan verstellen: uit het setupbestand van het spel als
    /// dat er is (LMU, AC), anders uit de klassentabel.
    /// </summary>
    private CarSetupProfile CarProfile(string game, TelemetryData t)
    {
        CarSetupProfile? fromFile = null;
        try
        {
            if (SetupCatalog.IsLmu(game)) fromFile = SetupFileReader.ReadLmuCurrent(t.CarName, t.CarClass);
            else if (SetupCatalog.IsAc(game)) fromFile = SetupFileReader.ReadAc(t.CarName);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Carlo] setupbestand niet gelezen: {ex.Message}");
        }

        var profile = SetupCatalog.For(game, t.CarName, t.CarClass, fromFile,
                                       telemetryHasAbs: t.AntiLockSetting > 0,
                                       telemetryHasTc: t.TractionControlSetting > 0);
        var key = SetupCapabilityCar.From(game, t.CarName, t.CarClass);
        if (key is { } car)
        {
            SetupCapabilities?.Apply(profile, car, own: false);
            if (fromFile == null)
                Core.Setup.SetupCapabilities.Apply(profile, SetupCapabilitySource.Research, SetupCapabilitySeed.For(car));
        }
        SetupOverrides.Apply(profile, CarloOverridesPath);
        // AMS2 and RaceRoom: what their setup screen showed for this car, over the class table.
        if (fromFile == null && key is { } screenCar && SetupScreenWatcher.Wanted(game)
            && SetupScreens.Memory.Apply(profile, game, screenCar.Car, out var fromScreen, screenCar.CarClass,
                allowLegacy: !SetupCatalog.IsRaceRoom(game) || SetupScreenRaceRoomNames.Value.IsUniqueCarName(screenCar.Car)))
            profile = fromScreen;
        if (key is { } ownCar) SetupCapabilities?.Apply(profile, ownCar, own: true);
        // The ticks on Carlo's tab last: what the driver sees in the garage is the car (SetupOptions).
        SetupOverrides.ApplyOptions(profile, CarloOverridesPath);
        Debug.WriteLine($"[Carlo] {t.CarName} ({t.CarClass}): {profile.Source}, "
                        + $"{profile.Adjustable.Count} instellingen: {string.Join(",", profile.Adjustable.OrderBy(p => p))}");
        return profile;
    }

    /// <summary>Elk meetmoment, ook in het menu en de garage.</summary>
    private void UpdateRaceEngineer(TelemetryData t)
    {
        if (_engineer == null || DriftMode) return;
        if (t.GameState is not (GameState.IngamePlaying or GameState.IngamePaused or GameState.IngameInMenuTimeTicking))
            return;

        var s = FillEngineerSample(t);
        _engineer.Update(s);
        UpdateSetupTest(t);

        // Het spel geeft ABS/TC door: dan heeft de auto het, ook als de tabel twijfelde.
        if (_engineer.Car is { } car)
        {
            if (t.AntiLockSetting > 0) car.Adjustable.Add(SetupParam.Abs);
            if (t.TractionControlSetting > 0) car.Adjustable.Add(SetupParam.TractionControl);
        }

        SaveSetupLimitsIfChanged();
        FlushCarloQueue(stationary: s.Pit is PitPhase.InBox or PitPhase.Garage || !s.InCar);
    }

    /// <summary>
    /// AMS2 and RaceRoom: read the setup screen while it is open (not while driving), and when it taught something about this
    /// car, give Carlo the new picture of it. From every frame of the game (SessionHost), not from Carlo's tick: that one runs
    /// only for frames that count as driving, and the garage is not one, so on 22 November nothing was ever read.
    /// </summary>
    public void WatchSetupScreen(TelemetryData t, string gameName)
    {
        var game = gameName ?? "";
        // A tick or slider changed on Carlo's tab: his picture of the car again, on this frame.
        if (_setupOptionsEdited && _engineer != null && !string.IsNullOrWhiteSpace(t.CarName))
        {
            _setupOptionsEdited = false;
            _engineer.SetCar(CarProfile(game, t));
        }
        if (SetupCapabilities is { } capabilities
            && SetupCapabilityCar.From(game, t.CarName, t.CarClass) is { } car)
        {
            capabilities.Touch(car);
            var revision = capabilities.Revision;
            if (_engineer?.Car is { } current && revision != _setupCapabilitiesRevision
                && SetupCapabilityCar.From(current.Game, current.Car, current.CarClass) is { } active
                && active.Matches(car))
            {
                _setupCapabilitiesRevision = revision;
                _engineer.SetCar(CarProfile(game, t));
            }
        }
        if (!SetupScreenWatcher.Wanted(game)) { _setupScreenCar = null; return; }
        // In the garage the game may not name the car yet; the last car it named is the one being set up.
        var gameKey = SetupCatalog.IsRaceRoom(game) ? "RaceRoom" : "AMS2";
        if (_setupScreenCar?.Game != gameKey) _setupScreenCar = null;
        if (!string.IsNullOrWhiteSpace(t.CarName))
        {
            var next = SetupCapabilityCar.From(game, t.CarName, t.CarClass);
            if (next.HasValue || _setupScreenCar?.Car != t.CarName) _setupScreenCar = next;
        }
        if (_setupScreenCar is not { } screenCar) return;
        var watcher = SetupScreens;
        if (!_setupScreenHooked)
        {
            _setupScreenHooked = true;
            watcher.Learned += (g, car) => _setupScreenLearned = true;
        }
        watcher.Tick(screenCar, driving: t.GameState == GameState.IngamePlaying && t.Speed > 1f);
        if (_setupScreenLearned && _engineer != null && !string.IsNullOrWhiteSpace(t.CarName))
        {
            _setupScreenLearned = false;
            _engineer.SetCar(CarProfile(game, t));
        }
    }

    private EngineerSample FillEngineerSample(TelemetryData t)
    {
        var s = _engineerSample;
        s.Time = EngineerNow;
        s.Session = EngineerSessionFor(t.SessionState);
        s.RaceStarted = t.RaceState == RaceState.Racing;
        s.InCar = t.GameState == GameState.IngamePlaying;
        s.LapsCompleted = t.LapsCompleted;
        s.LapDistance = t.LapDistance;
        s.TrackLength = t.TrackLength;
        s.LastLapTime = t.LastLapTime;
        s.LapInvalid = t.LapInvalidated;
        s.SessionTimeRemaining = t.SessionTimeRemaining;
        s.LapsInEvent = (int)Math.Min(t.LapsInEvent, 999);
        s.FuelLitres = t.FuelLiters;
        s.FuelCapacity = t.FuelCapacity;

        Copy(t.TyreWear, s.TyreWear);
        // Live AC comes in as a fraction already; an older AC recording (replayed) still has the grip left, 100 = new. Dividing
        // that by 100, as here before, made an AC tyre never wear (TyreWearScale).
        for (int i = 0; i < 4; i++) s.TyreWear[i] = TyreWearScale.ToWornFraction(s.TyreWear[i]);

        s.Compound = t.TyreCompound is { Length: >= 3 } c ? (c[2] ?? c[0] ?? "") : "";
        s.Pit = t.PitMode switch
        {
            PitMode.DrivingIntoPits => PitPhase.Entering,
            PitMode.InPit => PitPhase.InBox,
            PitMode.DrivingOutOfPits or PitMode.DrivingOutOfGarage => PitPhase.Exiting,
            PitMode.InGarage => PitPhase.Garage,
            _ => PitPhase.None,
        };
        s.PenaltyPending = t.PitSchedule is PitSchedule.DriveThrough or PitSchedule.StopGo;
        s.Rain = t.RainDensity;
        s.Speed = t.Speed;
        s.Throttle = t.Throttle;
        s.Brake = t.Brake;
        s.Steering = t.Steering;
        s.YawRate = t.AngularVelocity is { Length: >= 2 } av ? av[1] : 0f;
        s.LateralVelocity = t.LocalVelocity is { Length: >= 3 } lv ? lv[0] : 0f;
        s.LongitudinalVelocity = t.LocalVelocity is { Length: >= 3 } lv2 ? lv2[2] : 0f;
        s.LateralAccel = t.LocalAcceleration is { Length: >= 1 } la ? la[0] : 0f;
        s.LongitudinalAccel = t.LocalAcceleration is { Length: >= 3 } lo ? lo[2] : float.NaN;
        s.TyreSlipAngle = t.TyreSlipAngle;
        s.TyreLoad = t.TyreLoad;
        s.TyreCamber = t.TyreCamber;
        Copy(t.TyreRPS, s.TyreRps);
        Copy(t.TyreTemp, s.TyreTemp);
        Copy(t.TyreTempLeft, s.TyreTempLeft);
        Copy(t.TyreTempCenter, s.TyreTempCentre);
        Copy(t.TyreTempRight, s.TyreTempRight);
        Copy(t.BrakeTemp, s.BrakeTemp);
        Copy(t.RideHeight, s.RideHeight);
        s.WaterTemp = t.WaterTemp;
        s.TrackTemp = t.TrackTemp;
        s.Rpm = t.RPM;
        s.MaxRpm = t.MaxRPM;
        s.Gear = t.Gear;
        s.NumGears = t.NumGears;
        s.BrakeBias = t.BrakeBias;
        s.WingFront = t.Wings is { Length: >= 2 } w ? w[0] : 0f;
        s.WingRear = t.Wings is { Length: >= 2 } w2 ? w2[1] : 0f;
        s.Tc = t.TractionControlSetting;
        s.Abs = t.AntiLockSetting;
        s.FullCourseYellow = t.YellowFlagState is YellowFlagState.Pending or YellowFlagState.PitsClosed
            or YellowFlagState.PitLeadLap or YellowFlagState.PitsOpen or YellowFlagState.PitsOpen2;
        s.PitsOpen = t.YellowFlagState is not (YellowFlagState.PitsClosed or YellowFlagState.Pending);
        s.Position = t.Position;

        s.Cars.Clear();
        if (t.Participants != null)
            foreach (var p in t.Participants)
            {
                if (!p.IsActive || string.IsNullOrEmpty(p.Name)) continue;
                s.Cars.Add(new EngineerCar(p.Name, p.RacePosition, p.LapsCompleted, p.CurrentLapDistance,
                                           p.PitMode != PitMode.None, p.Name == t.PlayerName, p.CarClass ?? ""));
            }
        return s;
    }

    private static void Copy(float[]? from, float[] to)
    {
        if (from == null) { Array.Clear(to); return; }
        for (int i = 0; i < to.Length; i++) to[i] = i < from.Length ? from[i] : 0f;
    }

    // ── De rij ──

    /// <summary>
    /// The race engineer is not heard: for a replay that leaves Carlo's strategy to another replay of the same session.
    /// tools/eval plays a session through the corner coach simulator and through carlo-sim; only carlo-sim has the fuel and
    /// the tyres, so this engine's engineer said "no fuel numbers yet" beside carlo-sim's own (12 November 2026: counted
    /// as a line repeated within five minutes). Carlo's warnings from the coaching rules are still said. Never set by the app.
    /// </summary>
    public bool EngineerSilent { get; set; }

    private void EnqueueCarlo(CoachMessage message)
    {
        if (!CarloEnabled || EngineerSilent || message.Phrases.Count == 0) return;
        lock (_carloQueue)
        {
            // Een nieuwere oproep over hetzelfde vervangt de oude ("box in lap 12" → "box, box").
            if (message.Topic.Length > 0 && !message.Topic.StartsWith("setup", StringComparison.Ordinal))
                _carloQueue.RemoveAll(q => q.Msg.Topic == message.Topic);
            _carloQueue.Add((message, EngineerNow));
        }
    }

    private void FlushCarloQueue(bool stationary)
    {
        (CoachMessage Msg, float At) next;
        lock (_carloQueue)
        {
            if (_carloQueue.Count == 0) return;
            float now = EngineerNow;
            _carloQueue.RemoveAll(q => now - q.At > q.Msg.MaxDelay);
            // Asked to keep quiet for a lap (TalkBack): only the stop calls and a critical fuel level (priority 3).
            if (IsQuiet("Carlo")) _carloQueue.RemoveAll(q => q.Msg.Priority < 3);
            if (_carloQueue.Count == 0) return;

            // Jack telt af naar een bocht, of er rijdt iemand naast je (Max): dan praat niemand ertussendoor.
            if (CueWindowHolds || SpotterHolding) return;

            next = _carloQueue.OrderByDescending(q => q.Msg.Priority).ThenBy(q => q.At).First();
            double since = (SpeechNow - _lastCoachMessage).TotalSeconds;
            double gap = next.Msg.Priority >= 3 ? 2.0
                       : next.Msg.Priority == 2 ? 5.0
                       : stationary ? 6.0
                       : MinMessageInterval;
            if (since < gap) return;
            _carloQueue.Remove(next);
        }

        // The car ahead has boxed: Max may have called it already ("Hendriks is pitting"), then not again
        if (next.Msg.Phrases.FirstOrDefault(p => p.Key == "ce_rival_ahead_pitted") is { } pit
            && pit.Args.FirstOrDefault() is DriverName rival && !ClaimTopic(SpeechTopics.PitIn(rival.Value), "Carlo"))
        {
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Carlo: ce_rival_ahead_pitted not said, {rival.Value} already called{Environment.NewLine}");
            return;
        }
        var text = _carloPhrases?.Text(next.Msg) ?? "";
        if (text.Length > 0 && Speak(text, "Carlo", "carlo_" + next.Msg.Phrases[0].Key,
                essential: next.Msg.Priority >= 3))   // the call to box and critical fuel: the slider drops them only at 0%
            CalmStrategyCall(next.Msg, text);   // the why in a calm moment, when the AI lines are on (CoachingEngine.CalmMoments)
    }

    /// <summary>Setupadvies naar het scherm, ook in de oude vorm (tekstlijst op Carlo's pagina).</summary>
    private void PublishCarloAdvice(SetupAdvice advice)
    {
        OnCarloSetupAdvice?.Invoke(this, advice);
        if (_carloPhrases == null || advice.Changes.Count + advice.Checks.Count == 0) return;
        var lines = advice.Changes
            .Select(c => ("ce_change", $"{_carloPhrases.Reason(c)}. {_carloPhrases.Describe(c)}."))
            .Concat(advice.Checks.Select(c => ("ce_ok", "✓ " + _carloPhrases.CheckText(c))))
            .ToList();
        OnPitSetupAdvice?.Invoke(this, lines);
    }

    private sealed class CarloOutput : IEngineerOutput
    {
        private readonly CoachingEngine _engine;
        public CarloOutput(CoachingEngine engine) => _engine = engine;

        public void Say(CoachMessage message) => _engine.EnqueueCarlo(message);
        public void AdviceReady(SetupAdvice advice) => _engine.PublishCarloAdvice(advice);
        public void StrategyReady(StrategySnapshot snapshot) => _engine.OnCarloStrategy?.Invoke(_engine, snapshot);
        public void Log(string text)
        {
            Debug.WriteLine("[Carlo] " + text);
            // Also in sync.log, which a bug report carries: what Carlo knew is the first question when his advice was off.
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Carlo: {text}{Environment.NewLine}");
        }
    }
}
