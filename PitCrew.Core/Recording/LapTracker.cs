using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Recording;

/// <summary>
/// What is saved for a completed lap besides the time: whether the game counted it, the sector times, and whether the player
/// really drove it. Reviewed against the drives of 26 and 27 September 2026: every AMS2 lap_times row was valid=1 (26 had been
/// invalidated by the game), no row ever had a sector time, and a replay could finish laps.
///
/// Per tick: first the lap-completed check of the caller (it reads <see cref="Valid"/>, <see cref="Sectors"/> and
/// <see cref="NotDriven"/>, then calls <see cref="LapCompleted"/>), then <see cref="Track"/> with the same frame.
/// </summary>
public sealed class LapTracker
{
    private bool _invalidSeen;        // the game's verdict on the lap its timer is running
    private bool _unknownValiditySeen;
    private float _prevClock = -1f;
    private float _prevSector1, _prevSector2;
    private float _realSeconds;       // real time the game's lap timer was seen running, for that lap
    private DateTime _realTickAt = DateTime.MinValue;
    private bool _jumped;

    // LMU restarts its lap timer a few frames before the lap count goes up. The lap that ended at that restart is kept aside
    // until the count follows; by then the timer runs the new lap, and so do the verdict and the real time.
    private bool _endedEarly;
    private bool _endedInvalid;
    private bool _endedUnknownValidity;
    private float _endedReal;
    private bool _endedJumped;
    // AMS2 restarts the timer on the frame the count goes up, after the completion was handled: that restart just begins the
    // next lap.
    private bool _restartBelongsToCompletion;

    /// <summary>The game's verdict on the lap that is ending.</summary>
    public bool Valid => _endedEarly ? !_endedInvalid : !_invalidSeen;
    public bool ValidityKnown => !(_endedEarly ? _endedUnknownValidity : _unknownValiditySeen);

    public void Reset()
    {
        _invalidSeen = false; _prevClock = -1f; _prevSector1 = _prevSector2 = 0f;
        _unknownValiditySeen = _endedUnknownValidity = false;
        _realSeconds = 0f; _realTickAt = DateTime.MinValue; _jumped = false;
        _endedEarly = _endedInvalid = _endedJumped = _restartBelongsToCompletion = false; _endedReal = 0f;
    }

    /// <summary>A replay or another car on screen: the live lap's real time stands still meanwhile.</summary>
    public void Hold() => _realTickAt = DateTime.MinValue;

    /// <summary>After the caller handled a lap completion on this tick.</summary>
    public void LapCompleted()
    {
        if (_endedEarly) _endedEarly = false;   // the timer already runs the next lap
        else _restartBelongsToCompletion = true;
    }

    /// <summary>
    /// Every tick after the lap-completed check. The game's validity only counts while its lap timer runs: AMS2 stops it (-1) in
    /// the pit lane, the garage and on the grid and flags those parts invalid; a timed lap that starts after the timer stood still
    /// begins with the game's flag at that moment, so a cut in-lap does not taint the flying lap after a garage visit. While the
    /// timer runs forward the game's own flag counts (AMS2 raises it at a race start while the car is still behind the line and
    /// clears it once it crosses); when the timer jumps back before the lap count goes up (LMU resets it a few ticks early) the
    /// flag of the lap that is ending is kept.
    ///
    /// Also the real time of the lap: every fresh frame adds the time since the previous one while the game's clock runs
    /// (playing, or a menu with the time ticking, as at a pit stop in a race); a pause, a replay or a stall of more than a few
    /// seconds adds nothing.
    /// </summary>
    public void Track(TelemetryData t, bool fresh, bool teleport, DateTime nowUtc)
    {
        float clock = t.CurrentLapTime;
        bool startsAfterStill = clock >= 0f && clock < 5f && _prevClock < 0f;
        bool jumpedBack = clock >= 0f && _prevClock >= 0f && clock < _prevClock - 1f;

        if (jumpedBack)
        {
            // A new lap on the timer. Before the lap count went up (LMU): keep what the ended lap was.
            if (!_restartBelongsToCompletion)
            {
                _endedEarly = true;
                _endedInvalid = _invalidSeen;
                _endedUnknownValidity = _unknownValiditySeen;
                _endedReal = _realSeconds;
                _endedJumped = _jumped;
            }
            _restartBelongsToCompletion = false;
            _invalidSeen = t.LapInvalidated;
            _unknownValiditySeen = t.LapValidityKnown == false;
            _realSeconds = clock;
            _jumped = false;
        }
        else if (startsAfterStill)
        {
            // A timed lap after the garage or the grid starts clean; what came before it was no timed lap.
            _restartBelongsToCompletion = false;
            _endedEarly = false;
            _invalidSeen = t.LapInvalidated;
            _unknownValiditySeen = t.LapValidityKnown == false;
            _realSeconds = clock;
            _jumped = false;
        }
        else if (clock >= 0f)
        {
            _unknownValiditySeen |= t.LapValidityKnown == false;
            // Running forward: the game's own flag counts (AMS2 clears it after the line at a race start).
            if (clock >= _prevClock) _invalidSeen = t.LapInvalidated;
            else if (t.LapInvalidated) _invalidSeen = true;
            if (clock > 5f) _restartBelongsToCompletion = false;   // no restart came after the completion
            // LMU's count follows its restart within a few frames. A restart the count never followed was the start of a timed
            // lap, not the end of one: ACC sets its clock to zero at the green flag after the formation lap, with the count
            // still at 0, and the formation lap's 50 s of real time were held against the 109 s first lap (26 October 2026).
            if (clock > 5f) _endedEarly = false;
        }

        bool gameClockRuns = clock >= 0f && !t.ViewingOtherCar
                             && t.GameState is GameState.IngamePlaying or GameState.IngameInMenuTimeTicking;
        if (!jumpedBack && !startsAfterStill && gameClockRuns && fresh && _realTickAt != DateTime.MinValue)
        {
            float dt = (float)(nowUtc - _realTickAt).TotalSeconds;
            if (dt <= 2.5f) _realSeconds += dt;
        }
        if (gameClockRuns && fresh) _realTickAt = nowUtc;
        else if (!gameClockRuns) _realTickAt = DateTime.MinValue;
        if (teleport && clock >= 0f) _jumped = true;

        _prevClock = clock;
        _prevSector1 = t.Sector1Time;
        _prevSector2 = t.Sector2Time;
    }

    /// <summary>
    /// The sector times of the lap that just ended: sectors 1 and 2 from the tick before the line, sector 3 from the lap time. On
    /// the tick the lap count goes up AMS2 already shows the new lap's sector 1 and LMU still the finished lap's; both still show
    /// the finished lap's sector 3, which is the check. Nothing when the game gives no sectors or they do not add up.
    /// </summary>
    public (float?, float?, float?) Sectors(TelemetryData t)
    {
        float s1 = _prevSector1, s2 = _prevSector2, s3 = t.LastLapTime - s1 - s2;
        if (s1 <= 0f || s2 <= 0f || s3 <= 0f || t.Sector3Time <= 0f || MathF.Abs(s3 - t.Sector3Time) > 0.05f)
            return (null, null, null);
        return (s1, s2, s3);
    }

    /// <summary>
    /// Why the lap that just ended is not a lap the player drove, or null. The game's lap time is compared with the real time its
    /// timer was seen running: a lap that took clearly more game time than real time was not driven live (a replay at double speed
    /// shows a 125-second lap in 62 seconds). A slower wall clock (a stall, a menu) is normal and not refused.
    /// </summary>
    public string? NotDriven(TelemetryData t)
    {
        if (_endedEarly ? _endedJumped : _jumped) return "the car jumped during the lap";
        float real = _endedEarly ? _endedReal : _realSeconds;
        if (real <= 0f) return "the app did not see the lap being driven";
        if (t.LastLapTime > real * 1.15f + 1f)
            return $"lap time {t.LastLapTime:F2} s in {real:F1} s of real time (a replay or fast-forward)";
        return null;
    }
}
