using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The car's health for Carlo, from data the games give that no coach used until 8 October 2026: a puncture or a lost wheel
/// (the tyre flags of AMS2 and LMU), damage per part (aero, engine, suspension and brakes per wheel, 0..1 in AMS2), water and
/// oil running hot, an overheated clutch, and the mandatory pit stop lap of an AMS2 race. Before, Carlo said one general
/// "we have damage" a session, whatever broke, and nothing at all about a flat tyre. RaceRoom since 28 October: aero, engine,
/// gearbox and the suspension as one number, and its mandatory stop window.
///
/// Per frame: <see cref="Update"/>; at a new session: <see cref="Reset"/>; after a pit stop: <see cref="Repaired"/>.
/// </summary>
public sealed class CarHealth
{
    /// <summary>What Carlo should say: the trigger, its values ({0}...) and whether it cuts in at once.</summary>
    public sealed record Call(string Trigger, object[] Args, bool Urgent, string Why);

    /// <summary>Damage settles over a few frames in a crash: the report waits this long after the last change (s).</summary>
    public const double SettleSeconds = 1.5;
    /// <summary>A part counts as damaged from this much (0..1), and badly damaged from <see cref="HeavyDamage"/>.</summary>
    public const float LightDamage = 0.05f;
    public const float HeavyDamage = 0.3f;
    /// <summary>Water above this (°C) for <see cref="HotSeconds"/> is overheating; oil above <see cref="OilHot"/>.</summary>
    public const float WaterHot = 112f;
    public const float OilHot = 140f;
    public const double HotSeconds = 10;
    /// <summary>A hot engine is said again at most this often (s).</summary>
    public const double HotRepeatSeconds = 300;

    private readonly bool[] _flagsSeen = new bool[4];
    private readonly bool[] _punctureSaid = new bool[4];
    private readonly bool[] _wheelLostSaid = new bool[4];
    private readonly float[] _suspensionSaid = new float[4];
    private readonly float[] _brakesSaid = new float[4];
    private float _aeroSaid, _engineSaid, _gearboxSaid, _suspensionCarSaid;
    private PitWindowState _pitWindow;
    private float _lastTotal;
    private double _changedAt = -1;
    private double _hotSince = -1, _hotSaidAt = -1e9;
    private bool _clutchSaid;
    private int _mandatoryNextSaidLap = -1, _mandatoryNowSaidLap = -1;
    private int _pitStops;
    private bool _wasInPit;

    /// <summary>The game gives damage per part on a 0..1 scale (AMS2, RaceRoom; LMU only the aero). Without it, nothing about damage.</summary>
    public bool DamagePerPart { get; set; }

    public void Reset()
    {
        Array.Clear(_flagsSeen); Array.Clear(_punctureSaid); Array.Clear(_wheelLostSaid);
        Array.Clear(_suspensionSaid); Array.Clear(_brakesSaid);
        _aeroSaid = _engineSaid = _gearboxSaid = _suspensionCarSaid = _lastTotal = 0;
        _pitWindow = PitWindowState.None;
        _changedAt = -1; _hotSince = -1; _hotSaidAt = -1e9;
        _clutchSaid = false;
        _mandatoryNextSaidLap = _mandatoryNowSaidLap = -1;
        _pitStops = 0;
        _wasInPit = false;
    }

    /// <summary>Out of a pit stop: repaired, new tyres. What was said starts over from what the car has now.</summary>
    public void Repaired(TelemetryData t)
    {
        Array.Clear(_punctureSaid); Array.Clear(_wheelLostSaid);
        _aeroSaid = t.AeroDamage; _engineSaid = t.EngineDamage;
        _gearboxSaid = t.GearboxDamage; _suspensionCarSaid = t.SuspensionDamageOverall;
        for (int i = 0; i < 4; i++)
        {
            _suspensionSaid[i] = At(t.SuspensionDamage, i);
            _brakesSaid[i] = At(t.BrakeDamage, i);
        }
        _lastTotal = Total(t);
        _changedAt = -1;
    }

    public IEnumerable<Call> Update(TelemetryData t, double now, bool race)
    {
        var calls = new List<Call>();
        bool inPit = t.PitMode != PitMode.None;
        if (inPit && !_wasInPit) _pitStops++;
        _wasInPit = inPit;

        Tyres(t, calls);
        if (DamagePerPart) Damage(t, now, race, calls);
        if (!inPit) Engine(t, now, calls);
        if (t.ClutchOverheated && !_clutchSaid && t.SpeedKph > 5)
        {
            _clutchSaid = true;
            calls.Add(new Call("ch_clutch_hot", Array.Empty<object>(), false, "clutch overheated"));
        }
        if (race) Mandatory(t, calls);
        return calls;
    }

    private void Tyres(TelemetryData t, List<Call> calls)
    {
        if (t.TyreFlags is not { Length: >= 4 } flags) return;
        for (int i = 0; i < 4; i++)
        {
            bool attached = (flags[i] & (uint)TyreFlags.Attached) != 0;
            bool inflated = (flags[i] & (uint)TyreFlags.Inflated) != 0;
            // A game that does not fill the flags leaves them 0: only a wheel once seen attached and inflated counts.
            if (attached && inflated) { _flagsSeen[i] = true; continue; }
            if (!_flagsSeen[i]) continue;
            if (!attached && !_wheelLostSaid[i])
            {
                _wheelLostSaid[i] = true;
                calls.Add(new Call("ch_wheel_lost", new object[] { Wheel(i) }, true, $"wheel {i} detached"));
            }
            else if (attached && !inflated && !_punctureSaid[i])
            {
                _punctureSaid[i] = true;
                calls.Add(new Call("ch_puncture", new object[] { Wheel(i) }, true, $"tyre {i} deflated"));
            }
        }
    }

    /// <summary>
    /// After a hit has settled: the part that got the most new damage, light or heavy, and for heavy damage whether to pit.
    /// A part is named again only when it got clearly worse than when it was last named.
    /// </summary>
    private void Damage(TelemetryData t, double now, bool race, List<Call> calls)
    {
        float total = Total(t);
        if (total > _lastTotal + 0.005f) _changedAt = now;
        _lastTotal = total;
        if (_changedAt < 0 || now - _changedAt < SettleSeconds) return;
        _changedAt = -1;

        // Each candidate: (new damage since last said, current level, trigger, wheel or -1). RaceRoom gives the suspension as one
        // number for the car ("suspension_car", said without a corner) and the gearbox, which no other game gives.
        var parts = new List<(float Gain, float Level, string Part, int Wheel)>
        {
            (t.AeroDamage - _aeroSaid, t.AeroDamage, "aero", -1),
            (t.EngineDamage - _engineSaid, t.EngineDamage, "engine", -1),
            (t.GearboxDamage - _gearboxSaid, t.GearboxDamage, "gearbox", -1),
            (t.SuspensionDamageOverall - _suspensionCarSaid, t.SuspensionDamageOverall, "suspension_car", -1),
        };
        for (int i = 0; i < 4; i++)
        {
            parts.Add((At(t.SuspensionDamage, i) - _suspensionSaid[i], At(t.SuspensionDamage, i), "suspension", i));
            parts.Add((At(t.BrakeDamage, i) - _brakesSaid[i], At(t.BrakeDamage, i), "brakes", i));
        }
        // Suspension and engine weigh more than the same number on the bodywork: they change how the car drives or lasts.
        var worst = parts.Where(p => p.Gain >= LightDamage && p.Level >= LightDamage)
                         .OrderByDescending(p => p.Gain * (p.Part is "suspension" or "suspension_car" or "engine" or "gearbox" ? 1.5f : 1f))
                         .FirstOrDefault();
        if (worst.Part == null) return;

        bool heavy = worst.Level >= HeavyDamage;
        string trigger = $"ch_damage_{worst.Part}_{(heavy ? "heavy" : "light")}";
        object[] args = worst.Wheel >= 0 ? new object[] { Wheel(worst.Wheel) } : Array.Empty<object>();
        calls.Add(new Call(trigger, args, heavy, $"{worst.Part}{(worst.Wheel >= 0 ? " " + worst.Wheel : "")} {worst.Level:F2} (+{worst.Gain:F2})"));
        if (heavy && worst.Part is "suspension" or "suspension_car" or "engine" or "gearbox" or "aero")
            calls.Add(new Call(race ? "ch_damage_box" : "ch_damage_box_practice", Array.Empty<object>(), false, "heavy damage"));

        // Everything is now "said" at its current level: one report per hit, not one per part.
        _aeroSaid = Math.Max(_aeroSaid, t.AeroDamage);
        _engineSaid = Math.Max(_engineSaid, t.EngineDamage);
        _gearboxSaid = Math.Max(_gearboxSaid, t.GearboxDamage);
        _suspensionCarSaid = Math.Max(_suspensionCarSaid, t.SuspensionDamageOverall);
        for (int i = 0; i < 4; i++)
        {
            _suspensionSaid[i] = Math.Max(_suspensionSaid[i], At(t.SuspensionDamage, i));
            _brakesSaid[i] = Math.Max(_brakesSaid[i], At(t.BrakeDamage, i));
        }
    }

    private void Engine(TelemetryData t, double now, List<Call> calls)
    {
        bool waterHot = t.WaterTemp >= WaterHot && t.WaterTemp < 200f;   // 200+: a game that gives Kelvin or nonsense
        bool oilHot = t.OilTemp >= OilHot && t.OilTemp < 250f;
        if (!waterHot && !oilHot) { _hotSince = -1; return; }
        if (_hotSince < 0) _hotSince = now;
        if (now - _hotSince < HotSeconds || now - _hotSaidAt < HotRepeatSeconds) return;
        _hotSaidAt = now;
        calls.Add(waterHot
            ? new Call("ch_water_hot", new object[] { (int)MathF.Round(t.WaterTemp) }, false, $"water {t.WaterTemp:F0}")
            : new Call("ch_oil_hot", new object[] { (int)MathF.Round(t.OilTemp) }, false, $"oil {t.OilTemp:F0}"));
    }

    /// <summary>
    /// AMS2's mandatory stop (mEnforcedPitStopLap: the lap of the compulsory stop, 0 or -1 when there is none): a lap before
    /// and on the lap itself, unless the driver has already been in the pits this race. RaceRoom gives a window instead: the
    /// reader sets its last lap as that lap (in a race by laps), and its opening is said here, in a race by time too.
    /// </summary>
    private void Mandatory(TelemetryData t, List<Call> calls)
    {
        var window = t.PitWindow;
        if (window != _pitWindow)
        {
            // Only a change from closed: joining with the window already open is not the moment it opened
            if (window == PitWindowState.Open && _pitWindow == PitWindowState.Closed)
                calls.Add(new Call("ch_pit_window_open", Array.Empty<object>(), false,
                    $"pit window open, {t.PitWindowStart}-{t.PitWindowEnd} {(t.PitWindowInMinutes ? "min" : "laps")}"));
            _pitWindow = window;
        }

        int lap = t.EnforcedPitStopLap;
        // A game with a window says itself when the stop is made (a drive-through is no mandatory stop)
        if (lap <= 0 || _pitStops > 0 && t.PitWindow == PitWindowState.None) return;
        // Making it now, or made: RaceRoom's EnforcedPitStopLap is the last lap of the window, and "mandatory stop next lap,
        // lap 8" came while the car stood in its box for that stop (Imola, 28 Oct 2026)
        if (t.PitMode != PitMode.None || t.PitWindow is PitWindowState.Stopping or PitWindowState.Done) return;
        int current = t.LapsCompleted + 1;
        if (current == lap - 1 && _mandatoryNextSaidLap != lap)
        {
            _mandatoryNextSaidLap = lap;
            calls.Add(new Call("ch_mandatory_next", new object[] { lap }, false, $"mandatory stop lap {lap}"));
        }
        else if (current == lap && _mandatoryNowSaidLap != lap)
        {
            _mandatoryNowSaidLap = lap;
            calls.Add(new Call("ch_mandatory_now", new object[] { lap }, true, $"mandatory stop lap {lap}"));
        }
    }

    private static float At(float[]? a, int i) => a != null && a.Length > i ? a[i] : 0f;

    private static float Total(TelemetryData t)
    {
        float sum = t.AeroDamage + t.EngineDamage + t.GearboxDamage + t.SuspensionDamageOverall;
        for (int i = 0; i < 4; i++) sum += At(t.SuspensionDamage, i) + At(t.BrakeDamage, i);
        return sum;
    }

    /// <summary>The wheel as its key: the app says it in the coach's language (speech.tyre_fl ...).</summary>
    public static WheelRef Wheel(int i) => new(i);

    public readonly record struct WheelRef(int Index)
    {
        public string Key => "speech.tyre_" + Index switch { 0 => "fl", 1 => "fr", 2 => "rl", _ => "rr" };
    }
}
