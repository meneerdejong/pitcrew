namespace PitCrewSharp.Core.Timing;

/// <summary>What the delta compares the running lap with.</summary>
public enum DeltaMode
{
    /// <summary>The fastest valid lap of this session (what AMS2 and ACC show by default).</summary>
    SessionBest = 0,
    /// <summary>A lap of another PitCrew driver, chosen in the settings.</summary>
    OtherPlayer = 1,
    /// <summary>Your fastest valid lap ever on this track with this car (from the laps you saved), or this session's if faster.</summary>
    PersonalBest = 2,
    /// <summary>The lap before this one, valid or not.</summary>
    LastLap = 3,
    /// <summary>Your best stretch of each twentieth of the track this session, put together: the lap you could drive.</summary>
    Optimal = 4,
}

/// <summary>
/// One lap as time against distance: when the car was where. The distances only grow through the lap (see DeltaTimer: the
/// game's lap distance can jump back at the line before or after the lap count changes, and in Assetto Corsa where the track's
/// spline begins, which is not always the timing line). A finished lap ends at the line, at its lap time.
/// </summary>
public sealed class LapTrace
{
    private readonly List<float> _d = new();
    private readonly List<float> _t = new();

    public float LapTime { get; private set; }
    /// <summary>Points more than <see cref="DeltaTimer.MaxPointGap"/> apart: frames were missing while the car moved.</summary>
    public bool HasGap { get; private set; }
    /// <summary>
    /// Not a lap to compare with: the distance leapt forward faster than a car can go, or went back (reversing after a spin;
    /// AMS2's pit lane, where the lap distance jumps to the line and back to the pit box: in the race of 1 October a pit lap's
    /// trace put the line 20 seconds early and made the next lap's last-lap delta +1.6 s instead of -18.4 s).
    /// </summary>
    public bool Irregular { get; private set; }
    internal void MarkIrregular() => Irregular = true;
    /// <summary>
    /// The lap began at speed: the car covered the first <see cref="DeltaTimer.FlyingCheckDistance"/> metres after its
    /// start at <see cref="DeltaTimer.FlyingMinSpeed"/> or more. A standing start is not: in the race of 2 October the
    /// first lap from the grid (111.8 s) became the session best, and laps 2 and 3 showed -12 s against it.
    /// </summary>
    public bool FlyingStart { get; private set; }
    public int Count => _d.Count;
    public float StartDistance => _d.Count > 0 ? _d[0] : 0f;
    public float EndDistance => _d.Count > 0 ? _d[^1] : 0f;
    public bool Finished => LapTime > 0f;

    internal void Add(float distance, float time)
    {
        if (_d.Count > 0 && distance - _d[^1] > DeltaTimer.MaxPointGap)
        {
            // Frames missing while the car drove on (an app hitch: a second of Spa's Kemmel straight) is harmless, the line between
            // the points is right. Covered faster than any car can: a jump (AMS2's pit lane leaps to the line), not a lap.
            HasGap = true;
            if ((distance - _d[^1]) / Math.Max(time - _t[^1], 0.001f) > DeltaTimer.MaxSpeed) Irregular = true;
        }
        _d.Add(distance);
        _t.Add(time);
    }

    /// <summary>
    /// Where the lap time was zero: the first point, moved back by the time it took to get there at the speed of the first
    /// points. The lap's line, one track length further on, is where it ends.
    /// </summary>
    private float Origin()
    {
        float d0 = _d[0], t0 = _t[0];
        if (t0 <= 0f) return d0;
        for (int i = 1; i < _d.Count; i++)
            if (_t[i] - t0 > 0.05f) return d0 - (_d[i] - d0) / (_t[i] - t0) * t0;
        return d0;
    }

    /// <summary>
    /// The line, at the lap time: one track length after the lap's start. Without a track length (or when that is behind the
    /// last point), where the car's last speed would have taken it. Placing it by speed alone went wrong when frames were
    /// missing at the end of a lap (a pit stop in a recording): the line landed hundreds of metres too far.
    /// </summary>
    internal void Finish(float lapTime, float trackLength)
    {
        LapTime = lapTime;
        int n = _d.Count;
        if (n == 0) return;
        float origin = Origin();
        FlyingStart = TimeAt(origin + DeltaTimer.FlyingCheckDistance) <= DeltaTimer.FlyingCheckDistance / DeltaTimer.FlyingMinSpeed;
        float lastT = _t[n - 1];
        if (lapTime <= lastT)
        {
            _t[n - 1] = lapTime;
            return;
        }
        float end = trackLength > 0f ? Origin() + trackLength : float.NaN;
        if (float.IsNaN(end) || end <= _d[n - 1])
        {
            float speed = 0f;
            for (int i = n - 2; i >= 0 && speed <= 0f; i--)
                if (_t[n - 1] - _t[i] > 0.05f) speed = (_d[n - 1] - _d[i]) / (_t[n - 1] - _t[i]);
            end = _d[n - 1] + Math.Max(0f, speed) * (lapTime - lastT);
        }
        if (end > _d[n - 1] + 0.01f) Add(end, lapTime);
        else _t[n - 1] = lapTime;
    }

    /// <summary>A finished trace made of given points (the optimal lap).</summary>
    internal void FinishAt(float lapTime)
    {
        LapTime = lapTime;
        FlyingStart = true;
    }

    /// <summary>The time at a distance, between the two points around it. Before the first point: the first point's time
    /// scaled down from the start; after the last: the lap time.</summary>
    public float TimeAt(float distance)
    {
        int n = _d.Count;
        if (n == 0) return 0f;
        if (distance <= _d[0]) return _d[0] > 0f && distance > 0f ? _t[0] * distance / _d[0] : _t[0];
        if (distance >= _d[n - 1]) return _t[n - 1];
        int lo = 0, hi = n - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (_d[mid] <= distance) lo = mid; else hi = mid;
        }
        float span = _d[hi] - _d[lo];
        return span <= 0f ? _t[lo] : _t[lo] + (distance - _d[lo]) / span * (_t[hi] - _t[lo]);
    }

    /// <summary>
    /// A lap from recorded frames (lap distance, lap time) in the order they were driven, the way DeltaTimer builds one live:
    /// for a saved personal best or another driver's lap from the server. Null when there is not enough of it.
    /// </summary>
    public static LapTrace? FromFrames(IEnumerable<(float Distance, float Time)> frames, float trackLength, float lapTime)
    {
        var timer = new DeltaTimer();
        timer.Reset(trackLength);
        foreach (var (d, t) in frames) timer.Frame(d, t);
        return timer.CompleteForTrace(lapTime);
    }
}

/// <summary>
/// The delta timer: how far ahead or behind the running lap is on a reference lap, at the same place on the track.
///
/// It replaced a version in MainWindow (2 October 2026) that the owner found "a lot of times" off from the game's own delta.
/// That one kept its reference across sessions, tracks and cars (it was never cleared); judged a lap's validity by the game's
/// flag on the tick the next lap began, when AMS2 has already cleared it, so cut laps became the reference; stopped sampling
/// for the rest of a lap when the lap distance jumped back (at the line a frame before the lap count, or Assetto Corsa's spline
/// start); and overwrote the session best with another driver's lap in that mode. Here the caller reports a lap with the same
/// verdict the saved lap times get (LapTracker), and every reference is kept apart.
///
/// Per live frame of the player: <see cref="Frame"/>; when the game counts a lap: <see cref="LapCompleted"/> (before that
/// tick's frame); at a new session, track or car: <see cref="Reset"/>.
/// </summary>
public sealed class DeltaTimer
{
    /// <summary>A point of the running lap every this many metres.</summary>
    public const float SampleSpacing = 5f;
    /// <summary>
    /// The optimal lap is made of this many stretches (at least <see cref="MinSegmentLength"/> each). Not 100 m ones: the best
    /// of fifteen laps for each of Spa's seventy 100 m stretches added up to 5.3 s under the best lap of the race of 1 October,
    /// lap-to-lap scatter more than speed. Twenty is about what sims use for their optimal lap (sector splits).
    /// </summary>
    public const int SegmentCount = 20;
    public const float MinSegmentLength = 100f;
    /// <summary>Two points of a lap further apart than this: frames were missing while the car moved (at 400 km/h and ten
    /// frames a second a frame is 11 m).</summary>
    public const float MaxPointGap = 60f;
    /// <summary>No car covers a stretch faster than this (m/s, 430 km/h): a quicker one comes from missing frames.</summary>
    public const float MaxSpeed = 120f;
    /// <summary>The distance going back more than this within a lap makes it irregular (a few metres is noise or a wobble).</summary>
    public const float BackwardsTolerance = 10f;
    /// <summary>A lap is a flying lap when it covers its first this many metres at <see cref="FlyingMinSpeed"/> (m/s) or
    /// more: 50 m at 54 km/h. From the grid it takes 4-5 s.</summary>
    public const float FlyingCheckDistance = 50f;
    public const float FlyingMinSpeed = 15f;

    private float _trackLength;
    private LapTrace _current = new();
    private LapTrace? _ended;          // the timer restarted before the lap count went up (LMU does that a few ticks early)
    private float _offset;
    private float _prevRaw = float.NaN;
    private float _prevTime = -1f;
    private float _lastSampleD = float.NegativeInfinity;
    private float _nowD = float.NaN;
    private float _nowT = -1f;
    /// <summary>
    /// The running lap began from standstill (the grid, the pit box, the first lap of a session): no delta on it. In the race
    /// of 8 October the first lap from the grid showed +4.4 s at the line and +13.5 s at its end against qualifying's best.
    /// </summary>
    private bool _standingLap = true;

    private float[]? _bestSegments;
    private LapTrace? _optimal;

    public LapTrace? SessionBest { get; private set; }
    public LapTrace? LastLap { get; private set; }
    /// <summary>Set by the caller from the saved laps; a faster valid lap of this session replaces it.</summary>
    public LapTrace? PersonalBest { get; set; }
    /// <summary>Another driver's lap, when its frames could be fetched.</summary>
    public LapTrace? OtherPlayer { get; set; }
    /// <summary>Another driver's lap time, when only that is known: the delta then follows your own best lap, scaled to it.</summary>
    public float OtherPlayerLapTime { get; set; }
    public LapTrace? Optimal => _optimal;

    /// <summary>A new session, track or car: the running lap and this session's references start over, the personal best too
    /// unless <paramref name="keepPersonalBest"/> (the same track and car: qualifying into the race). Personal best and the
    /// other driver are the caller's to set again.</summary>
    public void Reset(float trackLength, bool keepPersonalBest = false)
    {
        if (!keepPersonalBest) PersonalBest = null;
        OtherPlayer = null;
        OtherPlayerLapTime = 0f;
        _trackLength = trackLength;
        _current = new LapTrace();
        _ended = null;
        ResetDistance();
        _prevTime = -1f;
        _nowD = float.NaN;
        _nowT = -1f;
        _standingLap = true;
        SessionBest = null;
        LastLap = null;
        _bestSegments = null;
        _optimal = null;
    }

    /// <summary>The game gave no track length when the session started and does now: use it, keeping what was driven.</summary>
    public void SetTrackLength(float trackLength)
    {
        if (_trackLength <= 0f && trackLength > 0f) _trackLength = trackLength;
    }

    private void ResetDistance()
    {
        _offset = 0f;
        _prevRaw = float.NaN;
        _lastSampleD = float.NegativeInfinity;
    }

    /// <summary>
    /// A live frame of the player's running lap. A lap time below zero is a timer that is not running (pit lane, garage, the
    /// grid in AMS2): nothing to compare. The distance is made one that only grows through the lap: at the start of a lap a
    /// distance still near the track length (the game resets it a tick later) counts as just before the line, and a jump back
    /// of more than half the track (the line, or a spline that starts elsewhere) adds a track length.
    /// </summary>
    public void Frame(float lapDistance, float lapTime)
    {
        if (lapTime < 0f)
        {
            _nowT = -1f;
            _prevTime = -1f;
            return;
        }

        // The timer started again. Before the lap count went up (LMU, a few ticks early): what ran so far is the lap that is
        // ending. Just after it (AMS2 restarts on the same tick, or a tick after the count): only a stray point or two of the
        // old lap's clock, dropped.
        if (_prevTime >= 0f && lapTime < _prevTime - 1f)
        {
            if (_current.Count >= 10) _ended = _current;
            _current = new LapTrace();
            ResetDistance();
            _standingLap = false;   // straight on from the lap before: a flying lap
        }
        // The timer starts after it stood still (out of the pits, off the grid): a fresh lap, from standstill.
        else if (_prevTime < 0f && _current.Count > 0 && lapTime < 5f)
        {
            _current = new LapTrace();
            ResetDistance();
            _standingLap = true;
        }

        float half = _trackLength * 0.5f;
        if (float.IsNaN(_prevRaw))
            _offset = _trackLength > 0f && lapDistance > half && lapTime < 10f ? -_trackLength : 0f;
        else if (_trackLength > 0f)
        {
            if (_prevRaw - lapDistance > half) _offset += _trackLength;
            else if (lapDistance - _prevRaw > half) _offset -= _trackLength;
        }
        _prevRaw = lapDistance;

        float d = lapDistance + _offset;
        if (!float.IsNaN(_nowD) && _current.Count > 0 && d < _nowD - BackwardsTolerance) _current.MarkIrregular();
        _nowD = d;
        _nowT = lapTime;
        _prevTime = lapTime;
        if (d >= _lastSampleD + SampleSpacing)
        {
            _current.Add(d, lapTime);
            _lastSampleD = d;
        }
    }

    /// <summary>
    /// The game counted a lap. <paramref name="complete"/>: the lap was driven live and in full (the caller's checks for a saved
    /// lap); <paramref name="valid"/>: the game did not invalidate it. Only a complete lap can be compared with; only a valid one
    /// can be a best or part of the optimal lap. Call it before that tick's <see cref="Frame"/>.
    /// </summary>
    public void LapCompleted(float lapTime, bool valid, bool complete)
    {
        LapTrace lap;
        if (_ended != null && _current.Count < 20)
        {
            lap = _ended;       // the timer already runs the next lap (a few ticks of it)
            _ended = null;
        }
        else
        {
            lap = _current;     // an older early end never got its count (back to the pits): forgotten
            _ended = null;
            _current = new LapTrace();
            ResetDistance();
            _standingLap = false;   // the next lap starts at speed across the line
        }
        if (!complete || lapTime <= 0f || lap.Count < 10) return;
        if (_trackLength > 0f && lap.EndDistance - lap.StartDistance < _trackLength * 0.9f) return;
        lap.Finish(lapTime, _trackLength);
        if (lap.Irregular) return;

        // A standing start or out-lap is no reference at all: as "last lap" it made the next lap look 8.7 s faster.
        if (!lap.FlyingStart) return;
        LastLap = lap;
        if (!valid) return;
        if (SessionBest == null || lapTime < SessionBest.LapTime) SessionBest = lap;
        if (PersonalBest == null || lapTime < PersonalBest.LapTime) PersonalBest = lap;
        AddToOptimal(lap);
    }

    /// <summary>For LapTrace.FromFrames: the frames fed so far as one finished lap.</summary>
    internal LapTrace? CompleteForTrace(float lapTime)
    {
        var lap = _ended ?? _current;
        if (lapTime <= 0f || lap.Count < 10) return null;
        lap.Finish(lapTime, _trackLength);
        return lap;
    }

    /// <summary>How far ahead (negative) or behind (positive) the running lap is, in seconds; null without a reference or a
    /// running timer.</summary>
    public float? Delta(DeltaMode mode)
    {
        if (_nowT < 0f || float.IsNaN(_nowD) || _standingLap) return null;
        if (mode == DeltaMode.OtherPlayer && OtherPlayer == null)
        {
            // Only the other driver's lap time: your own best lap, slowed down or sped up to it.
            if (OtherPlayerLapTime <= 0f) return null;
            var own = SessionBest ?? PersonalBest;
            if (own != null) return _nowT - own.TimeAt(_nowD) * OtherPlayerLapTime / own.LapTime;
            if (_trackLength <= 0f || _nowD <= 0f) return null;
            return _nowT - OtherPlayerLapTime * Math.Clamp(_nowD / _trackLength, 0f, 1f);
        }
        var reference = Reference(Effective(mode));
        if (reference == null || reference.Count < 10) return null;
        return _nowT - reference.TimeAt(_nowD);
    }

    /// <summary>
    /// The mode the delta is really shown in: the chosen one, or the personal best while the chosen one has no lap yet (the
    /// first laps of a session, before the optimal lap is complete). The HUD shows this mode's tag, so you can see what you
    /// are compared with. The rival is never replaced: a rival delta that silently became your own would mislead.
    /// </summary>
    public DeltaMode Effective(DeltaMode mode)
    {
        if (mode == DeltaMode.OtherPlayer) return mode;
        var own = Reference(mode);
        return own == null || own.Count < 10 ? (PersonalBest != null ? DeltaMode.PersonalBest : mode) : mode;
    }

    public LapTrace? Reference(DeltaMode mode) => mode switch
    {
        DeltaMode.SessionBest => SessionBest,
        DeltaMode.OtherPlayer => OtherPlayer,
        DeltaMode.PersonalBest => PersonalBest,
        DeltaMode.LastLap => LastLap,
        DeltaMode.Optimal => _optimal,
        _ => SessionBest,
    };

    /// <summary>
    /// Every stretch of a valid lap against the best of that stretch so far; the optimal lap is the best stretches one after the
    /// other. The stretches are counted from the line of each lap (its end minus the track length), so laps line up. Inside a
    /// stretch the optimal lap follows the session best's speed (that lap's time through the stretch, scaled to the best one):
    /// a straight line through a 350 m stretch with a hairpin in it would swing the delta by tenths while you drive the same.
    /// </summary>
    private void AddToOptimal(LapTrace lap)
    {
        if (_trackLength < MinSegmentLength * 2) return;
        float segmentLength = Math.Max(MinSegmentLength, _trackLength / SegmentCount);
        float origin = lap.EndDistance - _trackLength;
        if (lap.StartDistance > origin + segmentLength) return;   // the lap does not reach back to the line
        int segments = (int)Math.Ceiling(_trackLength / segmentLength);
        if (_bestSegments == null || _bestSegments.Length != segments)
            _bestSegments = Enumerable.Repeat(float.MaxValue, segments).ToArray();
        for (int k = 0; k < segments; k++)
        {
            float a = origin + k * segmentLength;
            float b = origin + Math.Min((k + 1) * segmentLength, _trackLength);
            float time = lap.TimeAt(b) - lap.TimeAt(a);
            if (time >= (b - a) / MaxSpeed && time < _bestSegments[k]) _bestSegments[k] = time;
        }
        _optimal = ShapeOptimal(segmentLength);
    }

    private LapTrace? ShapeOptimal(float segmentLength)
    {
        var shape = SessionBest;
        if (shape == null || _bestSegments == null || _bestSegments.Any(t => t == float.MaxValue)) return null;
        float origin = shape.EndDistance - _trackLength;
        int segments = _bestSegments.Length;
        var start = new float[segments];
        var scale = new float[segments];
        float sum = 0f;
        for (int k = 0; k < segments; k++)
        {
            float a = origin + k * segmentLength, b = origin + Math.Min((k + 1) * segmentLength, _trackLength);
            float own = shape.TimeAt(b) - shape.TimeAt(a);
            start[k] = sum;
            scale[k] = own > 0f ? _bestSegments[k] / own : 1f;
            sum += _bestSegments[k];
        }

        var optimal = new LapTrace();
        for (float d = origin; d < origin + _trackLength; d += SampleSpacing)
        {
            int k = Math.Clamp((int)((d - origin) / segmentLength), 0, segments - 1);
            float a = origin + k * segmentLength;
            optimal.Add(d, start[k] + (shape.TimeAt(d) - shape.TimeAt(a)) * scale[k]);
        }
        optimal.Add(origin + _trackLength, sum);
        optimal.FinishAt(sum);
        return optimal;
    }
}
