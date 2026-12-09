using System.Diagnostics;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Recording;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// The recording of a drive, frame by frame, without a screen: which frames are the player's live driving (LiveFrameFilter),
/// when a session starts, changes to the next of the event and ends, which laps count (complete, driven live, the game's
/// verdict seen during the lap, sectors, the stored numbering), and saving the laps, the telemetry and the setup.
///
/// Moved out of MainWindow as it was (Docs/LINUX-SUPPORT.md, stage 1, 22 Oct 2026). What the app does around a recording
/// (the delta, the coaches, Carlo, the championship, the corner coach, the screen) it is told through <see cref="IHooks"/>,
/// at the moments it did that before. The clocks can be set, for a run that isn't in real time.
/// </summary>
public sealed class SessionRecorder
{
    /// <summary>What the app does at the recording's moments, in the order it did it.</summary>
    public interface IHooks
    {
        /// <summary>A line for sync.log.</summary>
        void Log(string action, string detail);

        /// <summary>A session is about to start (before its row in the database).</summary>
        void SessionStarting(TelemetryData t);

        /// <summary>The session started; 0 when the database wasn't ready (the coaches start all the same).</summary>
        void SessionStarted(TelemetryData t, int sessionId);

        /// <summary>A complete lap driven live was saved. <paramref name="first"/>: the start, or the lap out of the pits.</summary>
        void LapSaved(TelemetryData t, int storedLap, bool valid, bool first);

        /// <summary>The lap count changed and no lap was saved: the app started mid-lap, a lap not complete or not driven live, a restart.</summary>
        void LapCountChangedUnsaved(TelemetryData t);

        /// <summary>An end is coming: first thing, also when no session was recorded (only tried).</summary>
        void SessionClosing();

        /// <summary>Before the session's row is closed.</summary>
        void SessionEnding(int sessionId);

        /// <summary>The session's row is closed.</summary>
        void SessionEnded(int sessionId, int records);

        /// <summary>No session any more: after an end, and when one had only been tried.</summary>
        void SessionCleared();

        /// <summary>A frame was saved; <paramref name="records"/>: frames saved in this session.</summary>
        void TelemetrySaved(int records);

        /// <summary>The car's setup was saved with the session (the first frame on the move).</summary>
        void SetupSaved(TelemetryData t);
    }

    private readonly LocalTelemetryStore _store;
    private readonly Func<string> _gameName;
    private readonly IHooks _hooks;

    private readonly LiveFrameFilter _liveFilter = new();
    private readonly LapTracker _lapTracker = new();
    private readonly LapNumbering _lapNumbers = new();
    private string _recordingState = "";
    private readonly Dictionary<string, int> _skippedFrames = new();

    private int _sessionId;
    private bool _sessionStartAttempted;
    private bool _startSessionInMenu;
    private bool _setupCaptured;
    private int _sessionKind;
    private float _trackLength;      // cached track length for lap validation
    private float _maxLapDistance;   // max LapDistance reached in the current lap (for completeness check)
    private int _lastLap;
    private DateTime _sessionKindChangeSince = DateTime.MinValue;
    private DateTime _telemetrySaveErrorAt = DateTime.MinValue;

    public SessionRecorder(LocalTelemetryStore store, Func<string> gameName, IHooks hooks)
    {
        _store = store;
        _gameName = gameName;
        _hooks = hooks;
    }

    /// <summary>The clocks: the wall's, unless a run that isn't in real time sets its own.</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    public Func<DateTime> Now { get; set; } = () => DateTime.Now;

    /// <summary>The session being recorded (its row in the local database), 0 when none.</summary>
    public int SessionId => _sessionId;
    public string GameName => _gameName();

    /// <summary>The driver's live lap is on hold while a separate replay observer watches the pictures.</summary>
    public void HoldForReplay() => _lapTracker.Hold();
    public string TrackName { get; private set; } = "";
    public string TrackVariation { get; private set; } = "";
    public string CarName { get; private set; } = "";
    public string SessionType { get; private set; } = "";

    /// <summary>The lap count of the last frame.</summary>
    public int LastLap => _lastLap;

    /// <summary>Frames saved: in this session, or what the app shows before one starts.</summary>
    public int RecordCount { get; set; }

    /// <summary>This tick's verdict on the frame: live, fresh, a jump, someone else's car.</summary>
    public LiveFrameFilter LiveFilter => _liveFilter;

    /// <summary>A host can defer starting a new recording until a pending profile boundary has finished.</summary>
    public Func<bool>? CanStartSession { get; set; }
    /// <summary>Carry the event's pre-race menu across a deferred profile transition.</summary>
    public bool NextSessionMayStartInMenu { get => _startSessionInMenu; set => _startSessionInMenu = value; }


    /// <summary>Once per tick, before anything uses the frame.</summary>
    public void Classify(TelemetryData t, bool replayViewing = false)
    {
        _liveFilter.Classify(t, UtcNow(), replayViewing);
        if (_sessionId <= 0) { _recordingState = ""; return; }

        string state = _liveFilter.Reason(t);
        if (state != "live") _skippedFrames[state] = _skippedFrames.TryGetValue(state, out var n) ? n + 1 : 1;

        // Repeated frames and single jumps come and go many times a lap; only the longer states are worth a line.
        string shown = state is "repeated frame" or "car jumped" ? "live" : state;
        if (shown == _recordingState) return;
        if (_recordingState.Length > 0) _hooks.Log("Recording", shown == "live" ? "live again" : $"paused: {shown}");
        _recordingState = shown;
    }

    /// <summary>
    /// The session and lap handling of a frame. False for a replay or another car on screen: then nothing more this tick.
    /// </summary>
    public bool Frame(TelemetryData t)
    {
        // A replay or another car on screen is not the player's driving: it may not start a session, finish a lap (at double speed
        // it would be a lap twice as fast) or reach the coaches. The lap counter is left alone, so the live laps go on where they were.
        if (_liveFilter.NotPlayer)
        {
            _lapTracker.Hold();  // the real time of the live lap stands still meanwhile
            return false;
        }

        // A new game session inside the same event (practice, qualifying, race) is a new session for us too: its own recording with
        // its own type, and every coach starts fresh: Fred opens the broadcast, Carlo makes the race plan from what he measured in
        // practice, Jack changes mode. Before, the whole event stayed one session typed after its first part: the second real
        // drive recorded its race as "Practice" (the lap counter starting over inside it) and got no race intro and no start call.
        WatchSessionChange(t);

        // Session start - more permissive detection
        // Start recording when we're in-game with a valid track/car, even if not strictly "racing". After a change from practice
        // to race the menu before the start counts as well: that is where the fuel and the pit strategy are set.
        bool shouldStartSession = _sessionId == 0 &&
            !_sessionStartAttempted &&
            (t.GameState == GameState.IngamePlaying
             || _startSessionInMenu && t.GameState is GameState.IngameInMenuTimeTicking or GameState.IngamePaused) &&
            !string.IsNullOrEmpty(t.TrackName) &&
            !string.IsNullOrEmpty(t.CarName);

        if (shouldStartSession)
        {
            if (CanStartSession?.Invoke() == false) return false;
            _sessionStartAttempted = true;  // Prevent repeated attempts every tick
            _startSessionInMenu = false;
            _hooks.SessionStarting(t);

            // The formation lap belongs to the race (SessionKind): a race joined behind the pace car (LMU, RaceRoom, ACC) was
            // stored as "FormationLap", and the server, the session list and the coaches' memory saw no race (26 October 2026).
            string sessionType = t.SessionState == SessionState.FormationLap ? nameof(SessionState.Race) : t.SessionState.ToString();

            // Start local session with game name and weather snapshot
            _sessionId = _store.StartSession(t.TrackName, t.CarName, sessionType,
                t.TrackVariation, t.CarClass, t.TrackLength,
                gameName: _gameName(),
                ambientTemp: t.AmbientTemp, trackTemp: t.TrackTemp,
                rainDensity: t.RainDensity, windSpeed: t.WindSpeed);
            RecordCount = 0;
            _setupCaptured = false;

            if (_sessionId > 0)
            {
                TrackName = t.TrackName;
                TrackVariation = t.TrackVariation ?? "";
                CarName = t.CarName;
                SessionType = sessionType;
                _sessionKind = SessionKind(t.SessionState);
                _trackLength = t.TrackLength;
                _maxLapDistance = 0;
                _lapTracker.Reset();
                _lapNumbers.Reset();
                Debug.WriteLine($"[Session] Started session {_sessionId} at {t.TrackName} with {t.CarName}");
            }
            else
            {
                Debug.WriteLine($"[Session] DB not ready, session not started (DB initialized: {_store.IsInitialized})");
            }

            _hooks.SessionStarted(t, _sessionId);
        }

        // The lap numbers stored for this recording: a restart or a return to the garage does not give a number a second time
        if (_sessionId > 0 && _lapNumbers.Frame(t.LapsCompleted))
            _hooks.Log("LapCounterBack", $"{_lastLap} -> {t.LapsCompleted} in {SessionType}: stored laps go on from {_lapNumbers.Stored(t.LapsCompleted)}");

        // Track max lap distance for completeness validation
        if (t.LapDistance > _maxLapDistance)
            _maxLapDistance = t.LapDistance;

        // Lap completed. The first lap (the start, or the lap out of the pits) is saved too: every race was a lap short in lap_times.
        bool lapSaved = false;
        if (t.LapsCompleted > _lastLap && (_lastLap > 0 || t.LapsCompleted == 1) && t.LastLapTime > 0)
        {
            // Validate lap completeness: reject partial laps (teleport to pits, etc.)
            // A complete lap must cover at least 90% of track length.
            bool isCompleteLap = true;
            if (_trackLength > 100)
            {
                float coverage = _maxLapDistance / _trackLength;
                if (coverage < 0.90f)
                {
                    isCompleteLap = false;
                    Debug.WriteLine(
                        $"[Session] Rejected incomplete lap {t.LapsCompleted}: " +
                        $"distance {_maxLapDistance:F0}m / {_trackLength:F0}m = {coverage:P0}");
                }
            }

            // Also reject unreasonably short laps (< 20 seconds = likely teleport)
            if (t.LastLapTime < 20f)
                isCompleteLap = false;

            // Driven live, in real time? (LapTracker)
            if (isCompleteLap && _lapTracker.NotDriven(t) is { } notDriven)
            {
                isCompleteLap = false;
                _hooks.Log("LapRejected", $"lap {t.LapsCompleted}, {t.LastLapTime:F3} s: {notDriven}");
            }

            _maxLapDistance = 0; // Reset for next lap

            if (isCompleteLap)
            {
                // The game clears its invalid flag for the new lap on this very tick, so the verdict on the lap that just ended is
                // what was seen during it. Reading the flag here made every lap valid: 26 AMS2 laps the game had invalidated (track
                // cuts) went into lap_times, best laps and the leaderboard as clean.
                // AC explicitly supplies LapValidityKnown: only an associated previous-lap verdict can
                // certify its finish. A current-lap snapshot can lag/lead the native finish counter.
                bool valid = _lapTracker.Valid && (t.PreviousLapValid
                    ?? (t.LapValidityKnown == null && _lapTracker.ValidityKnown));
                var (s1, s2, s3) = _lapTracker.Sectors(t);
                int stored = _lapNumbers.Stored(t.LapsCompleted);
                _store.SaveLapTime(stored, t.LastLapTime, s1, s2, s3, valid);
                lapSaved = true;
                _hooks.LapSaved(t, stored, valid, first: _lastLap <= 0);
            }
            _lapTracker.LapCompleted();
        }
        // Any other change of the lap count ends the delta's running lap too, as one it cannot compare with: the first lap change
        // seen (the app started mid-session), a lap that was not complete or not driven live, a restart.
        if (t.LapsCompleted != _lastLap && !lapSaved)
            _hooks.LapCountChangedUnsaved(t);
        _lastLap = t.LapsCompleted;
        _lapTracker.Track(t, _liveFilter.Fresh, _liveFilter.Teleport, UtcNow());
        return true;
    }

    /// <summary>Session end - when we exit to menu. Last in the tick's session handling.</summary>
    public void EndIfInMenu(TelemetryData t)
    {
        bool shouldEndSession = (_sessionId > 0 || _sessionStartAttempted) &&
            (t.GameState == GameState.FrontEnd ||
             t.GameState == GameState.Exited);

        if (shouldEndSession)
        {
            EndSession();
            _startSessionInMenu = false;
        }
    }

    /// <summary>Practice, qualifying, race and time attack apart; the formation lap belongs to the race. 0: not a session.</summary>
    private static int SessionKind(SessionState state) => state switch
    {
        SessionState.Practice or SessionState.Test => 1,
        SessionState.Qualify => 2,
        SessionState.Race or SessionState.FormationLap => 3,
        SessionState.TimeAttack => 4,
        _ => 0,
    };

    /// <summary>The game went on to another session of the event (practice to race): close the recording, a new one follows.</summary>
    private void WatchSessionChange(TelemetryData t)
    {
        if (_sessionId <= 0 || _sessionKind == 0
            || t.GameState is not (GameState.IngamePlaying or GameState.IngameInMenuTimeTicking or GameState.IngamePaused))
        {
            _sessionKindChangeSince = DateTime.MinValue;
            return;
        }

        int kind = SessionKind(t.SessionState);
        if (kind == 0 || kind == _sessionKind)
        {
            _sessionKindChangeSince = DateTime.MinValue;
            return;
        }

        // Held for a moment: the first frames after a change repeat the last frame of the session before.
        if (_sessionKindChangeSince == DateTime.MinValue)
        {
            _sessionKindChangeSince = Now();
            return;
        }
        if ((Now() - _sessionKindChangeSince).TotalSeconds < 1.5) return;

        _hooks.Log("SessionChange", $"{SessionType} -> {t.SessionState}");
        _sessionKindChangeSince = DateTime.MinValue;
        EndSession();
        _startSessionInMenu = true;
    }

    /// <summary>Closes the recording of the current session (local database, a last sync) and forgets it.</summary>
    public void EndSession()
    {
        _hooks.SessionClosing();
        if (_sessionId > 0)
        {
            LogRecordingSummary();
            _hooks.SessionEnding(_sessionId);
            _store.EndSession();
            _hooks.SessionEnded(_sessionId, RecordCount);
        }
        _sessionId = 0;
        TrackName = "";
        TrackVariation = "";
        CarName = "";
        SessionType = "";
        _sessionKind = 0;
        _sessionStartAttempted = false;  // Allow new session next time we enter a race
        _hooks.SessionCleared();
    }

    /// <summary>Another game was detected: its reader starts without a session. A session still open is closed first, as at
    /// the menu: a game that was shut down from the race never showed its menu, and the session stayed without ended_at, so
    /// its upload was never completed and the server kept its laps out of every ranking (ACC to RaceRoom, 26 October 2026;
    /// all 7 open sessions in the owner's database were followed by another game).</summary>
    public void ForgetSessionForNewGame()
    {
        if (_sessionId > 0) EndSession();
        _sessionId = 0;
        _lastLap = 0;
        _sessionStartAttempted = false;
        _setupCaptured = false;
    }

    /// <summary>Capture full car setup on first frame with speed > 5 m/s (avoids loading screen zeros).</summary>
    public void CaptureSetupIfDue(TelemetryData t)
    {
        if (!(!_setupCaptured && _sessionId > 0 && _liveFilter.Live && t.Speed > 5)) return;

        _store.UpdateSessionSetup(_sessionId,
            t.BrakeBias,
            t.TyrePressure?.Length >= 4 ? t.TyrePressure[0] : 0,
            t.TyrePressure?.Length >= 4 ? t.TyrePressure[1] : 0,
            t.TyrePressure?.Length >= 4 ? t.TyrePressure[2] : 0,
            t.TyrePressure?.Length >= 4 ? t.TyrePressure[3] : 0,
            t.AntiLockSetting, t.TractionControlSetting,
            // Extended setup
            t.Wings?.Length >= 2 ? t.Wings[0] : 0,
            t.Wings?.Length >= 2 ? t.Wings[1] : 0,
            t.FuelCapacity, t.FuelLevel,
            t.TyreCompound?.Length >= 4 ? t.TyreCompound[0] : null,
            t.TyreCompound?.Length >= 4 ? t.TyreCompound[1] : null,
            t.TyreCompound?.Length >= 4 ? t.TyreCompound[2] : null,
            t.TyreCompound?.Length >= 4 ? t.TyreCompound[3] : null,
            t.RideHeight?.Length >= 4 ? t.RideHeight[0] : 0,
            t.RideHeight?.Length >= 4 ? t.RideHeight[1] : 0,
            t.RideHeight?.Length >= 4 ? t.RideHeight[2] : 0,
            t.RideHeight?.Length >= 4 ? t.RideHeight[3] : 0,
            (int)t.ErsDeploymentMode, t.MaxRPM, t.NumGears);

        _hooks.SetupSaved(t);
        _setupCaptured = true;
    }

    /// <summary>Only the player's live driving is recorded (LiveFrameFilter).</summary>
    public void SaveTelemetryIfLive(TelemetryData t)
    {
        if (_sessionId <= 0 || !_liveFilter.Recordable) return;

        var record = new TelemetryRecord
        {
            TyresOut = t.TyresOut,
            TrackLimitsJson = TrackLimitTelemetryCodec.Serialize(t.TrackLimits),
            // Position & Lap (the recording's number: after a restart it goes on, see LapNumbering)
            Lap = _lapNumbers.Stored(t.LapsCompleted),
            LapDistance = t.LapDistance,
            CurrentSector = t.CurrentSector,
            LapInvalidated = t.LapInvalidated,
            Position = t.Position,

            // Timing
            LapTime = t.CurrentLapTime,
            Sector1Time = t.Sector1Time,
            Sector2Time = t.Sector2Time,
            Sector3Time = t.Sector3Time,
            SplitAhead = t.SplitTimeAhead,
            SplitBehind = t.SplitTimeBehind,

            // Inputs
            Throttle = t.Throttle,
            Brake = t.Brake,
            Steering = t.Steering,
            Clutch = t.Clutch,
            Handbrake = t.Handbrake,

            // Car State
            Speed = t.Speed,
            Rpm = t.RPM,
            Gear = t.Gear,
            BoostAmount = t.BoostAmount,
            EngineTorque = t.EngineTorque,
            TurboBoost = t.TurboBoostPressure,
            BrakeBias = t.BrakeBias,

            // Fuel
            FuelLevel = t.FuelLevel,

            // Motion / G-forces
            LocalAcceleration = t.LocalAcceleration,
            Orientation = t.Orientation,
            WorldPosition = t.WorldPosition,
            AngularVelocity = t.AngularVelocity,
            LocalVelocity = t.LocalVelocity,

            // Tyres
            TyreTemp = t.TyreTemp,
            TyreTempLeft = t.TyreTempLeft,
            TyreTempCenter = t.TyreTempCenter,
            TyreTempRight = t.TyreTempRight,
            TyreWear = t.TyreWear,
            TyrePressure = t.TyrePressure,
            BrakeTemp = t.BrakeTemp,
            BrakeDamage = t.BrakeDamage,
            SuspensionDamage = t.SuspensionDamage,
            SuspensionTravel = t.SuspensionTravel,
            RideHeight = t.RideHeight,
            TyreRPS = t.TyreRPS,
            Terrain = t.Terrain,
            TyreTreadTemp = t.TyreTreadTemp,
            TyreLayerTemp = t.TyreLayerTemp,
            TyreCarcassTemp = t.TyreCarcassTemp,
            TyreRimTemp = t.TyreRimTemp,
            TyreAirTemp = t.TyreInternalAirTemp,
            TyreHeight = t.TyreHeightAboveGround,
            WheelPosY = t.WheelLocalPositionY,
            TyreSlipAngle = t.TyreSlipAngle,
            TyreLoad = t.TyreLoad,
            TyreCamber = t.TyreCamber,
            TyreAligningTorque = t.TyreAligningTorque,
            SteeringShaftTorque = t.SteeringShaftTorque,
            SteeringForceRaw = t.SteeringForceRaw,

            // Temperatures
            OilTemp = t.OilTemp,
            WaterTemp = t.WaterTemp,
            AmbientTemp = t.AmbientTemp,
            TrackTemp = t.TrackTemp,

            // Damage
            AeroDamage = t.AeroDamage,
            EngineDamage = t.EngineDamage,
            CrashState = (int)t.CrashState,

            // Clutch
            ClutchTemp = t.ClutchTemp,
            ClutchWear = t.ClutchWear,

            // Pit & Flags
            PitMode = (int)t.PitMode,
            PitSchedule = (int)t.PitSchedule,
            FlagColour = (int)t.HighestFlag,
            FlagReason = (int)t.FlagReason,
            YellowFlagState = (int)t.YellowFlagState,

            // DRS/ERS
            DrsState = (int)t.DrsState,
            ErsMode = (int)t.ErsDeploymentMode,
            BatteryCharge = t.BatteryCharge,
            ElectricMotorState = t.ElectricMotorState,
            BrakeMigration = t.BrakeMigration,
            MotorMap = t.MotorMap,

            // Weather
            RainDensity = t.RainDensity,
            SnowDensity = t.SnowDensity,
            WindSpeed = t.WindSpeed,

            // Wings
            WingFront = t.Wings[0],
            WingRear = t.Wings[1],

            // Sector benchmarks
            WorldFastestS1 = t.WorldFastestSector1,
            WorldFastestS2 = t.WorldFastestSector2,
            WorldFastestS3 = t.WorldFastestSector3,
            NumSectors = t.NumSectors
        };

        // Saved 20 times a second on this thread: a database fault (full disk, a damaged file) is logged once a minute and the
        // drive goes on. Thrown from here it reached the crash handler, an error box on top of the game every tick.
        try
        {
            _store.SaveTelemetry(record);
        }
        catch (Exception ex)
        {
            if (UtcNow() - _telemetrySaveErrorAt > TimeSpan.FromMinutes(1))
            {
                _telemetrySaveErrorAt = UtcNow();
                _hooks.Log("TelemetryDbError", $"{ex.GetType().Name}: {ex.Message}");
            }
            return;
        }
        RecordCount++;
        _hooks.TelemetrySaved(RecordCount);
    }

    /// <summary>At the end of a session: what was left out and why, so a recording can be checked afterwards.</summary>
    private void LogRecordingSummary()
    {
        if (_skippedFrames.Count > 0)
            _hooks.Log("RecordingSkipped", string.Join(", ", _skippedFrames.OrderByDescending(x => x.Value).Select(x => $"{x.Value} {x.Key}")));
        _skippedFrames.Clear();
        _recordingState = "";
    }
}
