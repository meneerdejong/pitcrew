using System.Diagnostics;
using System.Globalization;
using System.Text;
using PitCrewSharp.Core;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Session-aware coaching engine that analyzes telemetry and triggers appropriate coach responses.
/// Four personas: Jack (driving coach), Carlo (race engineer), Fred (commentator), Ed (color commentator).
/// Each persona is session-type aware (practice/qualify/race) and phase-aware (early/mid/late).
/// </summary>
public partial class CoachingEngine
{
    private readonly ResponseManager _responseManager;
    private readonly TtsService _ttsService;
    private LanguagePackManager? _languagePackManager;
    private AiChatService? _aiChatService;
    private ScreenshotService? _screenshotService;

    /// <summary>
    /// Set the language pack manager for hybrid audio playback.
    /// When set, static coaching messages will use pre-recorded audio if available.
    /// </summary>
    public void SetLanguagePackManager(LanguagePackManager manager) => _languagePackManager = manager;

    /// <summary>
    /// Set the AI and screenshot services for multimodal coaching.
    /// </summary>
    public void SetAiServices(AiChatService aiChatService, ScreenshotService screenshotService)
    {
        _aiChatService = aiChatService;
        _screenshotService = screenshotService;
    }

    // ═══════════════════════════════════════════════════════════════
    // State tracking — existing
    // ═══════════════════════════════════════════════════════════════
    private float _lastFuelLevel = 1.0f;
    private bool _fuelLowWarned;
    private bool _fuelCriticalWarned;
    private float[] _lastTyreTemps = new float[4];
    private bool _tyresColdWarned;
    private bool _tyresHotWarned;
    private DateTime _lastTyreWarning = DateTime.MinValue;
    private int _consecutiveLockups;
    private DateTime _lastLockupWarning = DateTime.MinValue;
    private int _lastLapsCompleted;
    private bool _damageWarned;
    private DateTime _lastCoachMessage = DateTime.MinValue;
    /// <summary>When Jack or Carlo last said something (not Fred and Ed's commentary, which fills every quiet moment).</summary>
    private DateTime _lastInstructionAt = DateTime.MinValue;
    private string _lastMessageType = "";

    /// <summary>
    /// The clock of the gaps between spoken lines (CanSpeak and Speak). A replay sets it to the time of its rows, so the
    /// gaps are the ones a driver would get (tools/corner-coach-sim --engine); live it is the wall clock.
    /// </summary>
    public Func<DateTime>? SpeechClock { get; set; }
    private DateTime SpeechNow => SpeechClock?.Invoke() ?? DateTime.Now;

    // Lap consistency tracking
    private readonly Queue<float> _recentLapTimes = new();
    private float _bestLapForPraise;
    private int _pbPraisedLap = -1;
    private const int LapHistorySize = 5;

    // Minimum time between ANY messages (seconds)
    private const double MinMessageInterval = 12.0;
    // Minimum time between same type of message
    private const double MinSameTypeInterval = 60.0;  // 1 minute between same trigger type

    // ═══════════════════════════════════════════════════════════════
    // Research-tuned thresholds (based on motorsport telemetry data)
    // ═══════════════════════════════════════════════════════════════

    // Tyre temperature thresholds (Celsius): a slick in general, or the window the game gives for the car (TyreWindow,
    // CoachingEngine.GameWindows.cs)
    private PitCrewSharp.Core.Setup.TyreWindow _tyreWindow = PitCrewSharp.Core.Setup.TyreWindow.Default;

    // Tyre wear thresholds (percentage worn, 0=new 100=gone)
    private const float TyreWearWarning = 55f;           // Approaching cliff
    private const float TyreWearCritical = 65f;          // At degradation cliff
    private const float TyreWearDangerous = 80f;         // Risk of failure
    private const float TyreWearUnevenThreshold = 10f;   // L-R difference (was 15)

    // Fuel thresholds
    private const float FuelLowThreshold = 0.25f;
    private const float FuelCriticalThreshold = 0.10f;

    // Lap consistency thresholds (mean absolute deviation, seconds)
    private const float ConsistencyAlien = 0.10f;
    private const float ConsistencyGood = 0.30f;
    private const float ConsistencyAverage = 0.50f;
    private const float ConsistencyPoor = 1.0f;

    // Oversteer/understeer detection — multi-method
    // Note: max tyre slip angle ~5%. Oversteer warning only above 6° body slip
    // to avoid false positives from normal rotation and neutral steer technique.

    // Coasting gap detection (seconds with neither brake nor throttle)
    private const float CoastingModerate = 0.60f;
    /// <summary>A lap with this many moments of coasting counts towards the habit; two of the last three such laps make Jack say
    /// it. Three in a whole session did (in 45 of the owner's 88 sessions, 21 October); two laps in three with three or more is a
    /// habit in 12 of them.</summary>
    private const int CoastingLapMoments = 3;
    private const int CoastingSevereMoments = 5;

    // ═══════════════════════════════════════════════════════════════
    // NEW: Session awareness state
    // ═══════════════════════════════════════════════════════════════
    private SessionState _sessionType;
    private string _gameName = "";
    private string _trackName = "";
    private string _trackVariation = "";
    private string _carName = "";
    private int _lapsInEvent;
    private float _sessionDuration;
    private DateTime _sessionStartTime;
    private int _lapCount;

    // Oude bochtindeling (CornerDetectionService), alleen nog als terugval voor
    // bochtnamen in Freds commentaar. Jacks bochtcoaching staat in
    // CoachingEngine.CornerCoach.cs.
    private TrackLayout? _trackLayout;

    // NEW: Carlo — tyre wear tracking
    private float[] _tyreWearAtSessionStart = new float[4];
    private float[] _tyreWearLastLap = new float[4];
    private float[] _tyreWearPerLap = new float[4];
    private int _tyreWearSamples;
    private bool _tyreWearWarned;
    private bool _tyreWearUnevenWarned;

    // NEW: Carlo — brake temperature tracking
    private DateTime _lastBrakeTempWarning = DateTime.MinValue;
    private PitCrewSharp.Core.Setup.BrakeWindow _brakeWindow = PitCrewSharp.Core.Setup.BrakeWindow.Steel;
    private bool _brakeTempCriticalWarned;
    // Sustained brake temp: only warn when temps stay high for several seconds
    private float _sustainedBrakeTempFront;   // rolling average front axle
    private float _sustainedBrakeTempRear;     // rolling average rear axle
    private int _brakeAboveCriticalTicks;      // consecutive ticks above critical
    private const int BrakeTempSustainedTicks = 30; // ~3 seconds at 10Hz update rate

    // NEW: Coasting gap tracking (Jack)
    private float _coastingStartTime;
    private bool _isCoasting;
    /// <summary>Moments of coasting in the last laps (not the first lap of the session, not a lap with an off).</summary>
    private readonly Queue<int> _coastingRecentLaps = new();
    private bool _coastingDue, _coastingSevere, _coastingFirstLapDone;
    private bool _coastingWarned;

    // NEW: Tyre degradation cliff tracking (planned feature)
    private bool _tyreCliffWarned;

    // NEW: Carlo — setup & balance tracking
    private float _setupBrakeBias;
    private float[] _setupTyrePressure = new float[4];
    private float _setupWingFront, _setupWingRear;
    private int _setupAntiLock, _setupTractionControl;
    private bool _oversteerWarned, _understeerWarned;
    private DateTime _lastBalanceCheck = DateTime.MinValue;

    // Stint balance tracking (for Carlo's pit-side advice)
    private int _stintOversteerCount;
    private int _stintUndersteerCount;
    private bool _stintOversteerOnExit;  // last detected oversteer was on exit
    private bool _stintUndersteerOnExit; // last detected understeer was on exit

    // ── Positive feedback tracking ──
    // Track when warnings were given so we can compliment improvement
    private int _lastOversteerWarningLap;     // lap when last oversteer warning given
    private int _lastUndersteerWarningLap;    // lap when last understeer warning given
    private int _lastLockupWarningLap;        // lap when last lockup warning given
    private int _lastCoastingWarningLap;      // lap when last coasting warning given
    private int _lastBrakeTempWarningLap;     // lap when last brake temp warning given
    private bool _oversteerImproveAcknowledged;   // already praised for fixing oversteer
    private bool _understeerImproveAcknowledged;  // already praised for fixing understeer
    private bool _lockupImproveAcknowledged;      // already praised for fixing lockups
    private bool _coastingImproveAcknowledged;    // already praised for fixing coasting
    private bool _brakeTempImproveAcknowledged;   // already praised for brake temp control
    // Still seen after the warning: the praise needs laps without it, measured. A warning not repeated because of its cooldown
    // is not a fixed problem: "That is better, you are closing the gap between brake and throttle" came three laps after the
    // coasting warning every time, while the coasting was no longer even looked at (Brands Hatch race replay, 21 October).
    private int _lastOversteerSeenLap, _lastUndersteerSeenLap, _lastLockupSeenLap;
    private int _coastingThisLap, _coastingCleanLaps;
    private bool _coastingMeasuredThisLap, _coastingSkipLap;

    // NEW: Carlo — fuel strategy (smart: context-aware with remaining laps)
    private float _fuelPerLap;
    private float _lastLapFuelLevel;
    private int _fuelLapSampleCount;
    private float _totalFuelUsedPerLap;
    private bool _fuelPitNeededWarned;

    // NEW: Carlo — lockup-triggered tyre warning
    private bool _recentLockupDetected;
    private DateTime _lastLockupDetection = DateTime.MinValue;
    private bool _lockupWithWearWarned;

    // NEW: Carlo — pit-side stint data collection
    private int _stintSampleCount;
    private float[] _stintTyreTempSum = new float[4];
    private float[] _stintTyreTempLeftSum = new float[4];
    private float[] _stintTyreTempCenterSum = new float[4];
    private float[] _stintTyreTempRightSum = new float[4];
    private float[] _stintBrakeTempSum = new float[4];
    private float[] _stintRideHeightMin = { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
    private float[] _stintTyreWearAtStart = new float[4];
    private bool _stintWearStartCaptured;
    private bool _pitSetupAdviceGiven;

    /// <summary>Of de balansanalyse onderweg al een keer gegeven is.</summary>
    private bool _stintSetupAdviceGiven;

    /// <summary>Na hoeveel ronden Carlo onderweg iets over de balans zegt.</summary>
    private const int STINT_ADVICE_LAP = 3;

    // Pitstop van de speler: Carlo's analyse bij binnenkomst, schone lei bij vertrek.
    private PitMode _lastPitMode;
    private bool _inPitStop;

    // NEW: Weather tracking
    private float _rainDensity;
    private bool _rainStartWarned;
    private bool _rainStopWarned;

    // NEW: Collision tracking
    private float _lastCollisionMagnitude;
    private DateTime _lastCollisionTime = DateTime.MinValue;

    private readonly Random _random = Replay.ReplayMode.NewRandom();

    public bool TtsEnabled { get; set; } = true;

    /// <summary>The player's chosen display name, for Fred and Ed (empty: the game's driver name).</summary>
    public string PlayerSpokenName
    {
        get => _commentary.PlayerSpokenName;
        set => _commentary.PlayerSpokenName = value ?? "";
    }

    // Per-persona toggles (Coaches tab). Jack and Carlo off with Fred on is commentary mode (BroadcastMode).
    public bool JackEnabled { get => _jackEnabled; set { _jackEnabled = value; UpdateBroadcastMode(); } }
    public bool CarloEnabled { get => _carloEnabled; set { _carloEnabled = value; UpdateBroadcastMode(); } }
    public bool FredEnabled { get => _fredEnabled; set { _fredEnabled = value; UpdateBroadcastMode(); } }
    private bool _jackEnabled = true, _carloEnabled = true, _fredEnabled = true;

    /// <summary>
    /// Commentary mode (the owner, 26 October 2026: replays of a race for the PitCrew YouTube channel, and live streams of
    /// online races, "where Jack and Carlo are silent and Fred commentates the whole race"): Fred's race commentary goes on as a
    /// running story (<see cref="RaceCommentary.Continuous"/>), and watching another car live counts as watching a replay.
    /// Since 30 October 2026 there is no switch of its own (the owner: "We don't need a separate toggle"): it is on when Jack
    /// and Carlo are switched off in the Coaches tab and Fred is on. How often Fred speaks are his sliders, as always; Carlo's
    /// spotter has its own switch.
    /// </summary>
    public bool BroadcastMode => _fredEnabled && !_jackEnabled && !_carloEnabled;
    private bool _broadcastWas;

    private void UpdateBroadcastMode()
    {
        bool on = BroadcastMode;
        if (on == _broadcastWas || _commentary == null) return;
        _broadcastWas = on;
        _commentary.Continuous = on;
        if (_replayCoaches?.Commentary is { } replay) replay.Continuous = on;
    }

    // Per-persona, per-session frequency (0-100, default 100 = always speak)
    // Key = "Coach_SessionType" e.g. "Jack_Practice", "Fred_Race"
    private readonly Dictionary<string, int> _sessionFrequency = new();

    /// <summary>
    /// Set frequency for a coach in a specific session type (0 = silent, 100 = always).
    /// </summary>
    public void SetSessionFrequency(string coach, string sessionKey, int freq)
    {
        _sessionFrequency[$"{coach}_{sessionKey}"] = Math.Clamp(freq, 0, 100);
    }

    /// <summary>
    /// Get frequency for a coach in a specific session type (default 100).
    /// </summary>
    public int GetSessionFrequency(string coach, string sessionKey)
    {
        return _sessionFrequency.TryGetValue($"{coach}_{sessionKey}", out var f) ? f : 100;
    }

    /// <summary>
    /// Get the effective frequency for a coach in the current session.
    /// Maps current _sessionType to the matching session key.
    /// </summary>
    private int GetCurrentFrequency(string coach)
    {
        var key = _sessionType switch
        {
            SessionState.Practice or SessionState.Test => "Practice",
            SessionState.Qualify => "Qualify",
            SessionState.Race or SessionState.FormationLap => "Race",   // the formation lap used the practice slider
            SessionState.TimeAttack => "TimeAttack",
            _ => "Practice"
        };
        return GetSessionFrequency(coach, key);
    }

    /// <summary>
    /// The "how often" slider of this coach for this session: at 100% everything he has, at 30% seven of ten things are left
    /// out, at 0% all of them. Not asked for what cannot be missed (a flag, the call to box).
    /// </summary>
    private bool LeftOutBySlider(string coach)
    {
        int freq = GetCurrentFrequency(coach);
        return freq < 100 && _random.Next(100) >= freq;
    }

    public event EventHandler<(string Message, string Persona)>? OnCoachMessage;

    /// <summary>
    /// Fired when Carlo generates pit setup advice. UI can display this in the dashboard.
    /// List of (trigger, message) pairs.
    /// </summary>
    public event EventHandler<List<(string Trigger, string Message)>>? OnPitSetupAdvice;

    public CoachingEngine(ResponseManager responseManager, TtsService ttsService)
    {
        _responseManager = responseManager;
        _ttsService = ttsService;
        // Fred names corners the way Jack does (his map, with real names like "La Source"); the old layout is the fallback.
        _commentary = new RaceCommentary(responseManager, this) { CornerName = d => CornerNameAt(d) ?? GetCornerName(d) };
    }

    /// <summary>
    /// Set the track layout for pre-corner approach warnings.
    /// Called when CornerDetectionService learns or loads a track.
    /// </summary>
    public void SetTrackLayout(TrackLayout layout)
    {
        _trackLayout = layout;
    }

    /// <summary>
    /// Expose fuel per lap for external consumers (RaceDataSummarizer)
    /// </summary>
    public float FuelPerLap => _fuelPerLap;

    /// <summary>
    /// Expose tyre wear per lap for external consumers
    /// </summary>
    public float[] TyreWearPerLap => _tyreWearPerLap;

    /// <summary>
    /// Speak startup message
    /// </summary>
    public void SpeakStartup()
    {
        var message = _responseManager.GetRandomResponse("Jack", "startup");
        if (!string.IsNullOrEmpty(message))
            Speak(message, "Jack", "startup");
    }

    /// <summary>
    /// Jack's welcome at start-up (WelcomeBack): a returning player by name, with a suggestion from last time; the first-time
    /// line ("startup") when nothing was driven yet.
    /// </summary>
    public void SpeakWelcome(WelcomeFacts? facts)
    {
        var parts = new List<string>();
        if (facts is { Sessions: > 0 })
            foreach (var line in WelcomeBack.Lines(facts, DateTime.UtcNow))
            {
                var template = _responseManager.GetRandomResponse("Jack", line.Trigger);
                if (string.IsNullOrEmpty(template)) continue;
                var args = line.Args.Select(a => a is TrackTurn turn ? CornerCoachPhrases.ShortName(turn) : Convert.ToString(a, L.Culture) ?? "").ToArray();
                if (SafeFormat(template, args) is { Length: > 0 } text) parts.Add(text);
            }
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Welcome: {(facts == null ? "first time" : $"{facts.Sessions} sessions, last at {facts.Track}, {string.Join("+", WelcomeBack.Lines(facts, DateTime.UtcNow).Select(l => l.Trigger))}")}{Environment.NewLine}");
        if (parts.Count == 0) { SpeakStartup(); return; }
        Speak(string.Join(" ", parts), "Jack", "startup");
    }

    /// <summary>
    /// Called when a new session starts — now session-aware with full context
    /// </summary>
    private string _lastIntroKey = "";
    private DateTime _lastIntroAt = DateTime.MinValue;

    public void OnSessionStart(TelemetryData t, string gameName)
    {
        // Reset all state
        ResetState();
        _brakeWindow = PitCrewSharp.Core.Setup.BrakeWindow.For(gameName ?? "", t.CarClass ?? "");
        ResetGameWindows();
        ResetFfbClipping();
        ResetBrakeTrainer();
        _awareness.Reset();
        ResetSpotter(t);
        ResetSessionWatches(gameName ?? "", t.CarClass ?? "");
        ResetCarHealth(gameName);
        ResetHeatAndTraffic();
        ResetPractice();
        ResetMemory();
        ResetTalkBack();

        // Store session context
        _sessionType = t.SessionState;
        _gameName = gameName;
        _trackName = t.TrackName;
        _trackVariation = t.TrackVariation ?? "";
        if (_cornerCoach != null)
        {
            _cornerCoach.TrackName = _trackName ?? "";
            _cornerCoach.TrackVariation = _trackVariation;
        }
        _carName = t.CarName;
        _isKart = IsKart(t.CarClass);
        _singleGear = t.NumGears == 1;
        _lapsInEvent = (int)t.LapsInEvent;
        _sessionDuration = t.SessionDuration;
        _sessionStartTime = DateTime.Now;
        _rainDensity = t.RainDensity;
        _lastLapFuelLevel = t.FuelLevel;

        // The same session again within a minute and a half (BeamNG loading a map ends and starts its ride a few times,
        // 8 October: three intros from Jack and Carlo in nine seconds): no new intros. Fred's welcome too: a restarted
        // Assetto Corsa Rally stage had it twice within half a second (11 October).
        string introKey = $"{gameName}|{t.TrackName}|{t.CarName}|{t.SessionState}|{DriftMode}|{DestructionMode}|{RallyMode}";
        bool repeatIntro = introKey == _lastIntroKey && DateTime.UtcNow - _lastIntroAt < TimeSpan.FromSeconds(90);
        _lastIntroKey = introKey;
        _lastIntroAt = DateTime.UtcNow;

        // Jack: bochtcoach begint meteen met meten; kaart en geschiedenis volgen.
        StartCornerCoach(t);
        // What this car holds in this game, for Jack, and where its tyres work, for Carlo (CoachingEngine.CarLimit)
        AdoptCarLimit(t, gameName);
        // The proef of the week, when the driver joined it and this session can run it (CoachingEngine.Experiment)
        StartExperiment(t);

        // Carlo: brandstof, setup en strategie voor deze sessie.
        StartRaceEngineer(t, gameName);

        // Fred opent de uitzending, Ed reageert (RaceCommentary).
        _commentary.StartSession(t, gameName, quietIntro: repeatIntro);

        if (repeatIntro) return;

        // Jack: Session-type specific opening (4.5s — after Ed)
        Task.Delay(4500).ContinueWith(_ =>
        {
            // With a proef running, Jack opens with the proef instead
            if (SayExperimentIntro()) return;
            string jackTrigger = DestructionMode ? "destruction_intro" : DriftMode ? "drift_intro" : RallyMode ? "rally_intro" : _sessionType switch
            {
                SessionState.Practice => "session_intro_practice",
                SessionState.Qualify => "session_intro_qualify",
                // RaceRoom opens a race with a formation lap as its own session state: that is the race, not practice (28 Oct
                // 2026, Imola: "Practice time. Try different lines" on the grid)
                SessionState.Race or SessionState.FormationLap => "session_intro_race",
                SessionState.TimeAttack => "session_intro_timetrial",
                _ => "session_intro_practice"
            };
            var jackMsg = _responseManager.GetRandomResponse("Jack", jackTrigger);
            if (!string.IsNullOrEmpty(jackMsg))
                Speak(jackMsg, "Jack", jackTrigger);
        });

        // Carlo: Engineer intro (7.5s — after Jack). In de race zegt hij in
        // plaats daarvan het raceplan (RaceEngineer, na 9 s).
        if (_engineer != null && _sessionType is SessionState.Race or SessionState.FormationLap) return;
        Task.Delay(7500).ContinueWith(_ =>
        {
            // Op een proef geen "banden, brandstof en balans over een paar ronden".
            string carloTrigger = DestructionMode ? "destruction_intro_engineer" : RallyMode ? "rally_intro_engineer" : "session_intro_engineer";
            var carloMsg = _responseManager.GetRandomResponse("Carlo", carloTrigger);
            if (!string.IsNullOrEmpty(carloMsg))
                Speak(carloMsg, "Carlo", carloTrigger);
        });
    }

    /// <summary>
    /// Called when setup data is captured (first frame with speed > 5)
    /// Carlo analyzes and comments on the setup
    /// </summary>
    public void OnSetupReceived(float brakeBias, float[] tyrePressure, float wingFront, float wingRear, int antiLock, int tractionControl)
    {
        _setupBrakeBias = brakeBias;
        if (tyrePressure?.Length >= 4)
            Array.Copy(tyrePressure, _setupTyrePressure, 4);
        _setupWingFront = wingFront;
        _setupWingRear = wingRear;
        _setupAntiLock = antiLock;
        _setupTractionControl = tractionControl;

        // Carlo comments on the setup - niet in de race, dan gaat het raceplan voor.
        bool race = _sessionType is SessionState.Race or SessionState.FormationLap;
        // A monster truck in the destruction mode has no brake bias or tyre pressures worth talking about
        if (CarloEnabled && !race && !DestructionMode && CanSpeak("setup_analysis"))
        {
            // Only a text whose values the game gave: AMS2 reports -1 for anti-lock and traction control it does not expose, and
            // Carlo said "anti-lock at level -1, traction control at -1" (Laguna Seca, 23 September).
            bool Known(int i) => i switch
            {
                0 => brakeBias > 0,
                1 or 2 => wingFront != 0 || wingRear != 0,
                3 => antiLock >= 0,
                4 => tractionControl >= 0,
                _ => Pressure(tyrePressure, i - 5) > 0,
            };
            string? setupTemplate = null;
            for (int attempt = 0; attempt < 12 && setupTemplate == null; attempt++)
            {
                var candidate = _responseManager.GetRandomResponse("Carlo", "setup_analysis");
                if (string.IsNullOrEmpty(candidate)) break;
                if (System.Text.RegularExpressions.Regex.Matches(candidate, @"\{(\d)").All(m => Known(m.Groups[1].Value[0] - '0')))
                    setupTemplate = candidate;
            }
            if (!string.IsNullOrEmpty(setupTemplate))
            {
                // Alle negen waarden, in de volgorde waarin de teksten ze
                // aanroepen. Er gingen er drie mee terwijl twee van de vier
                // teksten tot {8} tellen, dus de helft van de keren dat Carlo
                // iets over de setup zei viel de UI-draad om met een
                // FormatException - midden onder het rijden.
                // Rounded as a driver reads them: Carlo said "tyre pressures front 150.07428 and 150.0745" and "29.002836".
                var setupMsg = SafeFormat(setupTemplate,
                    Math.Round(brakeBias * 100, 1), Math.Round(wingFront, 1), Math.Round(wingRear, 1),
                    antiLock, tractionControl,
                    SpokenPressure(Pressure(tyrePressure, 0)), SpokenPressure(Pressure(tyrePressure, 1)),
                    SpokenPressure(Pressure(tyrePressure, 2)), SpokenPressure(Pressure(tyrePressure, 3)));

                if (setupMsg != null) Speak(setupMsg, "Carlo", "setup_analysis");
            }
        }
    }

    /// <summary>A tyre pressure as said: kPa (AMS2, LMU) in whole numbers, psi (Assetto Corsa) to a tenth.</summary>
    private static double SpokenPressure(float pressure) => pressure > 60f ? Math.Round(pressure) : Math.Round(pressure, 1);

    /// <summary>Eén bandenspanning, of 0 als het spel er geen doorgaf.</summary>
    private static float Pressure(float[]? pressures, int wheel)
        => pressures != null && pressures.Length > wheel ? pressures[wheel] : 0f;

    /// <summary>
    /// Vult een coachtekst in, of geeft null als de tekst niet past.
    ///
    /// De teksten staan los van de aanroep en kunnen dus meer plaatshouders
    /// hebben dan er waarden meegegeven worden. Dat is een fout in de tekst,
    /// geen reden om het venster om te laten vallen: de coach zwijgt die ene
    /// keer en het staat in het logboek.
    /// </summary>
    private static string? SafeFormat(string template, params object[] values)
    {
        try
        {
            return string.Format(L.Culture, template, values);
        }
        catch (FormatException ex)
        {
            Debug.WriteLine($"[Coaching] tekst past niet op {values.Length} waarden: "
                            + $"{ex.Message} - \"{template}\"");
            return null;
        }
    }

    /// <summary>
    /// Called when a lap is completed — now with corner coaching and fuel tracking
    /// </summary>
    public void OnLapCompleted(float lapTime, float bestLapTime, int lapNumber, bool isValid)
    {
        // Ook ongeldige ronden: de racecoach telt ronden (laatste ronden, gaten).
        if (lapTime > 0 && !DriftMode) CornerCoachLapCompleted(lapTime, bestLapTime, isValid, lapNumber);
        ChatLapCompleted(lapTime, lapNumber, isValid);   // for the talk-back questions about laps (CoachingEngine.Chat)
        CalmLapCompleted(lapTime, bestLapTime, lapNumber, isValid);   // Jack's AI line for a calm moment (CoachingEngine.CalmMoments)
        PracticeLapCompleted(lapTime, lapNumber, isValid);
        CoastingLapDone(lapNumber);

        if (!isValid || lapTime <= 0 || DriftMode) return;

        _lapCount = lapNumber;
        // The lap that took the flag: Jack's word is the one about the race, not about the spread of the laps
        if (_sessionType == SessionState.Race && _raceCountdown.LapsToGo(lapNumber) is (0, _)) return;

        // Track lap times for consistency. A lap with an off or a big moment says nothing about how consistent you are:
        // after 250 metres on the grass at the Bus Stop Jack said "Too much variation. Over a second between your laps" (Spa,
        // 1 October). LapsCompleted was lapNumber - 1 while that lap was driven.
        bool spoiled = _offTrackLaps.Contains(lapNumber - 1);
        if (!spoiled) _recentLapTimes.Enqueue(lapTime);
        while (_recentLapTimes.Count > LapHistorySize)
            _recentLapTimes.Dequeue();

        // Personal best?
        bool isPB = lapTime <= bestLapTime || bestLapTime <= 0;

        // Fred noemt een verbetering buiten de race; in de race meldt hij de
        // snelste ronde van het veld, van wie dan ook (RaceCommentary).
        _commentary.OnPlayerLap(lapTime, isPB);

        // Jack's compliment for a new personal best outside the race. The fifth lap of the second real drive was 2.8 seconds
        // faster than the one before and nobody said a word: Fred only speaks when there is a timesheet to compare with (a practice
        // without AI cars has none) and the corner coach explains the gain once the track map exists.
        bool technique = _sessionType is SessionState.Practice or SessionState.Test or SessionState.Qualify or SessionState.TimeAttack;
        float bestBefore = _bestLapForPraise;
        _bestLapForPraise = bestBefore <= 0 ? lapTime : MathF.Min(bestBefore, lapTime);
        // A lap that beats every earlier session here has Jack's memory line instead (CornerCoach.CheckMemoryBest)
        if (technique && bestBefore > 0 && lapTime < bestBefore - 0.15f && _cornerCoach?.LastLapBeatMemory == true)
            _pbPraisedLap = lapNumber;
        else if (technique && bestBefore > 0 && lapTime < bestBefore - 0.15f)
        {
            _pbPraisedLap = lapNumber;
            SpeakWhenClear("Jack", "personal_best");
        }

        // Not in a race: there Jack's own race lines cover it ("best lap of your race", RaceTactics), and a verdict on the
        // spread of the laps is a lesson (SessionPolicy).
        if (!isPB && _recentLapTimes.Count >= 3 && lapNumber % 3 == 0 && lapNumber != _pbPraisedLap) // Every 3 laps instead of 5
        {
            // Analyze consistency — research-tuned thresholds. A lap with a mistake (2%+ off the best of the window) is not a
            // consistency question, the mistake lines cover it: in the replay of the Donington practice (8 October) one 92.5
            // among 90.05 and 90.06 made Jack say "too much variation" right after two laps 0.006 s apart.
            var all = _recentLapTimes.ToArray();
            var times = all.Where(t => t <= all.Min() * 1.02f).ToArray();
            // Fewer than three comparable laps (a standing start among them, a mistake): nothing to say about consistency yet.
            if (times.Length < 3) goto AfterConsistency;
            var avgTime = times.Average();
            var variance = times.Select(t => Math.Abs(t - avgTime)).Average();

            string trigger;
            string coach = "Jack";

            // A step forward (the last two laps clearly faster than everything before) is not "too much variation".
            // Every clean lap faster than the one before is progress, not scatter (91.1, 90.1, 89.6 in the same replay).
            if (ImprovedRecently() || times.Length >= 3 && times.Zip(times.Skip(1)).All(p => p.Second < p.First - 0.1f))
            {
                // "Best lap of your race so far" was just said for this lap (RaceTactics): "nice progress, each lap a bit
                // quicker" in the same breath says it twice (replays, 21 October)
                if (_raceTactics?.BestLapJustSaid == true) goto AfterConsistency;
                if (PracticeNow - _trendPraisedAt < TrendPraiseSeconds) goto AfterConsistency;
                trigger = "lap_time_improving";
            }
            else if (variance < ConsistencyAlien)
                trigger = "lap_consistency_alien";
            else if (variance < ConsistencyGood)
                trigger = "lap_consistency_good";
            else if (variance < ConsistencyAverage)
                trigger = "lap_consistency_ok";
            else if (variance < ConsistencyPoor)
                trigger = "lap_consistency_poor";
            else
                trigger = "lap_consistency_very_poor";

            // Praise for consistency waits for three laps in a row without an off: the laps with one are left out of the times,
            // and "Sub-tenth consistency ... absolute perfection" came between two offs at McLeans (Donington race replay,
            // 21 October).
            bool praise = trigger is "lap_consistency_alien" or "lap_consistency_good" or "lap_consistency_ok";
            if (praise && Enumerable.Range(1, 3).Any(back => _offTrackLaps.Contains(lapNumber - back))) goto AfterConsistency;

            // "Calm down" right after a tip to push a corner contradicts it; the tip is the more useful of the two
            bool calming = trigger is "lap_consistency_poor" or "lap_consistency_very_poor";
            if (calming && PracticeNow - _raceTipAt < TipThenCalmSeconds) goto AfterConsistency;
            var message = _responseManager.GetRandomResponse(coach, trigger);
            if (!string.IsNullOrEmpty(message) && CanSpeak(trigger) && Speak(message, coach, trigger))
            {
                if (calming) _calmAskedAt = PracticeNow;
                if (trigger == "lap_time_improving") _trendPraisedAt = PracticeNow;
            }
        }
        AfterConsistency:

        // Fuel tracking per lap (Carlo)
        if (_lastLapFuelLevel > 0 && _lastLapFuelLevel > _lastFuelLevel)
        {
            // We started a new stint (refueled), reset
            _fuelLapSampleCount = 0;
            _totalFuelUsedPerLap = 0;
        }

        // Carlo's rol hangt van de sessie af. Buiten de race - training,
        // kwalificatie - gaat het om de afstelling: balans, banden-spanning,
        // remverdeling. Dat advies geeft de RaceEngineer alleen als je er iets
        // mee kunt: in de box, of twee ronden voor de tank leeg is. In de race
        // wil je juist weten hoe je banden en je brandstof erbij liggen.
        if (CarloEnabled && _sessionType != SessionState.Race && _engineer == null)
        {
            if (!_stintSetupAdviceGiven && lapNumber >= STINT_ADVICE_LAP
                && _stintSampleCount >= 200)
            {
                GenerateStintSetupAdvice();
            }
        }
        else if (CarloEnabled && _sessionType == SessionState.Race && _latestTelemetry is { } lt)
        {
            GiveRaceStatus(lt, lapNumber);
        }

        // ── Positive feedback: check if earlier issues have been resolved ──
        CheckPositiveFeedback(lapNumber, lapTime, bestLapTime);

        _lastLapsCompleted = lapNumber;
    }

    /// <summary>
    /// Checks if the driver has improved after earlier warnings.
    /// Called once per lap completion. If a warning was given N laps ago
    /// and the issue hasn't recurred, praise the improvement.
    /// </summary>
    private void CheckPositiveFeedback(int lapNumber, float lapTime, float bestLapTime)
    {
        const int improveLapGap = 3; // laps without issue = improvement acknowledged

        // ── Jack: Oversteer improved ──
        if (_lastOversteerWarningLap > 0 && !_oversteerImproveAcknowledged &&
            lapNumber - Math.Max(_lastOversteerWarningLap, _lastOversteerSeenLap) >= improveLapGap)
        {
            var msg = _responseManager.GetRandomResponse("Jack", "oversteer_improved");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("oversteer_improved"))
            {
                Speak(msg, "Jack", "oversteer_improved");
                _oversteerImproveAcknowledged = true;
            }
            return; // One positive feedback per lap to avoid flooding
        }

        // ── Jack: Understeer improved ──
        if (_lastUndersteerWarningLap > 0 && !_understeerImproveAcknowledged &&
            lapNumber - Math.Max(_lastUndersteerWarningLap, _lastUndersteerSeenLap) >= improveLapGap)
        {
            var msg = _responseManager.GetRandomResponse("Jack", "understeer_improved");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("understeer_improved"))
            {
                Speak(msg, "Jack", "understeer_improved");
                _understeerImproveAcknowledged = true;
            }
            return;
        }

        // ── Jack: Lockup improved ──
        if (_lastLockupWarningLap > 0 && !_lockupImproveAcknowledged &&
            lapNumber - Math.Max(_lastLockupWarningLap, _lastLockupSeenLap) >= improveLapGap)
        {
            var msg = _responseManager.GetRandomResponse("Jack", "lockup_improved");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("lockup_improved"))
            {
                Speak(msg, "Jack", "lockup_improved");
                _lockupImproveAcknowledged = true;
            }
            return;
        }

        // ── Jack: Coasting improved ──
        if (_coastingWarned && !_coastingImproveAcknowledged && _coastingCleanLaps >= improveLapGap)
        {
            var msg = _responseManager.GetRandomResponse("Jack", "coasting_improved");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("coasting_improved"))
            {
                Speak(msg, "Jack", "coasting_improved");
                _coastingImproveAcknowledged = true;
            }
            return;
        }

        // ── Carlo: Brake temps improved ──
        if (_lastBrakeTempWarningLap > 0 && !_brakeTempImproveAcknowledged &&
            lapNumber - _lastBrakeTempWarningLap >= improveLapGap && !_brakeTempCriticalWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "brake_temp_improved");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("brake_temp_improved"))
            {
                Speak(msg, "Carlo", "brake_temp_improved");
                _brakeTempImproveAcknowledged = true;
            }
            return;
        }

        // ── Jack: Lap times trending down (improving) ──
        bool technique = _sessionType is SessionState.Practice or SessionState.Test or SessionState.Qualify or SessionState.TimeAttack;
        if (_recentLapTimes.Count >= 3 && technique && lapNumber != _pbPraisedLap
            && _raceTactics?.BestLapJustSaid != true)
        {
            var times = _recentLapTimes.ToArray();
            // Check if last 3 laps show a downward trend
            bool improving = times.Length >= 3 &&
                             times[^1] < times[^2] && times[^2] < times[^3] &&
                             times[^1] < bestLapTime * 1.02f; // within 2% of best

            if (improving && PracticeNow - _trendPraisedAt >= TrendPraiseSeconds)
            {
                var msg = _responseManager.GetRandomResponse("Jack", "lap_time_improving");
                if (!string.IsNullOrEmpty(msg) && CanSpeak("lap_time_improving") && Speak(msg, "Jack", "lap_time_improving"))
                    _trendPraisedAt = PracticeNow;
            }
        }
    }

    /// <summary>
    /// Main analysis method - call every telemetry update.
    /// Now includes session-awareness and new detections.
    /// </summary>
    private int _analysisTick;

    /// <summary>De laatste telemetrie, zodat OnLapCompleted (die geen t krijgt) er ook bij kan.</summary>
    private TelemetryData? _latestTelemetry;

    /// <summary>Carlo's brandstofstrategie: liter/ronde, ronden en tijd tot leeg.</summary>
    private readonly FuelModel _fuelModel = new();

    public void AnalyzeTelemetry(TelemetryData t)
    {
        NoteTalkBackTick(t);

        // Carlo ook in het menu en de garage: daar zet je de setup.
        if (CarloEnabled) UpdateRaceEngineer(t);
        // The gear ratios as driven and where the driver shifts, for the HUD's shift light and Carlo (CoachingEngine.ShiftPoints)
        UpdateShiftPoints(t);

        // Fred en Ed kijken altijd mee, ook op de opstelronde (en Ed antwoordt op de intro).
        if (!DriftMode) _commentary.Observe(t);
        UpdateRaceEnd(t);   // the laps to go and the flag, with Jack's word at the finish (CoachingEngine.RaceEnd)
        CheckRaceFinished(t);

        // De opstelronde telt niet als "racing", maar Jack heeft daar wel iets te zeggen.
        if (t.SessionState == SessionState.FormationLap && t.GameState == GameState.IngamePlaying && !DriftMode)
            UpdateCornerCoach(t);

        // In drift-modus is dwars staan de bedoeling: de rij-waarschuwingen hieronder
        // (overstuur, blokkeren, uitrollen) zouden elke drift als fout aanwijzen.
        if (!t.IsRacing || DriftMode)
        {
            if (t.SessionState != SessionState.FormationLap) _cornerCoach?.Pause();
            HideBrakeTrainer();
            return;
        }

        // Jack als bochtcoach: elk meetmoment, los van de voorrangsketen hieronder
        // (het aftellen moet op de tel komen, niet pas als niemand anders praat).
        UpdateCornerCoach(t);
        UpdateBrakeTrainer(t);   // the brake meter on the HUD, from Jack's measures (CoachingEngine.BrakeTrainer)
        if (!_raceCountdown.Over) CalmTick(t);   // Jack's AI line, only in a calm moment (CoachingEngine.CalmMoments)

        // Vlaggen, wedstrijdleiding en je eigen uitstapjes: meteen, los van de voorrangsketen (RaceAwareness).
        UpdateAwareness(t);
        // After the flag nobody coaches the cool-down lap: flags and the player's own incidents are all that is left
        // (and Fred's finish)
        if (_raceCountdown.Over)
        {
            _latestTelemetry = t;
            _commentary.SpeakNext();
            return;
        }
        UpdateCarHealth(t);
        UpdateSessionWatches(t);
        UpdateTrafficPraise(t);
        AdoptGameWindows(t);
        TrackAxleHeat(t);
        UpdateFfbClipping(t);
        UpdatePractice(t);
        UpdateMemory();

        _latestTelemetry = t;
        _analysisTick++;

        // Track fuel per lap
        TrackFuelConsumption(t);
        _fuelModel.Update(t.FuelLiters, t.LapsCompleted, t.LastLapTime, t.PitMode != PitMode.None);

        // Collect stint data for Carlo's pit-side setup analysis (only while on track, not in pits)
        if (t.PitMode == PitMode.None && t.SpeedKph > 30)
            CollectStintData(t);

        // Pitstop: Carlo's analyse en een schone lei, los van wie er praat.
        TrackPitStop(t);

        // Priority order: Damage > Collision > FuelSituation(smart) > BrakeTemp(danger/critical) >
        //   Commentary (Fred & Ed) > Tyres(critical+cold first laps) > OversteerUndersteer(brake bias) >
        //   Lockup(Jack) > LockupTyreWarning(Carlo) > Weather > Coasting
        //
        // Carlo's driving contact is limited to: fuel strategy, brake bias, lockup tyre warning,
        // critical brake temps, damage, and weather. His main role is pit-side setup advice.

        if (CheckDamage(t)) return;
        if (CheckCollision(t)) return;
        if (RallyMode)
        {
            // Op een proef: dwars is de bedoeling, er zijn geen ronden en geen veld.
            CheckBrakeTemps(t);
            return;
        }
        if (CheckFuelSituation(t)) return;
        if (CheckBrakeTemps(t)) return;
        if (_commentary.SpeakNext()) return;
        if (CheckTyres(t)) return;
        if (_sessionType == SessionState.Race && CheckTyreWear(t)) return;
        if (CheckOversteerUndersteer(t)) return;
        if (CheckLockup(t)) return;
        if (CheckLockupTyreWarning(t)) return;
        if (CheckWeatherChange(t)) return;
        if (CheckCoasting(t)) return;

        // Session phase-aware: qualify hot lap detection
        if (_sessionType == SessionState.Qualify && t.CurrentLap >= 2 &&
            t.LapDistance > 0.1f * t.TrackLength && t.LapDistance < 0.3f * t.TrackLength)
        {
            // Beginning of a potential hot lap
            if (CanSpeak("qualify_hot_lap") && _lapCount >= 2)
            {
                var msg = _responseManager.GetRandomResponse("Jack", "qualify_hot_lap");
                if (!string.IsNullOrEmpty(msg))
                    Speak(msg, "Jack", "qualify_hot_lap");
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Corner-specific coaching (Jack)
    // ═══════════════════════════════════════════════════════════════

    // Jacks bochtcoaching: zie CoachingEngine.CornerCoach.cs.

    // ═══════════════════════════════════════════════════════════════
    // NEW: Stint data collection for Carlo's pit-side setup advice
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Collect telemetry data during the stint for Carlo's pit-side analysis.
    /// Called every tick while driving on track (PitMode.None, speed > 30 kph).
    /// </summary>
    private void CollectStintData(TelemetryData t)
    {
        // Capture starting tyre wear for the stint
        if (!_stintWearStartCaptured && t.TyreWear != null && t.TyreWear.Length >= 4)
        {
            Array.Copy(t.TyreWear, _stintTyreWearAtStart, 4);
            _stintWearStartCaptured = true;
        }

        _stintSampleCount++;

        // Accumulate tyre temps (overall + across-tread profile)
        for (int i = 0; i < 4; i++)
        {
            if (t.TyreTemp != null && t.TyreTemp.Length >= 4)
                _stintTyreTempSum[i] += t.TyreTemp[i];
            if (t.TyreTempLeft != null && t.TyreTempLeft.Length >= 4)
                _stintTyreTempLeftSum[i] += t.TyreTempLeft[i];
            if (t.TyreTempCenter != null && t.TyreTempCenter.Length >= 4)
                _stintTyreTempCenterSum[i] += t.TyreTempCenter[i];
            if (t.TyreTempRight != null && t.TyreTempRight.Length >= 4)
                _stintTyreTempRightSum[i] += t.TyreTempRight[i];
        }

        // Accumulate brake temps
        if (t.BrakeTemp != null && t.BrakeTemp.Length >= 4)
        {
            for (int i = 0; i < 4; i++)
                _stintBrakeTempSum[i] += t.BrakeTemp[i];
        }

        // Track minimum ride heights
        if (t.RideHeight != null && t.RideHeight.Length >= 4)
        {
            for (int i = 0; i < 4; i++)
            {
                if (t.RideHeight[i] > 0 && t.RideHeight[i] < _stintRideHeightMin[i])
                    _stintRideHeightMin[i] = t.RideHeight[i];
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Oversteer/Understeer detection (Carlo)
    // ═══════════════════════════════════════════════════════════════

    private readonly PitCrewSharp.Core.Coaching.BalanceDetector _balance = new();
    private DateTime _lastBalanceSample = DateTime.MinValue;

    /// <summary>Per spot (kind, phase, corner) the laps it happened in, and when Jack last spoke about it.</summary>
    private readonly Dictionary<string, List<int>> _balanceLaps = new();
    private readonly Dictionary<string, int> _balanceSaidLap = new();

    /// <summary>
    /// Over- and understeer (see <see cref="BalanceDetector"/>): a slide caught with countersteer, or a car that will not turn,
    /// and neutral steer left alone. Jack only says something when it happens in the same corner on two of the last three laps
    /// - once is a moment, twice is a pattern - and he names the corner. Before, a general tip came from one moment, without
    /// a corner, and most of them were neutral steer (Spa, 1 October).
    /// </summary>
    private bool CheckOversteerUndersteer(TelemetryData t)
    {
        var now = DateTime.Now;
        float dt = _lastBalanceSample == DateTime.MinValue ? 0f : (float)(now - _lastBalanceSample).TotalSeconds;
        _lastBalanceSample = now;
        if (t.AngularVelocity is not { Length: >= 2 } || t.LocalVelocity is not { Length: >= 3 }) return false;

        var e = _balance.Update(dt, t.Speed, t.Steering, t.AngularVelocity[1], t.LocalVelocity[0], t.LocalVelocity[2],
            t.Throttle, t.Brake, t.LapDistance);
        if (e is not { } ev) return false;

        bool over = ev.Kind == PitCrewSharp.Core.Coaching.BalanceKind.Oversteer;
        bool exit = ev.Phase == PitCrewSharp.Core.Coaching.BalancePhase.Exit;
        // For Carlo's stint analysis (setup advice without the race engineer).
        if (over) { _stintOversteerCount++; _stintOversteerOnExit = exit; }
        else { _stintUndersteerCount++; _stintUndersteerOnExit = exit; }

        string? corner = CornerNameAt(t.LapDistance);
        string spot = corner ?? $"@{(int)(t.LapDistance / 150f)}";
        string key = $"{ev.Kind}|{ev.Phase}|{spot}";
        int lap = t.LapsCompleted;
        if (!_balanceLaps.TryGetValue(key, out var laps)) _balanceLaps[key] = laps = new List<int>();
        if (!laps.Contains(lap)) laps.Add(lap);
        laps.RemoveAll(l => lap - l > 2);
        System.Diagnostics.Debug.WriteLine($"[Balance] {ev.Kind} {ev.Phase} at {spot} ({ev.SlipDeg:F1}°), laps {string.Join(",", laps)}");
        // Still there after Jack's warning (a pattern again, or at the spot he named): not yet "the oversteer is gone"
        if (laps.Count >= 2 || _balanceSaidLap.ContainsKey(key))
        {
            if (over) _lastOversteerSeenLap = _lapCount;
            else _lastUndersteerSeenLap = _lapCount;
        }
        if (laps.Count < 2) return false;
        if (_balanceSaidLap.TryGetValue(key, out var said) && lap - said < 5) return false;
        if (CornerCoachTeaching) return false;

        string category = over
            ? (exit ? "oversteer_exit_jack" : "oversteer_entry_jack")
            : (exit ? "understeer_exit_jack" : "understeer_entry_jack");
        var tip = _responseManager.GetRandomResponse("Jack", category);
        if (string.IsNullOrEmpty(tip) || !CanSpeak(category)) return false;
        var where = corner != null ? SafeFormat(_responseManager.GetRandomResponse("Jack", "balance_where") ?? "", corner) : null;
        var message = string.IsNullOrEmpty(where) ? tip : $"{where} {tip}";
        if (!Speak(message, "Jack", category)) return false;

        _balanceSaidLap[key] = lap;
        _lastBalanceCheck = now;
        if (over)
        {
            TriggerGeminiLiveAsync("oversteer_detected", t.LapDistance);
            _lastOversteerWarningLap = _lapCount;
            _oversteerImproveAcknowledged = false;
        }
        else
        {
            TriggerGeminiLiveAsync("understeer_detected", t.LapDistance);
            _lastUndersteerWarningLap = _lapCount;
            _understeerImproveAcknowledged = false;
        }
        return true;
    }

    // ═══════════════════════════════════════════════════════════════
    // Pitstop van de speler (Fred meldt hem in RaceCommentary)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Wat er bij een pitstop van de speler moet gebeuren, los van of Fred er
    /// iets over zegt: Carlo's analyse als de auto in de box staat, en na
    /// vertrek een schone lei (verse banden, nieuwe stint).
    ///
    /// Vertrek is terug op de baan na een stop. Eerder werd gekeken naar "net
    /// nog in de box, nu op de baan", maar daartussen zit altijd het uitrijden
    /// van de pits - dan gebeurde het nooit.
    /// </summary>
    private void TrackPitStop(TelemetryData t)
    {
        if (t.PitMode == PitMode.InPit && !_inPitStop)
        {
            _inPitStop = true;
            // Met de RaceEngineer doet Carlo dat zelf.
            if (_engineer == null)
                Task.Delay(10000).ContinueWith(_ => GeneratePitSetupAdvice());
        }
        else if (t.PitMode == PitMode.None && _inPitStop)
        {
            _inPitStop = false;

            _carHealth.Repaired(t);

            // Reset tyre warnings after pit (fresh tyres)
            _tyresColdWarned = false;
            _tyresHotWarned = false;
            _oversteerWarned = false;
            _understeerWarned = false;

            // Reset stint data for the new stint
            ResetStintData();
        }
        _lastPitMode = t.PitMode;
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Carlo pit-side setup advice (generated on pit entry)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Generate pit-side setup advice based on stint telemetry data.
    /// Called via Task.Delay after Fred announces pit entry.
    /// Analyzes: tyre pressure (center vs edge temps), aero balance (front vs rear temps),
    /// ride height (bottoming), and brake bias (front vs rear brake temps).
    /// </summary>
    /// <summary>Wanneer Carlo in de race weer iets over banden of brandstof zegt.</summary>
    private const int RACE_STATUS_LAP_INTERVAL = 3;
    private int _lastRaceStatusLap = -99;
    private bool _raceStatusTyresNext;   // banden en brandstof om beurten

    /// <summary>
    /// Carlo's engineerpraat tijdens de race: hoe liggen de banden erbij, en
    /// reikt de brandstof.
    ///
    /// Dit is geen waarschuwing maar een stand van zaken - precies wat een
    /// engineer over de boordradio doet. De gevaarpaden (kritieke slijtage,
    /// brandstoftekort) blijven apart en gaan voor; dit vult de stiltes ertussen
    /// met bruikbare informatie in plaats van niets.
    ///
    /// Banden en brandstof om de beurt, zodat het niet twee berichten achter
    /// elkaar zijn, en met een paar ronden ertussen zodat het geen geratel wordt.
    /// </summary>
    private void GiveRaceStatus(TelemetryData t, int lapNumber)
    {
        if (lapNumber - _lastRaceStatusLap < RACE_STATUS_LAP_INTERVAL) return;
        if (lapNumber < 2) return;   // eerste ronde zegt nog niets

        _raceStatusTyresNext = !_raceStatusTyresNext;
        // De brandstof doet de RaceEngineer (met het plan en de stops erbij);
        // dan blijft hier alleen de bandenstand over.
        if (_raceStatusTyresNext || _engineer != null)
        {
            if (ReportTyreStatus(t)) _lastRaceStatusLap = lapNumber;
        }
        else
        {
            if (ReportFuelStatus(t)) _lastRaceStatusLap = lapNumber;
        }
    }

    /// <summary>De slechtste band en hoe ver hij is; rustig als er marge is,
    /// waarschuwend als hij tegen de klif loopt.</summary>
    private bool ReportTyreStatus(TelemetryData t)
    {
        if (t.TyreWear == null || t.TyreWear.Length < 4) return false;

        string[] namen = { L.Get("speech.tyre_fl"), L.Get("speech.tyre_fr"), L.Get("speech.tyre_rl"), L.Get("speech.tyre_rr") };
        var ergste = 0f;
        var ergsteBand = "";
        for (var i = 0; i < 4; i++)
        {
            var versleten = t.TyreWear[i] * 100f;
            if (versleten > ergste) { ergste = versleten; ergsteBand = namen[i]; }
        }

        // Nog vrijwel niets versleten: niet melden, dat is geen nieuws.
        if (ergste < 8f) return false;

        var trigger = ergste > TyreWearWarning ? "race_tyre_worn" : "race_tyre_status";
        if (!CanSpeak(trigger)) return false;

        var sjabloon = _responseManager.GetRandomResponse("Carlo", trigger);
        if (string.IsNullOrEmpty(sjabloon)) return false;

        var bericht = SafeFormat(sjabloon, ergsteBand, ergste);
        if (bericht == null) return false;
        Speak(bericht, "Carlo", trigger);
        return true;
    }

    /// <summary>
    /// De brandstofstrategie: hoeveel de auto per ronde gebruikt, hoe lang de
    /// tank nog meegaat, en of dat tot het einde reikt.
    ///
    /// Carlo is de strateeg, dus dit is zijn kernwerk. Alles uit de FuelModel,
    /// die in liters rekent - liter in de tank gedeeld door liter per ronde -
    /// zodat het niet meer kan ontsporen zoals de oude tankfractie ("2200
    /// ronden op 16 liter").
    /// </summary>
    private bool ReportFuelStatus(TelemetryData t)
    {
        if (!_fuelModel.HasEstimate) return false;

        var literNu = t.FuelLiters;
        var literPerRonde = _fuelModel.LitresPerLap;
        var reiktLaps = _fuelModel.LapsTillEmpty(literNu);
        if (reiktLaps < 0 || reiktLaps > 60f) return false;   // geen echte race

        var teGaan = GetSessionRemainingLaps(t);

        // Reikt het ruim, dan een geruststellend woord met de kerncijfers:
        // verbruik per ronde en hoeveel ronden de tank nog meegaat. Wordt het
        // krap, dan een waarschuwing.
        var krap = teGaan >= 0 && (reiktLaps - teGaan) < 1.5f;
        var trigger = krap ? "race_fuel_tight" : "race_fuel_strategy";
        if (!CanSpeak(trigger)) return false;

        var sjabloon = _responseManager.GetRandomResponse("Carlo", trigger);
        if (string.IsNullOrEmpty(sjabloon)) return false;

        string? bericht;
        if (krap)
        {
            bericht = SafeFormat(sjabloon);
        }
        else
        {
            // liter/ronde, ronden tot leeg, en tijd tot leeg als we die weten.
            var sec = _fuelModel.SecondsTillEmpty(literNu);
            var tijd = sec > 0
                ? L.Get("speech.time_left", (int)(sec / 60), (int)(sec % 60))
                : L.Get("speech.plenty_of_time");
            bericht = SafeFormat(sjabloon, literPerRonde, reiktLaps, tijd);
        }

        if (bericht == null) return false;
        Speak(bericht, "Carlo", trigger);
        return true;
    }

    private void GeneratePitSetupAdvice() => GenerateSetupAdvice(inPits: true);

    /// <summary>
    /// Dezelfde balansanalyse, maar onderweg in plaats van bij een pitstop.
    ///
    /// Alles wat Carlo over de afstelling te zeggen had hing achter een
    /// pitstop. Wie sprintraces van tien ronden rijdt komt daar nooit, dus is
    /// dit advies in de praktijk nooit één keer uitgesproken - en dat is precies
    /// het deel waar hij nuttig van wordt. Remverdeling kun je bovendien in de
    /// auto zelf verzetten, dus onderweg is het niet eens te laat.
    /// </summary>
    private void GenerateStintSetupAdvice() => GenerateSetupAdvice(inPits: false);

    private void GenerateSetupAdvice(bool inPits)
    {
        if (!CarloEnabled) return;
        if (inPits ? _pitSetupAdviceGiven : _stintSetupAdviceGiven) return;
        if (_stintSampleCount < 200) return; // Need at least ~10 seconds of driving data

        if (inPits) _pitSetupAdviceGiven = true;
        else _stintSetupAdviceGiven = true;

        var recommendations = new List<(string trigger, string message)>();

        // Calculate averages from stint
        float[] avgTyreTemp = new float[4];
        float[] avgTyreTempLeft = new float[4];
        float[] avgTyreTempCenter = new float[4];
        float[] avgTyreTempRight = new float[4];
        float[] avgBrakeTemp = new float[4];

        for (int i = 0; i < 4; i++)
        {
            avgTyreTemp[i] = _stintTyreTempSum[i] / _stintSampleCount;
            avgTyreTempLeft[i] = _stintTyreTempLeftSum[i] / _stintSampleCount;
            avgTyreTempCenter[i] = _stintTyreTempCenterSum[i] / _stintSampleCount;
            avgTyreTempRight[i] = _stintTyreTempRightSum[i] / _stintSampleCount;
            avgBrakeTemp[i] = _stintBrakeTempSum[i] / _stintSampleCount;
        }

        // ── 1. Tyre Pressure Analysis (center vs edge temps) ──
        // Overinflated = center hotter than edges, underinflated = edges hotter than center
        AnalyseAxlePressure(L.Get("speech.axle_front"), avgTyreTempLeft, avgTyreTempCenter, avgTyreTempRight, 0, 1, recommendations);
        AnalyseAxlePressure(L.Get("speech.axle_rear"), avgTyreTempLeft, avgTyreTempCenter, avgTyreTempRight, 2, 3, recommendations);

        // ── 2. Aero Balance Analysis (front vs rear tyre temps) ──
        float frontTempAvg = (avgTyreTemp[0] + avgTyreTemp[1]) / 2;
        float rearTempAvg = (avgTyreTemp[2] + avgTyreTemp[3]) / 2;
        float balanceDelta = rearTempAvg - frontTempAvg;

        // Combine temp data with whether oversteer/understeer was detected during stint
        if (balanceDelta > 8 || _oversteerWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_more_rear_wing");
            if (!string.IsNullOrEmpty(msg))
                recommendations.Add(("pit_setup_more_rear_wing", string.Format(L.Culture, msg, _setupWingFront, _setupWingRear)));
        }
        else if (balanceDelta < -8 || _understeerWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_more_front_wing");
            if (!string.IsNullOrEmpty(msg))
                recommendations.Add(("pit_setup_more_front_wing", string.Format(L.Culture, msg, _setupWingFront, _setupWingRear)));
        }

        // ── 3. Ride Height Analysis (bottoming detection) ──
        bool anyBottoming = false;
        for (int i = 0; i < 4; i++)
        {
            if (_stintRideHeightMin[i] < float.MaxValue && _stintRideHeightMin[i] < 0.015f) // <15mm
            {
                anyBottoming = true;
                break;
            }
        }

        if (anyBottoming)
        {
            float frontMinRH = Math.Min(
                _stintRideHeightMin[0] < float.MaxValue ? _stintRideHeightMin[0] : 1f,
                _stintRideHeightMin[1] < float.MaxValue ? _stintRideHeightMin[1] : 1f) * 1000f; // to mm
            float rearMinRH = Math.Min(
                _stintRideHeightMin[2] < float.MaxValue ? _stintRideHeightMin[2] : 1f,
                _stintRideHeightMin[3] < float.MaxValue ? _stintRideHeightMin[3] : 1f) * 1000f;
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_ride_height");
            if (!string.IsNullOrEmpty(msg))
                recommendations.Add(("pit_setup_ride_height", string.Format(L.Culture, msg, frontMinRH, rearMinRH)));
        }

        // ── 4. Brake Bias Analysis (front vs rear brake temps) ──
        float avgFrontBrake = (avgBrakeTemp[0] + avgBrakeTemp[1]) / 2;
        float avgRearBrake = (avgBrakeTemp[2] + avgBrakeTemp[3]) / 2;

        if (avgRearBrake > avgFrontBrake + 30 && avgFrontBrake > 0)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_brake_bias_forward");
            if (!string.IsNullOrEmpty(msg))
                recommendations.Add(("pit_setup_brake_bias_forward", string.Format(L.Culture, msg, _setupBrakeBias * 100)));
        }
        else if (avgFrontBrake > avgRearBrake + 30 && avgRearBrake > 0)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_brake_bias_rearward");
            if (!string.IsNullOrEmpty(msg))
                recommendations.Add(("pit_setup_brake_bias_rearward", string.Format(L.Culture, msg, _setupBrakeBias * 100)));
        }

        // ── Deliver advice ──
        if (recommendations.Count == 0)
        {
            // No issues found — positive feedback
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_all_good");
            if (!string.IsNullOrEmpty(msg))
                Speak(msg, "Carlo", "pit_setup_all_good");
            return;
        }

        // Opening message - in de pits gaat het over wijzigingen, onderweg over
        // wat de auto op dit moment doet.
        var openingTrigger = inPits ? "pit_setup_opening" : "stint_setup_opening";
        var openingMsg = _responseManager.GetRandomResponse("Carlo", openingTrigger);
        if (!string.IsNullOrEmpty(openingMsg))
            Speak(openingMsg, "Carlo", openingTrigger);

        // Queue specific recommendations with delays between them (max 3)
        int count = Math.Min(recommendations.Count, 3);
        for (int i = 0; i < count; i++)
        {
            var rec = recommendations[i];
            int delayMs = (i + 1) * 10000; // 10s, 20s, 30s after opening
            Task.Delay(delayMs).ContinueWith(_ =>
            {
                Speak(rec.message, "Carlo", rec.trigger);
            });
        }

        // Fire event for dashboard UI update
        OnPitSetupAdvice?.Invoke(this, recommendations.Take(count).ToList());
    }

    /// <summary>
    /// Analyse tyre pressure for one axle based on center vs edge temperature profile.
    /// Center hotter than edges = overinflated. Edges hotter than center = underinflated.
    /// </summary>
    private void AnalyseAxlePressure(string axleName, float[] avgLeft, float[] avgCenter, float[] avgRight,
        int idx1, int idx2, List<(string trigger, string message)> recommendations)
    {
        // Need valid center and edge data
        float centerAvg = (avgCenter[idx1] + avgCenter[idx2]) / 2;
        float edgeAvg = ((avgLeft[idx1] + avgRight[idx1]) / 2 + (avgLeft[idx2] + avgRight[idx2]) / 2) / 2;

        if (centerAvg < 10 || edgeAvg < 10) return; // No valid data

        float pressureDelta = centerAvg - edgeAvg;

        if (pressureDelta > 5)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_pressure_high");
            if (!string.IsNullOrEmpty(msg))
                recommendations.Add(("pit_setup_pressure_high", string.Format(L.Culture, msg, axleName, pressureDelta)));
        }
        else if (pressureDelta < -5)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "pit_setup_pressure_low");
            if (!string.IsNullOrEmpty(msg))
                recommendations.Add(("pit_setup_pressure_low", string.Format(L.Culture, msg, axleName, Math.Abs(pressureDelta))));
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Collision detection (Fred) — split into major/minor
    // ═══════════════════════════════════════════════════════════════

    private bool CheckCollision(TelemetryData t)
    {
        if (t.LastCollisionMagnitude <= 0) return false;
        if (t.LastCollisionMagnitude == _lastCollisionMagnitude) return false;
        if ((DateTime.Now - _lastCollisionTime).TotalSeconds < 10) return false;

        _lastCollisionMagnitude = t.LastCollisionMagnitude;
        _lastCollisionTime = DateTime.Now;

        // LastCollisionIndex == -1 means wall/barrier, >= 0 means opponent car
        bool isWallContact = t.LastCollisionIndex < 0;
        bool isMajor = t.LastCollisionMagnitude > 50;
        bool isMinor = t.LastCollisionMagnitude > 5;
        if (!isMinor) return false;

        // Fred meldt het (met wie, en waar), Carlo kijkt na een flinke klap naar de schade.
        bool spoke = _commentary.PlayerContact(t, isWallContact, isMajor);
        if (isMajor) SpeakDamageCheck(DamageTotal(t));
        return spoke;
    }

    /// <summary>
    /// Carlo asks how the car feels, 3 s after a big hit, but only when the game shows damage that was not there before it.
    /// Le Mans Ultimate gives the strength of every touch, and anything over 50 counts as big: on 23 October 2026 he said
    /// "Running a damage check, tell me if the car feels different" twice with no dent anywhere ("Carlo, the car does not feel
    /// different", a voice note).
    /// </summary>
    private void SpeakDamageCheck(float damageBefore)
    {
        if (!CarloEnabled) return;
        Task.Delay(3000).ContinueWith(_ =>
        {
            if (_latestTelemetry is not { } now || DamageTotal(now) <= damageBefore + 0.01f) return;
            var msg = _responseManager.GetRandomResponse("Carlo", "collision_damage_check");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("collision_damage_check"))
                Speak(msg, "Carlo", "collision_damage_check");
        });
    }

    /// <summary>All the damage the game reports, added up (body, engine, the four brakes and corners of the suspension).</summary>
    private static float DamageTotal(TelemetryData t) =>
        Math.Max(0, t.AeroDamage) + Math.Max(0, t.EngineDamage) + (t.BrakeDamage?.Sum(d => Math.Max(0, d)) ?? 0)
        + (t.SuspensionDamage?.Sum(d => Math.Max(0, d)) ?? 0);

    // ═══════════════════════════════════════════════════════════════
    // NEW: Fuel strategy (Carlo)
    // ═══════════════════════════════════════════════════════════════

    private void TrackFuelConsumption(TelemetryData t)
    {
        // Track fuel used per lap
        if (t.LapsCompleted > _lastLapsCompleted && _lastLapFuelLevel > 0)
        {
            float fuelUsedThisLap = _lastLapFuelLevel - t.FuelLevel;
            if (fuelUsedThisLap > 0 && fuelUsedThisLap < 0.5f) // Sanity check
            {
                _totalFuelUsedPerLap += fuelUsedThisLap;
                _fuelLapSampleCount++;
                _fuelPerLap = _totalFuelUsedPerLap / _fuelLapSampleCount;
            }
            _lastLapFuelLevel = t.FuelLevel;
        }
    }

    private bool CheckFuelStrategy(TelemetryData t)
    {
        // Legacy method — no longer called from priority chain.
        // Fuel logic is now handled by CheckFuelSituation().
        return false;
    }

    /// <summary>
    /// Smart fuel situation check (replaces CheckFuelCritical + CheckFuelLow + CheckFuelPitWindow + CheckFuelStrategy).
    /// Only warns when fuel is insufficient to finish the session.
    /// Calculates exact liters needed and optimal pit window.
    /// </summary>
    private bool CheckFuelSituation(TelemetryData t)
    {
        if (!CarloEnabled) return false;

        // De RaceEngineer roept de stops om, met liters en banden erbij.
        if (_engineer != null) return false;

        // Need at least 2 laps of consumption data before making predictions
        if (_fuelPerLap <= 0 || _fuelLapSampleCount < 2) return false;

        float fuelRemainingLaps = t.FuelLevel / _fuelPerLap;
        float sessionRemainingLaps = GetSessionRemainingLaps(t);

        // Can't determine session length → don't speculate
        if (sessionRemainingLaps < 0) return false;

        // ── SUFFICIENT: fuel lasts until the end → silence (no interruption) ──
        if (fuelRemainingLaps >= sessionRemainingLaps) return false;

        // ── CRITICAL: less than 2 laps of fuel AND session has more to go ──
        if (fuelRemainingLaps < 2 && sessionRemainingLaps > 1 && !_fuelCriticalWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "fuel_critical_smart");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("fuel_critical_smart"))
            {
                Speak(string.Format(L.Culture, msg, fuelRemainingLaps), "Carlo", "fuel_critical_smart");
                _fuelCriticalWarned = true;
                return true;
            }
        }

        // ── PIT NEEDED: fuel won't last to the end, but not critical yet ──
        if (!_fuelPitNeededWarned && fuelRemainingLaps > 2)
        {
            float deficitLaps = sessionRemainingLaps - fuelRemainingLaps;
            float fuelPerLapLiters = _fuelPerLap * t.FuelCapacity;
            float litersNeeded = (deficitLaps + 2) * fuelPerLapLiters; // +2 lap safety margin
            float pitInLaps = Math.Max(1, fuelRemainingLaps - 3); // Pit 3 laps before running out

            var msg = _responseManager.GetRandomResponse("Carlo", "fuel_pit_needed");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("fuel_pit_needed"))
            {
                Speak(string.Format(L.Culture, msg,
                    Math.Ceiling(litersNeeded),  // {0} liters needed
                    pitInLaps,                    // {1} pit in X laps
                    fuelRemainingLaps,            // {2} fuel laps remaining
                    sessionRemainingLaps          // {3} session laps remaining
                ), "Carlo", "fuel_pit_needed");
                _fuelPitNeededWarned = true;
                return true;
            }
        }

        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Weather change detection (Carlo + Fred)
    // ═══════════════════════════════════════════════════════════════

    private bool CheckWeatherChange(TelemetryData t)
    {
        // In de race roept de RaceEngineer de regen om, met de stop erbij
        // ("box next lap for wets and a splash of fuel").
        if (_engineer != null && _sessionType is SessionState.Race or SessionState.FormationLap)
        {
            _rainDensity = t.RainDensity;
            return false;
        }

        // Rain starting
        if (t.RainDensity > 0.1f && _rainDensity < 0.05f && !_rainStartWarned)
        {
            _rainStartWarned = true;
            _rainStopWarned = false;

            // Carlo warns about strategy
            if (CanSpeak("weather_rain_start"))
            {
                var msg = _responseManager.GetRandomResponse("Carlo", "weather_rain_start");
                if (!string.IsNullOrEmpty(msg))
                {
                    Speak(msg, "Carlo", "weather_rain_start");
                    _rainDensity = t.RainDensity;
                    return true;
                }
            }
        }

        // Rain stopping
        if (t.RainDensity < 0.05f && _rainDensity > 0.1f && !_rainStopWarned)
        {
            _rainStopWarned = true;
            _rainStartWarned = false;

            if (CanSpeak("weather_rain_stop"))
            {
                var msg = _responseManager.GetRandomResponse("Carlo", "weather_rain_stop");
                if (!string.IsNullOrEmpty(msg))
                {
                    Speak(msg, "Carlo", "weather_rain_stop");
                    _rainDensity = t.RainDensity;
                    return true;
                }
            }
        }

        _rainDensity = t.RainDensity;
        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Brake temperature monitoring (Carlo)
    // ═══════════════════════════════════════════════════════════════

    private bool CheckBrakeTemps(TelemetryData t)
    {
        if (!CarloEnabled) return false;
        if (t.BrakeTemp == null || t.BrakeTemp.Length < 4) return false;

        // Per-axle monitoring: front and rear brakes analysed separately
        float frontAvg = (t.BrakeTemp[0] + t.BrakeTemp[1]) / 2;
        float rearAvg = (t.BrakeTemp[2] + t.BrakeTemp[3]) / 2;
        float hottest = Math.Max(frontAvg, rearAvg);

        // ── Sustained temperature tracking ──
        // Use exponential moving average to smooth out brief spikes.
        // Only warn when temperature stays high for multiple seconds.
        const float alpha = 0.1f; // smoothing factor (lower = more smoothing)
        _sustainedBrakeTempFront = _sustainedBrakeTempFront < 1f
            ? frontAvg  // initialize on first call
            : _sustainedBrakeTempFront * (1f - alpha) + frontAvg * alpha;
        _sustainedBrakeTempRear = _sustainedBrakeTempRear < 1f
            ? rearAvg
            : _sustainedBrakeTempRear * (1f - alpha) + rearAvg * alpha;

        float sustainedHottest = Math.Max(_sustainedBrakeTempFront, _sustainedBrakeTempRear);

        // Count how long we've been above the car's limit (carbon or steel: BrakeWindow)
        var window = _brakeWindow;
        if (sustainedHottest > window.Hot)
            _brakeAboveCriticalTicks++;
        else
            _brakeAboveCriticalTicks = 0;

        // Only proceed with warnings after sustained high temps AND cooldown
        if ((DateTime.Now - _lastBrakeTempWarning).TotalSeconds < 60) return false;

        // Danger zone: sustained average > 800°C for multiple seconds — warping/failure risk
        if (sustainedHottest > window.Danger && _brakeAboveCriticalTicks > BrakeTempSustainedTicks &&
            _brakeTempCriticalWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "brake_temp_danger");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("brake_temp_danger"))
            {
                Speak(string.Format(L.Culture, msg, (int)sustainedHottest), "Carlo", "brake_temp_danger");
                _lastBrakeTempWarning = DateTime.Now;
                return true;
            }
        }
        // Critical: sustained average > 700°C for multiple seconds — severe fade
        else if (sustainedHottest > window.Hot && _brakeAboveCriticalTicks > BrakeTempSustainedTicks &&
                 !_brakeTempCriticalWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "brake_temp_critical");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("brake_temp_critical"))
            {
                // What to change, not only how to drive: open the ducts (at the next stop in practice and qualifying, for
                // the next session in a race, where AMS2 does not change them in a stop). Only for a car that has them, and
                // in the same line: a follow-up waits for Carlo's 12 s between lines and came too late.
                string warning = string.Format(L.Culture, msg, (int)sustainedHottest);
                if (_engineer?.Car?.Has(PitCrewSharp.Core.Setup.SetupParam.BrakeDucts) == true
                    && _responseManager.GetRandomResponse("Carlo", _sessionType == SessionState.Race
                           ? "brake_ducts_next_session" : "brake_ducts_next_stop") is { Length: > 0 } ducts)
                    warning += " " + ducts;
                Speak(warning, "Carlo", "brake_temp_critical");
                _lastBrakeTempWarning = DateTime.Now;
                _brakeTempCriticalWarned = true;
                _lastBrakeTempWarningLap = _lapCount;
                _brakeTempImproveAcknowledged = false;
                return true;
            }
        }

        // Brake bias analysis: sustained front-rear differential. Not on a rally stage: the handbrake and
        // left-foot braking heat the rears, and a rally car runs more rear bias than a circuit car.
        if (!RallyMode && _sustainedBrakeTempRear > _sustainedBrakeTempFront + 50 && CanSpeak("brake_bias_rear"))
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "brake_bias_rear");
            if (!string.IsNullOrEmpty(msg))
            {
                Speak(msg, "Carlo", "brake_bias_rear");
                _lastBrakeTempWarning = DateTime.Now;
                return true;
            }
        }

        // Reset critical warning when sustained temps drop below optimal
        if (sustainedHottest < window.Recovered)
            _brakeTempCriticalWarned = false;

        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Tyre wear monitoring (Carlo)
    // ═══════════════════════════════════════════════════════════════

    private bool CheckTyreWear(TelemetryData t)
    {
        if (!CarloEnabled) return false;
        if (t.TyreWear == null || t.TyreWear.Length < 4) return false;

        // Track tyre wear at start
        if (_tyreWearSamples == 0)
        {
            Array.Copy(t.TyreWear, _tyreWearAtSessionStart, 4);
            Array.Copy(t.TyreWear, _tyreWearLastLap, 4);
        }

        // Update wear per lap on lap completion (handled via tracking)
        if (t.LapsCompleted > _lastLapsCompleted && _tyreWearSamples > 0)
        {
            for (int i = 0; i < 4; i++)
            {
                float wearThisLap = t.TyreWear[i] - _tyreWearLastLap[i];
                if (wearThisLap > 0)
                    _tyreWearPerLap[i] = (_tyreWearPerLap[i] * _tyreWearSamples + wearThisLap) / (_tyreWearSamples + 1);
            }
            _tyreWearSamples++;
            Array.Copy(t.TyreWear, _tyreWearLastLap, 4);
        }

        // Progressive wear warnings with degradation cliff awareness
        string[] tyreNames = { L.Get("speech.tyre_fl"), L.Get("speech.tyre_fr"), L.Get("speech.tyre_rl"), L.Get("speech.tyre_rr") };
        float maxWearPct = 0;
        string worstTyre = "";
        for (int i = 0; i < 4; i++)
        {
            float wearPct = t.TyreWear[i] * 100f;
            if (wearPct > maxWearPct) { maxWearPct = wearPct; worstTyre = tyreNames[i]; }
        }

        // Tiered warnings: cliff approaching → at cliff → dangerous
        if (maxWearPct > TyreWearDangerous && !_tyreWearWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "tyre_wear_dangerous");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("tyre_wear_dangerous"))
            {
                Speak(string.Format(L.Culture, msg, worstTyre, maxWearPct), "Carlo", "tyre_wear_dangerous");
                _tyreWearWarned = true;
                return true;
            }
        }
        else if (maxWearPct > TyreWearCritical && !_tyreCliffWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "tyre_wear_cliff");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("tyre_wear_cliff"))
            {
                Speak(string.Format(L.Culture, msg, worstTyre, maxWearPct), "Carlo", "tyre_wear_cliff");
                _tyreCliffWarned = true;
                return true;
            }
        }
        else if (maxWearPct > TyreWearWarning && !_tyreCliffWarned)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "tyre_wear_warning");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("tyre_wear_warning"))
            {
                Speak(string.Format(L.Culture, msg, worstTyre, maxWearPct), "Carlo", "tyre_wear_warning");
                return true;
            }
        }

        // Check for uneven wear (left vs right difference)
        if (!_tyreWearUnevenWarned && _tyreWearSamples >= 3)
        {
            float frontLeftWear = t.TyreWear[0] * 100f;
            float frontRightWear = t.TyreWear[1] * 100f;
            float rearLeftWear = t.TyreWear[2] * 100f;
            float rearRightWear = t.TyreWear[3] * 100f;

            float frontDelta = Math.Abs(frontLeftWear - frontRightWear);
            float rearDelta = Math.Abs(rearLeftWear - rearRightWear);
            float maxDelta = Math.Max(frontDelta, rearDelta);

            if (maxDelta > TyreWearUnevenThreshold)
            {
                var msg = _responseManager.GetRandomResponse("Carlo", "tyre_wear_uneven");
                if (!string.IsNullOrEmpty(msg) && CanSpeak("tyre_wear_uneven"))
                {
                    Speak(string.Format(L.Culture, msg, maxDelta), "Carlo", "tyre_wear_uneven");
                    _tyreWearUnevenWarned = true;
                    return true;
                }
            }
        }

        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Fuel pit window calculation (Carlo)
    // ═══════════════════════════════════════════════════════════════

    private bool CheckFuelPitWindow(TelemetryData t)
    {
        if (!CarloEnabled) return false;
        if (_fuelPerLap <= 0 || _fuelLapSampleCount < 3) return false;

        float fuelRemainingLaps = t.FuelLevel / _fuelPerLap;

        // Calculate session remaining laps
        float sessionRemainingLaps;
        if (_lapsInEvent > 0 && t.CurrentLap > 0)
        {
            // Lap-based session
            sessionRemainingLaps = _lapsInEvent - t.CurrentLap;
        }
        else if (t.SessionTimeRemaining > 0 && _recentLapTimes.Count > 0)
        {
            // Time-based session: estimate from average lap time
            float avgLapTime = _recentLapTimes.Average();
            sessionRemainingLaps = avgLapTime > 0 ? t.SessionTimeRemaining / avgLapTime : 0;
        }
        else
        {
            return false;
        }

        if (sessionRemainingLaps <= 0) return false;

        // Fuel is insufficient to finish the session
        if (fuelRemainingLaps < sessionRemainingLaps && fuelRemainingLaps > 1 && fuelRemainingLaps < sessionRemainingLaps - 1)
        {
            float pitInLaps = Math.Max(0, fuelRemainingLaps - 2); // Pit 2 laps before running out

            if (CanSpeak("fuel_pit_window"))
            {
                var msg = _responseManager.GetRandomResponse("Carlo", "fuel_pit_window");
                if (!string.IsNullOrEmpty(msg))
                {
                    Speak(string.Format(L.Culture, msg, fuelRemainingLaps, sessionRemainingLaps, pitInLaps), "Carlo", "fuel_pit_window");
                    return true;
                }
            }
        }

        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // NEW: Coasting gap detection (Jack)
    // ═══════════════════════════════════════════════════════════════

    private bool CheckCoasting(TelemetryData t)
    {
        if (!JackEnabled) return false;
        // Jack works corner by corner: no tip that names no corner (and in a chicane, rolling from one part into the next is the line).
        if (CornerCoachTeaching) return false;
        if (t.SpeedKph < 30) return false; // Ignore at low speed
        _coastingMeasuredThisLap = true;

        bool currentlyCoasting = t.Brake < 0.05f && t.Throttle < 0.05f && Math.Abs(t.Steering) > 0.10f;

        if (currentlyCoasting && !_isCoasting)
        {
            _isCoasting = true;
            _coastingStartTime = t.CurrentLapTime;
        }
        else if (!currentlyCoasting && _isCoasting)
        {
            float coastDuration = t.CurrentLapTime - _coastingStartTime;
            _isCoasting = false;

            if (coastDuration > CoastingModerate)
                _coastingThisLap++;
        }
        // Said once a session, when it is a habit (CoastingLapDone); after that only measured, for "the coasting is gone"
        if (_coastingWarned || !_coastingDue) return false;

        {
            string trigger = _coastingSevere ? "coasting_severe" : "coasting_detected";
            var msg = _responseManager.GetRandomResponse("Jack", trigger);
            if (!string.IsNullOrEmpty(msg) && CanSpeak(trigger))
            {
                Speak(msg, "Jack", trigger);
                _coastingWarned = true;
                _coastingDue = false;
                _lastCoastingWarningLap = _lapCount;
                _coastingImproveAcknowledged = false;
                _coastingCleanLaps = 0;
                _coastingSkipLap = true;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A lap done. Before the warning: is coasting a habit (two of the last three laps with <see cref="CoastingLapMoments"/>
    /// or more)? After it: was this a lap with at most one moment of coasting? The first lap of a session (the out lap, the
    /// start in traffic) and a lap with an off (the car rolling back to the track) do not count.
    /// </summary>
    private void CoastingLapDone(int lapNumber)
    {
        bool counted = _coastingMeasuredThisLap && _coastingFirstLapDone && !_offTrackLaps.Contains(lapNumber - 1);
        _coastingFirstLapDone = true;
        if (counted && _coastingWarned)
        {
            if (_coastingSkipLap) _coastingSkipLap = false;     // the lap of the warning itself
            else if (_coastingThisLap <= 1) _coastingCleanLaps++;
            else _coastingCleanLaps = 0;
        }
        else if (counted)
        {
            _coastingRecentLaps.Enqueue(_coastingThisLap);
            while (_coastingRecentLaps.Count > 3) _coastingRecentLaps.Dequeue();
            var heavy = _coastingRecentLaps.Where(n => n >= CoastingLapMoments).ToList();
            if (heavy.Count >= 2)
            {
                _coastingDue = true;
                _coastingSevere = heavy.All(n => n >= CoastingSevereMoments);
            }
        }
        _coastingThisLap = 0;
        _coastingMeasuredThisLap = false;
    }

    // ═══════════════════════════════════════════════════════════════
    // Existing checks (kept with minor improvements)
    // ═══════════════════════════════════════════════════════════════

    private bool CheckFuelCritical(TelemetryData t)
    {
        if (t.FuelLevel < FuelCriticalThreshold && !_fuelCriticalWarned)
        {
            var message = _responseManager.GetRandomResponse("Carlo", "fuel_critical");
            if (!string.IsNullOrEmpty(message) && CanSpeak("fuel_critical"))
            {
                Speak(message, "Carlo", "fuel_critical");
                _fuelCriticalWarned = true;
                return true;
            }
        }
        return false;
    }

    private bool CheckFuelLow(TelemetryData t)
    {
        if (t.FuelLevel < FuelLowThreshold && !_fuelLowWarned && !_fuelCriticalWarned)
        {
            var message = _responseManager.GetRandomResponse("Carlo", "fuel_low");
            if (!string.IsNullOrEmpty(message) && CanSpeak("fuel_low"))
            {
                Speak(message, "Carlo", "fuel_low");
                _fuelLowWarned = true;
                return true;
            }
        }

        _lastFuelLevel = t.FuelLevel;
        return false;
    }

    private bool CheckTyres(TelemetryData t)
    {
        if (!CarloEnabled) return false;
        if ((DateTime.Now - _lastTyreWarning).TotalSeconds < 60) return false;

        float maxTemp = t.TyreTemp.Max();
        // Het spel geeft geen bandentemperaturen (DiRT Rally 2.0): alles 0 is niet "koud".
        if (maxTemp <= 0) return false;

        // Critical overheating on any single tyre (blistering risk) — always warn
        if (maxTemp > _tyreWindow.Overheating && !_tyresHotWarned)
        {
            var message = _responseManager.GetRandomResponse("Carlo", "tyres_critical");
            if (!string.IsNullOrEmpty(message) && CanSpeak("tyres_critical"))
            {
                Speak(string.Format(L.Culture, message, maxTemp), "Carlo", "tyres_critical");
                _lastTyreWarning = DateTime.Now;
                _tyresHotWarned = true;
                return true;
            }
        }

        // Cold tyres — only in the first 3 laps (after that, driver knows)
        float avgTemp = t.TyreTemp.Average();
        if (_lapCount <= 3 && avgTemp < _tyreWindow.Cold && !_tyresColdWarned)
        {
            var message = _responseManager.GetRandomResponse("Carlo", "tyres_cold");
            if (!string.IsNullOrEmpty(message) && CanSpeak("tyres_cold"))
            {
                Speak(message, "Carlo", "tyres_cold");
                _lastTyreWarning = DateTime.Now;
                _tyresColdWarned = true;
                return true;
            }
        }

        // Reset hot warning when temps drop below optimal
        if (maxTemp < _tyreWindow.Recovered)
            _tyresHotWarned = false;

        // One axle hotter than the other and hot: the oversteer or understeer comes from there (Laguna Seca, 2 October)
        if (CheckAxleHeat()) return true;

        // NOTE: tyres_hot, tyres_optimal, tyre_temp_asymmetry removed from driving-time checks.
        // Carlo only interrupts for critical situations. Hot/optimal are informational but not actionable at speed.

        // Asymmetry data is tracked but not reported during driving.
        // This data feeds pit-side setup analysis instead.

        Array.Copy(t.TyreTemp, _lastTyreTemps, 4);
        return false;
    }

    /// <summary>
    /// De bocht op een plek in de ronde, voor Freds commentaar ("... bij Turn 5").
    ///
    /// Uit dezelfde bochtkaart als Jack gebruikt, zodat beide coaches dezelfde
    /// nummering aanhouden. De oude indeling (bochten genummerd op de volgorde
    /// waarin je remde, zonder eindpunten) gaf hier vrijwel altijd de bocht bij
    /// de start/finish; die gebruiken we niet meer. Geen kaart: geen bochtnaam.
    /// </summary>
    private string GetCornerName(float lapDistance)
    {
        var map = _cornerCoach?.Map;
        if (map == null || map.Turns.Count == 0) return "";

        foreach (var turn in map.Turns)
        {
            float into = map.Forward(turn.Start - 50f, lapDistance);
            if (into <= map.Forward(turn.Start - 50f, turn.End + 50f))
                return CornerCoachPhrases.ShortName(turn);
        }
        return "";
    }

    private bool CheckLockup(TelemetryData t)
    {
        if (t.Brake > 0.8f && t.ABSActive && t.SpeedKph > 30)
        {
            _consecutiveLockups++;
            if (_consecutiveLockups > 20) _lastLockupSeenLap = _lapCount;

            // Not while Jack works corner by corner (SessionPolicy; the count goes on for the praise later)
            if (_consecutiveLockups > 20 && !CornerCoachTeaching && (DateTime.Now - _lastLockupWarning).TotalSeconds > 30)
            {
                var message = _responseManager.GetRandomResponse("Jack", "wheel_lockup");
                if (!string.IsNullOrEmpty(message) && CanSpeak("wheel_lockup"))
                {
                    Speak(message, "Jack", "wheel_lockup");
                    _lastLockupWarning = DateTime.Now;
                    _consecutiveLockups = 0;
                    _lastLockupWarningLap = _lapCount;
                    _lockupImproveAcknowledged = false;

                    // Flag for Carlo's follow-up tyre condition check
                    _recentLockupDetected = true;
                    _lastLockupDetection = DateTime.Now;

                    return true;
                }
            }
        }
        else
        {
            _consecutiveLockups = 0;
        }
        return false;
    }

    /// <summary>
    /// Carlo follows up on Jack's lockup warning with tyre condition info.
    /// Only fires if tyre wear is already notable (>40%), warning about flat-spotting risk.
    /// Waits 10+ seconds after lockup to let Jack finish speaking first.
    /// </summary>
    private bool CheckLockupTyreWarning(TelemetryData t)
    {
        if (!CarloEnabled || !_recentLockupDetected || _lockupWithWearWarned) return false;

        // Wait at least 10 seconds after Jack's lockup warning (let Jack finish, respect MinMessageInterval)
        if ((DateTime.Now - _lastLockupDetection).TotalSeconds < 10) return false;

        _recentLockupDetected = false; // Consume the flag

        if (t.TyreWear == null || t.TyreWear.Length < 4) return false;

        // Find worst tyre
        string[] tyreNames = { L.Get("speech.tyre_fl"), L.Get("speech.tyre_fr"), L.Get("speech.tyre_rl"), L.Get("speech.tyre_rr") };
        float maxWearPct = 0;
        string worstTyre = "";
        for (int i = 0; i < 4; i++)
        {
            float wearPct = t.TyreWear[i] * 100f;
            if (wearPct > maxWearPct) { maxWearPct = wearPct; worstTyre = tyreNames[i]; }
        }

        // Only warn if wear is already notable — lockups on fresh tyres are less of an issue
        if (maxWearPct > 40f)
        {
            var msg = _responseManager.GetRandomResponse("Carlo", "tyre_lockup_warning");
            if (!string.IsNullOrEmpty(msg) && CanSpeak("tyre_lockup_warning"))
            {
                Speak(string.Format(L.Culture, msg, worstTyre, maxWearPct), "Carlo", "tyre_lockup_warning");
                _lockupWithWearWarned = true;
                return true;
            }
        }

        return false;
    }

    private bool CheckDamage(TelemetryData t)
    {
        if (_damageWarned) return false;
        if (_carHealth.DamagePerPart) return false;   // AMS2: Carlo names the part (CarHealth)

        if (t.AeroDamage > 0.1f || t.EngineDamage > 0.1f)
        {
            var message = _responseManager.GetRandomResponse("Carlo", "damage");
            if (!string.IsNullOrEmpty(message) && CanSpeak("damage"))
            {
                Speak(message, "Carlo", "damage");
                _damageWarned = true;
                return true;
            }
        }
        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // Helper methods
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Calculate remaining laps in the session (lap-based or time-based estimate).
    /// Returns -1 if unknown.
    /// </summary>
    private float GetSessionRemainingLaps(TelemetryData t)
    {
        if (_lapsInEvent > 0 && t.CurrentLap > 0)
        {
            // Lap-based session
            return _lapsInEvent - t.CurrentLap;
        }
        else if (t.SessionTimeRemaining > 0 && _recentLapTimes.Count > 0)
        {
            // Time-based session: estimate from average lap time
            float avgLapTime = _recentLapTimes.Average();
            return avgLapTime > 0 ? t.SessionTimeRemaining / avgLapTime : -1;
        }
        return -1;
    }

    /// <summary>
    /// Reset stint data for a new stint (called on pit exit and session start)
    /// </summary>
    private void ResetStintData()
    {
        _stintSampleCount = 0;
        _stintTyreTempSum = new float[4];
        _stintTyreTempLeftSum = new float[4];
        _stintTyreTempCenterSum = new float[4];
        _stintTyreTempRightSum = new float[4];
        _stintBrakeTempSum = new float[4];
        _stintRideHeightMin = new[] { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
        _stintTyreWearAtStart = new float[4];
        _stintWearStartCaptured = false;
        _pitSetupAdviceGiven = false;
    }

    /// <summary>
    /// Reset all state for a new session
    /// </summary>
    private void ResetState()
    {
        _fuelLowWarned = false;
        _fuelCriticalWarned = false;
        _tyresColdWarned = false;
        _tyresHotWarned = false;
        _damageWarned = false;
        _recentLapTimes.Clear();
        _bestLapForPraise = 0;
        _pbPraisedLap = -1;
        _lastMessageType = "";
        _lapCount = 0;

        _stintSetupAdviceGiven = false;
        _lastRaceStatusLap = -99;
        _raceStatusTyresNext = false;
        _fuelModel.Reset();

        // Carlo — tyre wear resets
        _tyreWearAtSessionStart = new float[4];
        _tyreWearLastLap = new float[4];
        _tyreWearPerLap = new float[4];
        _tyreWearSamples = 0;
        _tyreWearWarned = false;
        _tyreWearUnevenWarned = false;

        // Carlo — brake temp resets
        _lastBrakeTempWarning = DateTime.MinValue;
        _brakeTempCriticalWarned = false;

        // Carlo resets
        _oversteerWarned = false;
        _understeerWarned = false;
        _lastBalanceCheck = DateTime.MinValue;
        _fuelPerLap = 0;
        _lastLapFuelLevel = 0;
        _fuelLapSampleCount = 0;
        _totalFuelUsedPerLap = 0;
        _fuelPitNeededWarned = false;

        // Carlo — lockup tyre resets
        _recentLockupDetected = false;
        _lastLockupDetection = DateTime.MinValue;
        _lockupWithWearWarned = false;

        // Carlo — stint data for pit-side advice
        ResetStintData();

        // Het veld (Fred en Ed beginnen opnieuw in RaceCommentary.StartSession)
        _participantTracker?.Reset();

        // Pitstop
        _lastPitMode = PitMode.None;
        _inPitStop = false;

        // Weather resets
        _rainStartWarned = false;
        _rainStopWarned = false;

        // Collision reset
        _lastCollisionMagnitude = 0;
        _lastCollisionTime = DateTime.MinValue;

        // Coasting resets
        _isCoasting = false;
        _coastingWarned = false;
        _coastingThisLap = _coastingCleanLaps = 0;
        _coastingMeasuredThisLap = _coastingSkipLap = false;
        _coastingRecentLaps.Clear();
        _coastingDue = _coastingSevere = _coastingFirstLapDone = false;

        // The warnings and slides of the last session are not this one's: its lap numbers start again, so a warning on lap 5 of
        // a practice could be praised as fixed on lap 8 of the race after it, and old slides made a "pattern" with the first new one
        _lastOversteerWarningLap = _lastUndersteerWarningLap = _lastLockupWarningLap = _lastCoastingWarningLap = _lastBrakeTempWarningLap = 0;
        _lastOversteerSeenLap = _lastUndersteerSeenLap = _lastLockupSeenLap = 0;
        _balanceLaps.Clear();
        _balanceSaidLap.Clear();

        // Tyre cliff resets
        _tyreCliffWarned = false;

        // Spin detection resets
    }

    // Track recent messages to avoid repetition
    private readonly Queue<(string MessageType, DateTime Time)> _recentMessages = new();
    private const int MaxRecentMessages = 6;
    private const double RecentMessageCooldown = 150.0; // was 90 - dezelfde tip niet binnen 2,5 min

    /// <summary>The last two laps are clearly faster than everything before them.</summary>
    private bool ImprovedRecently()
    {
        var t = _recentLapTimes.ToArray();
        if (t.Length < 4) return false;
        float earlier = t.Take(t.Length - 2).Min();
        return t[^1] < earlier - 0.5f && t[^2] < earlier - 0.5f;
    }

    /// <summary>
    /// Says it as soon as the air is clear, within the wait; otherwise it is dropped. A compliment right after a lap must not
    /// get lost because someone spoke ten seconds ago (the 12-second gap between coaches).
    /// </summary>
    private void SpeakWhenClear(string voice, string trigger, int waitSeconds = 24)
    {
        _ = Task.Run(async () =>
        {
            for (int waited = 0; waited <= waitSeconds; waited += 2)
            {
                if (CanSpeak(trigger))
                {
                    var msg = _responseManager.GetRandomResponse(voice, trigger);
                    if (!string.IsNullOrEmpty(msg)) Speak(msg, voice, trigger);
                    return;
                }
                await Task.Delay(2000);
            }
        });
    }

    /// <summary>
    /// Check if enough time has passed since last message
    /// </summary>
    private bool CanSpeak(string messageType)
    {
        // Jack telt af naar een bocht, of er rijdt iemand naast je (Max): dan praat niemand ertussendoor.
        if (CueWindowHolds || SpotterHolding) return false;

        var now = SpeechNow;
        var timeSinceLast = (now - _lastCoachMessage).TotalSeconds;

        if (timeSinceLast < MinMessageInterval)
            return false;

        if (_lastMessageType == messageType && timeSinceLast < MinSameTypeInterval)
            return false;

        // Check recent messages history — block if same type spoken within 90s
        foreach (var recent in _recentMessages)
        {
            if (recent.MessageType == messageType && (now - recent.Time).TotalSeconds < RecentMessageCooldown)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Speak a message using TTS
    /// </summary>
    private const double GreetingMaxWaitSeconds = 6.0;

    private bool _isKart, _singleGear;

    /// <summary>AMS2's kart classes (KartRental, Kart125cc, KartGX390, KartShifter, SuperKart), not Kartcross (a buggy).</summary>
    public static bool IsKart(string? carClass) =>
        !string.IsNullOrEmpty(carClass)
        && (carClass.StartsWith("Kart", StringComparison.OrdinalIgnoreCase) || carClass.Equals("SuperKart", StringComparison.OrdinalIgnoreCase))
        && !carClass.StartsWith("Kartcross", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lines that make no sense for this car (8 October, a career season in rental karts): a kart has no fuel strategy,
    /// pit stops, wings, brake temperatures or tyre-temperature window to talk about, and a car with one gear (the rental
    /// kart) gets no shift advice. Carlo's race-engineer lines come as "carlo_" + their key.
    /// </summary>
    private bool SilencedForThisCar(string messageType)
    {
        string key = messageType.StartsWith("carlo_", StringComparison.Ordinal) ? messageType[6..] : messageType;
        if (_singleGear && key.Contains("gear", StringComparison.OrdinalIgnoreCase)) return true;
        if (!_isKart) return false;
        foreach (var part in KartSilent)
            if (key.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static readonly string[] KartSilent =
    {
        "fuel", "pit", "stint", "ce_plan", "ce_prerace", "ce_stop", "tyres_cold", "tyres_optimal", "tyres_hot",
        "tyres_critical", "tyres_rear", "tyres_front", "tyre_temp", "tyre_compound", "brake_temp", "brake_bias", "wing",
        "ride_height", "setup", "ce_why_topgear", "ce_do_gearratios", "ce_do_brakepressure", "ce_ok_tyres",
    };

    private static bool IsGreeting(string messageType) =>
        messageType.Contains("intro", StringComparison.OrdinalIgnoreCase) || messageType is "startup";

    /// <param name="essential">A line the driver asked for (the proef of the week): the per-session frequency of the coach
    /// does not drop it at random; at 0% it stays silent as always.</param>
    private bool Speak(string message, string voice, string messageType, bool essential = false)
    {
        if (ReplayWatching || ReplayViewingOverride) return false;
        if (!TtsEnabled) return false;
        message = L.Agree(message);

        // Check if this persona is enabled
        if (voice == "Jack" && !JackEnabled) return false;
        if (voice == "Carlo" && !CarloEnabled) return false;
        if (voice == "Fred" && !FredEnabled) return false;
        if (SilencedForThisCar(messageType)) return false;
        if (IsMuted(messageType)) return false;   // the driver asked not to hear it again (CoachingEngine.Chat)

        // The driver asked for a quiet lap (TalkBack). Carlo's race-engineer lines ("carlo_...") are sorted in his own queue:
        // the stop calls still go.
        if (!messageType.StartsWith("carlo_", StringComparison.Ordinal) && IsQuiet(voice)) return false;

        // Per-session frequency gate (0 = silent in this session, 100 = always)
        var freq = GetCurrentFrequency(voice);
        if (freq <= 0) return false;
        if (freq < 100 && !essential && _random.Next(100) >= freq) return false;

        // Another coach said these very words a moment ago
        if (!_topics.TryClaimText(message, voice, SpotterClock)) return false;

        _lastCoachMessage = SpeechNow;
        if (voice is "Jack" or "Carlo") _lastInstructionAt = SpeechNow;
        _lastMessageType = messageType;
        lock (_lastSpoken) _lastSpoken[voice] = (messageType, SpeechNow);

        // Track in recent messages history
        _recentMessages.Enqueue((messageType, SpeechNow));
        while (_recentMessages.Count > MaxRecentMessages)
            _recentMessages.Dequeue();

        // Visual notification with persona info
        OnCoachMessage?.Invoke(this, (message, voice));

        // Audio - hybrid playback: pre-recorded audio from the language pack for a coach with a Piper voice (it was made
        // with one), else the line spoken now
        if (_ttsService.SpeechAvailable || _languagePackManager != null)
        {
            string? audioPath = null;

            // Check if pre-recorded audio exists for this exact message variant and language
            if (_languagePackManager != null && _ttsService.UsesPackAudio(voice)
                && _responseManager.LastChosenHasAudio && _responseManager.LastChosenIsStatic
                && _responseManager.LastChosenCoach == voice
                && _responseManager.LastChosenTrigger == messageType
                && _responseManager.LastChosenText == message
                && _responseManager.LastChosenLanguage == _languagePackManager.CurrentLanguage)
            {
                audioPath = _languagePackManager.GetAudioPath(voice, messageType, _responseManager.LastChosenVariantIndex);
            }
            _responseManager.ForgetLastChoice();

            if (audioPath != null)
            {
                // Fast path: play pre-recorded audio directly (<50ms latency)
                _ttsService.SpeakPreRecorded(audioPath, voice);
            }
            else if (_ttsService.SpeechAvailable)
            {
                // Speak the (translated) text
                // A greeting is chit-chat: when it cannot be said within a few seconds it goes (8 October: intros queued behind
                // Fred's welcome made the real coaching, cold tyres, 10-13 s late).
                _ttsService.Speak(message, voice, maxWait: IsGreeting(messageType) ? GreetingMaxWaitSeconds : null, trigger: messageType);
            }
        }

        System.Diagnostics.Debug.WriteLine($"[Coach] {voice}: '{message}' (type: {messageType})");
        return true;
    }

    /// <summary>
    /// Capture a screenshot and send it to Gemini Live for multimodal analysis.
    /// </summary>
    private async void TriggerGeminiLiveAsync(string trigger, float lapDistance = -1)
    {
        if (_aiChatService == null || _screenshotService == null) return;

        // Alleen als Gemini ook echt de provider is. Anders geeft de aanroep een
        // foutmelding terug die als coaching werd uitgesproken ("Gemini provider
        // not configured"), en maakt hij bovendien bij elke over-/onderstuur
        // nutteloos een screenshot.
        if (!string.Equals(_aiChatService.Provider, "gemini",
                           StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            // Capture screenshot of the game window (nothing else ever goes to Gemini)
            string? uuid = _screenshotService.CaptureAndSaveGameWindow(ScreenshotService.WindowTitleFor(_gameName));
            if (string.IsNullOrEmpty(uuid)) return;

            byte[]? imageBytes = _screenshotService.LoadScreenshotBytes(uuid);
            if (imageBytes == null) return;

            // Prepare prompt based on trigger
            string lang = _responseManager.CurrentLanguage;
            string prompt = (trigger switch
            {
                "oversteer_detected" => "The driver is experiencing oversteer. Analyze the situation and give a 1-sentence tip.",
                "understeer_detected" => "The driver is experiencing understeer. Analyze the situation and give a 1-sentence tip.",
                "collision_major" => "A major collision occurred. What happened? Give a 1-sentence observation.",
                _ => $"Trigger '{trigger}' occurred. Look at the racing situation and provide a brief insight."
            }) + "\n\n" + AiChatService.LanguageInstruction(lang);

            // Call Gemini, with the track guide's note for this corner: PitCrew's own knowledge of the place (14 Oct 2026)
            string? cornerGuide = lapDistance >= 0 && TurnAt(lapDistance) is { } turn && _cornerCoach?.GuideTurn(turn.Number) is { } guideCorner
                ? PitCrewSharp.Core.Coaching.TrackGuides.CornerContextFor(_trackName, _trackVariation, guideCorner)
                : null;
            string result = await _aiChatService.ChatWithImageAsync("Jack", prompt, imageBytes, cornerGuide);

            // Alleen een echte tip uitspreken. Foutmeldingen van de provider
            // ("... not configured", "Error", "failed") zijn geen coaching.
            var schoon = !string.IsNullOrEmpty(result)
                         && !result.StartsWith("Error", StringComparison.OrdinalIgnoreCase)
                         && !result.Contains("failed", StringComparison.OrdinalIgnoreCase)
                         && !result.Contains("not configured", StringComparison.OrdinalIgnoreCase)
                         && Ai.SpokenLineCheck.InLanguage(result, lang);
            if (schoon)
            {
                Speak(result, "Jack", "gemini_live_advice");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Gemini Live trigger failed: {ex.Message}");
        }
    }
}
