using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Carlo: the car bottoming out, lap after lap. A lap counts when the car runs with a wheel under
/// <see cref="BottomCm"/> of ride height on <see cref="BottomShare"/> or more of its frames at speed; two such laps in a
/// row, and Carlo says so once in the session ("suspension_bottoming": raise the ride height).
///
/// A single frame near zero is a kerb or a bump (Sebring, 15 October: 0.1 % of the time, the right rear touched 0 once):
/// that is not it. The check was in the app since March but never called (removed 17 October), and it would have spoken
/// on the first kerb. Ride height is in cm as the readers store it (AMS2 gives cm, the LMU reader converts). Pure, one
/// frame at a time, replayable.
/// </summary>
public sealed class BottomingWatch
{
    public const float BottomCm = 0.5f;          // 5 mm
    public const float BottomShare = 0.03f;      // 3 % of the frames at speed
    public const float MinSpeed = 22f;           // m/s, 80 km/h
    public const int LapsInARow = 2;

    private int _lap = -1;
    private int _atSpeed, _bottomed, _badLaps;
    private bool _said;

    /// <summary>The share of frames at speed bottomed out in the last finished lap (for the log).</summary>
    public float LastLapShare { get; private set; }

    public void Reset()
    {
        _lap = -1;
        _atSpeed = _bottomed = _badLaps = 0;
        _said = false;
        LastLapShare = 0;
    }

    /// <summary>True on the frame Carlo should say it (once a session).</summary>
    public bool Update(TelemetryData t)
    {
        if (_said || t.RideHeight is not { Length: 4 } rh) return false;
        if (t.PitMode != PitMode.None) { _atSpeed = _bottomed = 0; return false; }
        // A game that gives no ride height (all zero) or something else than cm: nothing to judge
        if (rh.All(h => h == 0) || rh.Any(h => h > 50)) return false;

        if (t.LapsCompleted != _lap)
        {
            bool finished = _lap >= 0 && t.LapsCompleted == _lap + 1 && _atSpeed > 100;
            if (finished)
            {
                LastLapShare = (float)_bottomed / _atSpeed;
                _badLaps = LastLapShare >= BottomShare ? _badLaps + 1 : 0;
            }
            _lap = t.LapsCompleted;
            _atSpeed = _bottomed = 0;
            if (_badLaps >= LapsInARow)
            {
                _said = true;
                return true;
            }
        }
        if (t.Speed < MinSpeed) return false;
        _atSpeed++;
        if (rh.Any(h => h < BottomCm)) _bottomed++;
        return false;
    }
}

/// <summary>
/// Jack: not driving to the wet. In the rain (<see cref="MinRain"/>) a lap counts against the driver with
/// <see cref="LockupsPerLap"/> or more lock-ups, or a spin or an off; two such laps within three, and Jack says it once in
/// the session ("wet_adaptation": brake earlier and lighter, smooth inputs).
///
/// A lock-up is an event, not a frame: a wheel nearly stopped under braking at speed (under 30 % of the fastest wheel),
/// or the ABS working hard (on and the brake past 80 %), counted once until the brakes are released.
/// The old check (in the app since March, never called) counted frames, so one long lock-up was thirty. Pure, one frame at
/// a time, replayable.
/// </summary>
public sealed class WetAdaptationWatch
{
    public const float MinRain = 0.1f;
    public const int LockupsPerLap = 4;
    public const float MinSpeed = 15f;           // m/s

    private int _lap = -1;
    private int _lockups;
    private bool _incident;
    private bool _inLockup, _inIncident;
    private readonly Queue<bool> _recentLaps = new();
    private bool _said;

    /// <summary>What the last finished lap had (for the log).</summary>
    public string LastLap { get; private set; } = "";

    public void Reset()
    {
        _lap = -1;
        _lockups = 0;
        _incident = _inLockup = _inIncident = false;
        _recentLaps.Clear();
        _said = false;
        LastLap = "";
    }

    public bool Update(TelemetryData t)
    {
        if (_said) return false;
        if (t.LapsCompleted != _lap)
        {
            if (_lap >= 0 && t.LapsCompleted == _lap + 1)
            {
                bool bad = _lockups >= LockupsPerLap || _incident;
                LastLap = $"lap {_lap + 1}: {_lockups} lock-ups{(_incident ? ", spin or off" : "")}";
                _recentLaps.Enqueue(bad);
                while (_recentLaps.Count > 3) _recentLaps.Dequeue();
            }
            _lap = t.LapsCompleted;
            _lockups = 0;
            _incident = false;
            if (_recentLaps.Count(b => b) >= 2)
            {
                _said = true;
                return true;
            }
        }
        if (t.RainDensity < MinRain || t.PitMode != PitMode.None) return false;

        // Spins and offs as RaceAwareness sees them
        bool incident = RaceAwareness.IsSpinning(t) || RaceAwareness.IsOff(t);
        if (incident && !_inIncident) _incident = true;
        _inIncident = incident;

        bool braking = t.Brake > 0.5f && t.Speed > MinSpeed;
        bool locked = braking && (t.ABSActive && t.Brake > 0.8f || WheelLocked(t.TyreRPS));
        if (locked && !_inLockup) _lockups++;
        if (!braking) _inLockup = false;
        else if (locked) _inLockup = true;
        return false;
    }

    /// <summary>One wheel turning at less than 30 % of the fastest one: locked or locking (recorded GT3 races with ABS: never below 89 %).</summary>
    private static bool WheelLocked(float[]? rps)
    {
        if (rps is not { Length: 4 }) return false;
        float fastest = rps.Max(MathF.Abs);
        if (fastest < 5f) return false;
        return rps.Any(r => MathF.Abs(r) < fastest * 0.3f);
    }
}

/// <summary>
/// Carlo: a Hypercar in Le Mans Ultimate that keeps locking its front wheels. Hypercars have no ABS, so the ABS-based lock-up
/// check never sees them; here a lock-up is a front wheel turning at less than <see cref="FrontShare"/> of the fastest rear
/// under braking at speed (front and rear tyres share one diameter, 710 mm, in both LMH and LMDh). A lap counts with
/// <see cref="LockupsPerLap"/> or more; two such laps within three and Carlo says it once in the session
/// ("brake_bias_front_lockup": bias a click or two rearward, or less brake migration). The research behind it:
/// Docs/research/web-tips.md, Le Mans Ultimate.
///
/// Rears locking as well is not this (no fast rear to compare with). Not counted: cold fronts (core under
/// <see cref="ColdFrontC"/>: more bias forward is the cold-tyre advice, the opposite), the rain (the wet watch is about
/// technique) and the pit lane. Pure, one frame at a time, replayable.
/// </summary>
public sealed class HypercarLockupWatch
{
    public const float FrontShare = 0.7f;
    public const int LockupsPerLap = 2;
    public const float MinSpeed = 20f;           // m/s, 72 km/h
    public const float MinBrake = 0.3f;
    public const float ColdFrontC = 70f;
    public const float MaxRain = 0.1f;

    private bool _active;
    private int _lap = -1;
    private int _lockups, _regenLockups;
    private bool _inLockup;
    private readonly Queue<bool> _recentLaps = new();
    private bool _said;

    /// <summary>What the last finished lap had (for the log): the lock-ups, and how many came while the hybrid regenerated.
    /// On a Hypercar with the motor on the front axle the regen brakes the fronts too; tools/lockup-regen holds that against
    /// the share of all braking in regen, before Carlo says anything about it.</summary>
    public string LastLap { get; private set; } = "";

    /// <summary>The front brake bias in percent when Carlo speaks (the game gives the rear share).</summary>
    public float FrontBiasPercent { get; private set; }

    /// <summary>The brake migration when Carlo speaks, 0 to 2.5; -1 when the game gives none (a replay from before it was
    /// recorded). Above 0 he names it with the bias: it moves the bias forward at full pedal, where the fronts lock.</summary>
    public float Migration { get; private set; } = -1f;

    /// <summary>Only a Hypercar in Le Mans Ultimate is watched.</summary>
    public static bool Applies(string game, string carClass)
    {
        var c = (carClass ?? "").ToUpperInvariant();
        return SetupCatalog.IsLmu(game ?? "") && (c.Contains("HYPER") || c.Contains("LMH") || c.Contains("LMDH"));
    }

    public void Reset(string game, string carClass)
    {
        _active = Applies(game, carClass);
        _lap = -1;
        _lockups = _regenLockups = 0;
        _inLockup = false;
        _recentLaps.Clear();
        _said = false;
        LastLap = "";
        FrontBiasPercent = 0;
        Migration = -1f;
    }

    /// <summary>True on the frame Carlo should say it (once a session).</summary>
    public bool Update(TelemetryData t)
    {
        if (!_active || _said) return false;
        if (t.LapsCompleted != _lap)
        {
            if (_lap >= 0 && t.LapsCompleted == _lap + 1)
            {
                LastLap = $"lap {_lap + 1}: {_lockups} front lock-ups, {_regenLockups} in regen";
                _recentLaps.Enqueue(_lockups >= LockupsPerLap);
                while (_recentLaps.Count > 3) _recentLaps.Dequeue();
            }
            _lap = t.LapsCompleted;
            _lockups = _regenLockups = 0;
            if (_recentLaps.Count(b => b) >= 2)
            {
                _said = true;
                FrontBiasPercent = t.BrakeBias is > 0 and < 1 ? (1 - t.BrakeBias) * 100 : 0;
                Migration = t.BrakeMigration;
                return true;
            }
        }
        var (braking, locked) = Look(t);
        if (!braking) { _inLockup = false; return false; }
        if (locked && !_inLockup)
        {
            _lockups++;
            if (t.ElectricMotorState == Regenerating) _regenLockups++;
            _inLockup = true;
        }
        return false;
    }

    /// <summary>TelemetryData.ElectricMotorState while the hybrid regenerates.</summary>
    public const int Regenerating = 3;

    /// <summary>The frame as the watch sees it: braking hard at speed, out of the pits and dry; and a front wheel locked
    /// in it on warm fronts. One lock-up runs over several frames: count where it starts.</summary>
    public static (bool Braking, bool Locked) Look(TelemetryData t)
    {
        if (t.PitMode != PitMode.None || t.RainDensity >= MaxRain) return (false, false);
        if (!(t.Brake > MinBrake && t.Speed > MinSpeed)) return (false, false);
        bool warm = t.TyreTemp is { Length: 4 } temp && (temp[0] + temp[1]) / 2 >= ColdFrontC;
        return (true, warm && FrontLocked(t.TyreRPS));
    }

    /// <summary>A front wheel under <see cref="FrontShare"/> of the fastest rear, the rears still turning.</summary>
    private static bool FrontLocked(float[]? rps)
    {
        if (rps is not { Length: 4 }) return false;
        float rear = MathF.Max(MathF.Abs(rps[2]), MathF.Abs(rps[3]));
        if (rear < 5f) return false;
        return MathF.Min(MathF.Abs(rps[0]), MathF.Abs(rps[1])) < rear * FrontShare;
    }
}

/// <summary>
/// Carlo: a hybrid in Le Mans Ultimate that arrives at its braking zones with a full battery. Full, the motor can't
/// regenerate, so the braking loses that help and the energy that could have been harvested is gone; the fix is to
/// deploy more (a stronger motor map). A braking zone is one brake application past <see cref="MinBrake"/> at speed; it
/// counts as full when the battery is at <see cref="FullAt"/> or more as it starts. A lap counts with
/// <see cref="FullZonesPerLap"/> or more full zones and at least half of its zones full; two such laps in a row and Carlo
/// says it once in the session ("hybrid_battery_full"). Research: Docs/research/web-tips.md, Le Mans Ultimate.
///
/// Only cars with a hybrid motor (the game gives its state; LMP2, LMP3 and GT3 have none). The pit lane doesn't count.
/// Pure, one frame at a time, replayable.
/// </summary>
public sealed class BatteryFullWatch
{
    public const float FullAt = 0.97f;
    public const int FullZonesPerLap = 3;
    public const float MinBrake = 0.5f;
    public const float MinSpeed = 30f;           // m/s, 108 km/h
    public const int LapsInARow = 2;

    private bool _active;
    private int _lap = -1;
    private int _zones, _fullZones, _badLaps;
    private bool _inZone;
    private bool _said;

    /// <summary>The last finished lap: braking zones in all and with a full battery (for the log and the line).</summary>
    public int LastLapZones { get; private set; }
    public int LastLapFullZones { get; private set; }
    /// <summary>The motor map when Carlo speaks, as the car shows it; -1 when the game gives none (a replay from before it
    /// was recorded). He names it: a map that deploys more empties the battery on the straights.</summary>
    public int MotorMap { get; private set; } = -1;

    public void Reset(string game)
    {
        _active = SetupCatalog.IsLmu(game ?? "");
        _lap = -1;
        _zones = _fullZones = _badLaps = 0;
        _inZone = false;
        _said = false;
        LastLapZones = LastLapFullZones = 0;
        MotorMap = -1;
    }

    /// <summary>True on the frame Carlo should say it (once a session).</summary>
    public bool Update(TelemetryData t)
    {
        if (!_active || _said) return false;
        if (t.LapsCompleted != _lap)
        {
            if (_lap >= 0 && t.LapsCompleted == _lap + 1)
            {
                LastLapZones = _zones;
                LastLapFullZones = _fullZones;
                bool full = _fullZones >= FullZonesPerLap && _fullZones * 2 >= _zones;
                _badLaps = full ? _badLaps + 1 : 0;
            }
            _lap = t.LapsCompleted;
            _zones = _fullZones = 0;
            if (_badLaps >= LapsInARow)
            {
                _said = true;
                MotorMap = t.MotorMap;
                return true;
            }
        }
        if (t.ElectricMotorState == 0 || t.BatteryCharge < 0) return false;
        if (t.PitMode != PitMode.None) { _zones = _fullZones = 0; _inZone = false; return false; }

        bool braking = t.Brake > MinBrake && t.Speed > MinSpeed;
        if (braking && !_inZone)
        {
            _zones++;
            if (t.BatteryCharge >= FullAt) _fullZones++;
        }
        _inZone = braking || (_inZone && t.Brake > 0.1f);
        return false;
    }
}
