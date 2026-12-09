using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// From the drive at Laguna Seca (2 October, Porsche 963): Carlo on an axle that runs hot, Jack on passing traffic well.
///
/// The rears ran at 105-108 degrees (core 103-107), 7-8 above the fronts, and the car spun on them; Carlo's only driving-time
/// tyre warning was a single tyre over 125, and his setup advice wanted 10 degrees between the axles. Now he says it when one
/// axle stays at 102 or more and 5 above the other for 30 s, what it does to the car, and the setup step for it. "Hot" is the
/// tyre's own when the game gives its window (TyreWindow.AxleHot, RaceRoom since 28 October 2026).
///
/// In practice and qualifying traffic blocked nearly every corner, and Jack said nothing; now a clean pass of a car that was
/// close in front gets a word (in a race only another class: a car of your own class is a place, RaceTactics says that).
/// </summary>
public partial class CoachingEngine
{
    private const float AxleHotGap = 5f;
    private const double AxleHotSeconds = 30;

    private float _axleFront, _axleRear;          // smoothed core temperature per axle
    private DateTime _axleHotSince = DateTime.MinValue;
    private bool _axleHotWarned;

    /// <summary>Every tick (also when someone else has the air): the smoothed axle temperatures and how long one has run hot.</summary>
    private void TrackAxleHeat(TelemetryData t)
    {
        if (RallyMode || t.TyreTemp == null || t.TyreTemp.Length < 4 || t.PitMode != PitMode.None)
        {
            _axleHotSince = DateTime.MinValue;
            if (t.PitMode != PitMode.None) _axleHotWarned = false;   // a stop: fresh tyres or a new setup
            return;
        }
        float front = (t.TyreTemp[0] + t.TyreTemp[1]) / 2f, rear = (t.TyreTemp[2] + t.TyreTemp[3]) / 2f;
        if (front <= 0 || rear <= 0) return;   // the game gives no tyre temperatures
        _axleFront = _axleFront < 1f ? front : _axleFront * 0.98f + front * 0.02f;
        _axleRear = _axleRear < 1f ? rear : _axleRear * 0.98f + rear * 0.02f;

        bool hot = AxleHot(out _);
        if (!hot)
        {
            _axleHotSince = DateTime.MinValue;
            if (Math.Max(_axleFront, _axleRear) < _tyreWindow.AxleCool) _axleHotWarned = false;
            return;
        }
        if (_axleHotSince == DateTime.MinValue) _axleHotSince = DateTime.Now;
    }

    private bool AxleHot(out bool rear)
    {
        rear = _axleRear >= _tyreWindow.AxleHot && _axleRear - _axleFront >= AxleHotGap;
        bool front = _axleFront >= _tyreWindow.AxleHot && _axleFront - _axleRear >= AxleHotGap;
        return rear || front;
    }

    /// <summary>Carlo, in his tyre check: the hot axle, what it does, and (when the car has one) the anti-roll bar step.</summary>
    private bool CheckAxleHeat()
    {
        if (!CarloEnabled || _axleHotWarned || _axleHotSince == DateTime.MinValue) return false;
        if ((DateTime.Now - _axleHotSince).TotalSeconds < AxleHotSeconds || !AxleHot(out bool rear)) return false;

        string axle = rear ? "rear" : "front";
        string trigger = $"tyres_{axle}_hot";
        if (!CanSpeak(trigger)) return false;
        var msg = _responseManager.GetRandomResponse("Carlo", trigger);
        if (string.IsNullOrEmpty(msg)) return false;

        float hot = rear ? _axleRear : _axleFront;
        string line = SafeFormat(msg, (int)Math.Round(hot), (int)Math.Round(Math.Abs(_axleRear - _axleFront))) ?? msg;
        // What to change, in the same line (a follow-up waits out Carlo's 12 s): a click softer on the hot axle
        string when = _sessionType == SessionState.Race ? "next_session" : "next_stop";
        if (_engineer?.Car?.Has(SetupParam.AntiRollBar) == true
            && _responseManager.GetRandomResponse("Carlo", $"tyres_{axle}_setup_{when}") is { Length: > 0 } setup)
            line += " " + setup;
        if (!Speak(line, "Carlo", trigger)) return false;
        _axleHotWarned = true;
        _lastTyreWarning = DateTime.Now;
        return true;
    }

    // ── Jack: passing traffic ───────────────────────────────────────────────

    private readonly TrafficPassWatch _trafficPasses = new();
    private DateTime _lastTrafficPraise = DateTime.MinValue;
    private DateTime _lastOwnMoment = DateTime.MinValue;
    private const double TrafficPraiseEvery = 180;
    /// <summary>Each praise doubles the wait for the next one, up to this: twelve "you waited behind X, well done" in one hour on
    /// a busy server (Laguna Seca practice, 21 October) stopped meaning anything.</summary>
    private const double TrafficPraiseMaxEvery = 900;
    private int _trafficPraiseCount;
    /// <summary>"Patience, then decision" is about a car you were stuck behind; a car you drove straight past is no story.</summary>
    private const double TrafficHeldSeconds = 8;

    private void UpdateTrafficPraise(TelemetryData t)
    {
        if (RallyMode || DriftMode || GhostsOnly(t)) return;
        // Off, spinning or in contact just now: through the traffic, but not cleanly
        if (RaceAwareness.IsOff(t) || RaceAwareness.IsSpinning(t) || t.LastCollisionMagnitude > 5 && t.LastCollisionMagnitude != _lastCollisionMagnitude)
            _lastOwnMoment = DateTime.Now;

        double now = CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds;
        var passed = _trafficPasses.Update(t, now, p => IsPlayer(p, t));
        if (passed == null || !JackEnabled) return;
        if (t.SessionState == SessionState.Race && !string.IsNullOrEmpty(t.CarClass) && passed.CarClass == t.CarClass) return;
        if ((DateTime.Now - _lastOwnMoment).TotalSeconds < 20) return;
        if (_trafficPasses.LastHeldSeconds < TrafficHeldSeconds) return;
        double wait = Math.Min(TrafficPraiseMaxEvery, TrafficPraiseEvery * Math.Pow(2, Math.Max(0, _trafficPraiseCount - 1)));
        if ((DateTime.Now - _lastTrafficPraise).TotalSeconds < wait || !CanSpeak("traffic_passed")) return;
        // Who it was: "That's how you deal with traffic" alone left the driver guessing what it was about (voice note, 9 Oct).
        var msg = _responseManager.GetRandomResponse("Jack", "traffic_passed");
        if (string.IsNullOrEmpty(msg)) return;
        string line = SafeFormat(msg, PitCrewSharp.Core.Coaching.DriverNames.Surname(passed.Name)) ?? msg;
        if (Speak(line, "Jack", "traffic_passed"))
        {
            _lastTrafficPraise = DateTime.Now;
            _trafficPraiseCount++;
        }
    }

    /// <summary>A new session: the axles and the passes start over.</summary>
    private void ResetHeatAndTraffic()
    {
        _axleFront = _axleRear = 0;
        _axleHotSince = DateTime.MinValue;
        _axleHotWarned = false;
        _trafficPasses.Reset();
        _lastTrafficPraise = DateTime.MinValue;
        _trafficPraiseCount = 0;
    }
}
