using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Services;

/// <summary>
/// Detects and learns track corners from telemetry data.
/// Captures screenshots at four key phases: Brake, Turn-in, Throttle, Exit.
/// </summary>
public class CornerDetectionService
{
    // Four pictures of the game per corner went to the Screenshots folder (5.3 GB on the game PC by October 2026), but
    // nothing ever read them back and their upload was never called. Off until a feature needs them; the ids stay null.
    private const bool CaptureScreenshots = false;
    private string? Capture() => CaptureScreenshots ? _screenshotService.QueueGameWindowCapture(_gameWindowTitle) : null;

    private readonly ScreenshotService _screenshotService;
    private readonly LocalTelemetryStore _store;

    // Current state
    private TrackLayout? _currentTrack;
    private List<CornerPassData> _currentLapCorners = new();
    private int _currentCornerIndex = -1;
    private bool _inCorner;
    private bool _braking;
    private float _cornerEntryDistance;
    private float _cornerEntryTime;
    private float _brakeStartDistance;
    private float _maxBrakeThisCorner;
    private float _minSpeedThisCorner = float.MaxValue;
    private float _maxSteeringThisCorner;
    private bool _trailBrakingDetected;
    private float _coastingDurationThisCorner;
    private float _coastingStartTime;
    private bool _wasCoasting;

    // Gear tracking
    private int _lastValidGear;
    private int _entryGearThisCorner;
    private int _apexGearThisCorner;
    private int _exitGearThisCorner;

    // Screenshot UUID state for the four corner phases
    private string? _screenshotBrakeId;
    private string? _screenshotTurnInId;
    private string? _screenshotThrottleId;
    private string? _screenshotExitId;
    private bool _turnInCaptured;
    private bool _throttleCaptured;

    // Detection thresholds
    private const float BrakeThreshold = 0.1f;        // 10% brake = braking
    private const float SteeringThreshold = 0.15f;    // 15% steering = turning
    private const float CornerExitThrottle = 0.5f;    // 50% throttle = corner exit
    private const float MinCornerDuration = 0.5f;     // Min 0.5 seconds to be a corner
    private const float TurnInSteeringMin = 0.20f;    // 20% steering = turn-in moment

    // Learning state
    private List<float> _detectedBrakePoints = new();
    private int _learningLap;

    // Game window title for screenshot capture (configurable per game)
    private string _gameWindowTitle = "Automobilista";

    public event EventHandler<CornerPassData>? OnCornerCompleted;
    public event EventHandler<TrackLayout>? OnTrackLearned;

    public TrackLayout? CurrentTrack => _currentTrack;
    public bool IsLearning => _learningLap < 3;

    public CornerDetectionService(ScreenshotService screenshotService, LocalTelemetryStore store)
    {
        _screenshotService = screenshotService;
        _store = store;
    }

    /// <summary>
    /// Start tracking a new session on a track
    /// </summary>
    public void StartSession(string trackName, string trackVariation, float trackLength, string? gameName = null)
    {
        // Set game window title for screenshots
        _gameWindowTitle = ScreenshotService.WindowTitleFor(gameName) ?? _gameWindowTitle;

        _currentTrack = _store.LoadTrackLayout(trackName, trackVariation);

        if (_currentTrack == null)
        {
            _currentTrack = new TrackLayout
            {
                TrackName = trackName,
                TrackVariation = trackVariation,
                TrackLength = trackLength,
                LastUpdated = DateTime.UtcNow
            };
            _learningLap = 0;
        }
        else
        {
            _learningLap = 3; // Already learned
        }

        ResetLapState();
    }

    /// <summary>
    /// Process telemetry data for corner detection (call at 20Hz).
    /// 
    /// Screenshot capture points:
    ///   1. BRAKE    — first frame where brake > threshold (start of braking zone)
    ///   2. TURN-IN  — first frame in-corner where steering crosses TurnInSteeringMin
    ///   3. THROTTLE — first frame in-corner where throttle > 50% (power application)
    ///   4. EXIT     — frame where corner ends (throttle up + steering straight)
    /// </summary>
    public void ProcessTelemetry(TelemetryData t)
    {
        if (_currentTrack == null || !t.IsRacing) return;

        // Track last valid gear (ignore 0=neutral, -1=reverse during shifts)
        if (t.Gear > 0) _lastValidGear = t.Gear;

        bool isBraking = t.Brake > BrakeThreshold;
        bool isTurning = Math.Abs(t.Steering) > SteeringThreshold;
        bool isAccelerating = t.Throttle > CornerExitThrottle;

        // ── Phase 1: Detect brake point ────────────────────────────
        if (isBraking && !_braking)
        {
            _braking = true;
            _brakeStartDistance = t.LapDistance;
            _screenshotBrakeId = Capture();
        }
        if (!isBraking && _braking)
        {
            _braking = false;
        }

        // ── Corner entry: braking + turning ────────────────────────
        if (!_inCorner && isBraking && isTurning)
        {
            _inCorner = true;
            _cornerEntryDistance = t.LapDistance;
            _cornerEntryTime = t.CurrentLapTime;
            _maxBrakeThisCorner = t.Brake;
            _minSpeedThisCorner = t.Speed;
            _maxSteeringThisCorner = Math.Abs(t.Steering);
            _trailBrakingDetected = false;
            _coastingDurationThisCorner = 0;
            _wasCoasting = false;
            _turnInCaptured = false;
            _throttleCaptured = false;
            _screenshotTurnInId = null;
            _screenshotThrottleId = null;
            _screenshotExitId = null;
            _entryGearThisCorner = _lastValidGear;
            _currentCornerIndex++;
        }

        // ── While in corner: track data + capture screenshots ──────
        if (_inCorner)
        {
            _maxBrakeThisCorner = Math.Max(_maxBrakeThisCorner, t.Brake);
            if (t.Speed <= _minSpeedThisCorner)
            {
                _minSpeedThisCorner = t.Speed;
                _apexGearThisCorner = _lastValidGear;
            }
            _maxSteeringThisCorner = Math.Max(_maxSteeringThisCorner, Math.Abs(t.Steering));

            // Trail braking detection
            if (isBraking && Math.Abs(t.Steering) > 0.3f)
                _trailBrakingDetected = true;

            // Coasting detection: neither braking (>5%) nor on throttle (>5%)
            bool isCoasting = t.Brake < 0.05f && t.Throttle < 0.05f;
            if (isCoasting && !_wasCoasting)
            {
                _coastingStartTime = t.CurrentLapTime;
                _wasCoasting = true;
            }
            else if (!isCoasting && _wasCoasting)
            {
                _coastingDurationThisCorner += t.CurrentLapTime - _coastingStartTime;
                _wasCoasting = false;
            }

            // Phase 2: Turn-in — first significant steering input in corner
            if (!_turnInCaptured && Math.Abs(t.Steering) >= TurnInSteeringMin)
            {
                _screenshotTurnInId = Capture();
                _turnInCaptured = true;
            }

            // Phase 3: Throttle application — first meaningful gas in corner
            if (!_throttleCaptured && t.Throttle >= CornerExitThrottle)
            {
                _screenshotThrottleId = Capture();
                _throttleCaptured = true;
            }
        }

        // ── Corner exit: accelerating + straightening ──────────────
        if (_inCorner && isAccelerating && !isTurning)
        {
            float cornerDuration = t.CurrentLapTime - _cornerEntryTime;

            if (cornerDuration >= MinCornerDuration)
            {
                // Close any active coasting at corner exit
                if (_wasCoasting)
                {
                    _coastingDurationThisCorner += t.CurrentLapTime - _coastingStartTime;
                    _wasCoasting = false;
                }

                // Phase 4: Exit screenshot
                _screenshotExitId = Capture();
                _exitGearThisCorner = _lastValidGear;

                var cornerData = new CornerPassData
                {
                    LapNumber = t.LapsCompleted + 1,
                    CornerNumber = _currentCornerIndex + 1,
                    EntryTime = _cornerEntryTime,
                    ExitTime = t.CurrentLapTime,
                    BrakePointDistance = _brakeStartDistance,
                    MaxBrakePressure = _maxBrakeThisCorner,
                    EntrySpeed = t.Speed,
                    MinSpeed = _minSpeedThisCorner,
                    ExitSpeed = t.Speed,
                    MaxSteering = _maxSteeringThisCorner,
                    TrailBraking = _trailBrakingDetected,
                    ThrottleOnApex = t.Throttle,
                    CoastingDuration = _coastingDurationThisCorner,
                    // All four phase screenshot UUIDs
                    ScreenshotBrakeId = _screenshotBrakeId,
                    ScreenshotTurnInId = _screenshotTurnInId,
                    ScreenshotThrottleId = _screenshotThrottleId,
                    ScreenshotExitId = _screenshotExitId,
                    EntryGear = _entryGearThisCorner,
                    ApexGear = _apexGearThisCorner,
                    ExitGear = _exitGearThisCorner,
                    Timestamp = DateTime.UtcNow
                };

                _currentLapCorners.Add(cornerData);
                OnCornerCompleted?.Invoke(this, cornerData);

                if (IsLearning)
                    _detectedBrakePoints.Add(_brakeStartDistance);
            }

            _inCorner = false;
            _screenshotBrakeId = null;
            _screenshotTurnInId = null;
            _screenshotThrottleId = null;
            _screenshotExitId = null;
        }
    }

    /// <summary>
    /// Called when a lap is completed
    /// </summary>
    public void OnLapCompleted(int lapNumber)
    {
        if (_currentTrack == null) return;

        foreach (var corner in _currentLapCorners)
        {
            corner.LapNumber = lapNumber;
            _store.SaveCornerPass(corner);
        }

        if (IsLearning)
        {
            _learningLap++;
            if (_learningLap >= 3)
                FinalizeTrackLayout();
        }

        ResetLapState();
    }

    private void FinalizeTrackLayout()
    {
        if (_currentTrack == null) return;

        var allCorners = _store.GetCornerPassesForSession(_currentTrack.TrackName, 3);
        var cornerGroups = GroupCornersByPosition(allCorners);

        _currentTrack.Corners.Clear();
        int cornerNum = 1;

        // Op baanvolgorde nummeren, niet op de volgorde waarin de bochten
        // ontdekt werden. De groepssleutel was een ontdekkings-index, dus bocht
        // 1 werd "de eerste bocht waar je in deze sessie voor remde" - niet de
        // eerste bocht na start/finish. Op rempunt-afstand (lap_distance vanaf
        // 0 = de lijn) klopt bocht 1 wél met de eerste bocht op de baan.
        var opBaanvolgorde = cornerGroups
            .OrderBy(g => g.Value.Average(p => p.BrakePointDistance));

        foreach (var group in opBaanvolgorde)
        {
            var passes = group.Value;
            var avgBrakePoint = passes.Average(p => p.BrakePointDistance);
            var avgEntryDist = passes.Average(p => p.BrakePointDistance + 50);
            var avgSteering = passes.Average(p => p.MaxSteering);

            var corner = new Corner
            {
                CornerNumber = cornerNum++,
                EntryDistance = avgEntryDist,
                TypicalBrakePoint = avgBrakePoint,
                Direction = avgSteering > 0 ? "Right" : "Left",
                CornerType = ClassifyCorner(passes)
            };

            _currentTrack.Corners.Add(corner);
        }

        _currentTrack.LapsAnalyzed = 3;
        _currentTrack.LastUpdated = DateTime.UtcNow;
        _store.SaveTrackLayout(_currentTrack);
        OnTrackLearned?.Invoke(this, _currentTrack);
    }

    private Dictionary<int, List<CornerPassData>> GroupCornersByPosition(List<CornerPassData> passes)
    {
        var groups = new Dictionary<int, List<CornerPassData>>();
        const float positionTolerance = 50f;

        foreach (var pass in passes)
        {
            bool foundGroup = false;
            foreach (var group in groups)
            {
                var avgPos = group.Value.Average(p => p.BrakePointDistance);
                if (Math.Abs(pass.BrakePointDistance - avgPos) < positionTolerance)
                {
                    group.Value.Add(pass);
                    foundGroup = true;
                    break;
                }
            }
            if (!foundGroup)
                groups[groups.Count] = new List<CornerPassData> { pass };
        }

        return groups;
    }

    private string ClassifyCorner(List<CornerPassData> passes)
    {
        // Research-based classification using speed ratio (Vmin / Ventry)
        var avgMinSpeed = passes.Average(p => p.MinSpeed);
        var avgEntrySpeed = passes.Average(p => p.EntrySpeed);

        if (avgEntrySpeed > 0)
        {
            float speedRatio = avgMinSpeed / avgEntrySpeed;
            return speedRatio switch
            {
                < 0.20f => "Hairpin",
                < 0.35f => "Slow",
                < 0.50f => "Medium",
                < 0.65f => "Fast",
                _ => "Kink"
            };
        }

        // Fallback to absolute speed if no entry speed data
        float avgMinKph = avgMinSpeed * 3.6f;
        return avgMinKph switch
        {
            < 60 => "Hairpin",
            < 100 => "Slow",
            < 150 => "Medium",
            _ => "Fast"
        };
    }

    private void ResetLapState()
    {
        _currentLapCorners.Clear();
        _currentCornerIndex = -1;
        _inCorner = false;
        _braking = false;
        _screenshotBrakeId = null;
        _screenshotTurnInId = null;
        _screenshotThrottleId = null;
        _screenshotExitId = null;
        _turnInCaptured = false;
        _throttleCaptured = false;
        _minSpeedThisCorner = float.MaxValue;
        _coastingDurationThisCorner = 0;
        _wasCoasting = false;
        _entryGearThisCorner = 0;
        _apexGearThisCorner = 0;
        _exitGearThisCorner = 0;
    }

}
