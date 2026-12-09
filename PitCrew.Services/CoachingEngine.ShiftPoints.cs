using System.Globalization;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// Where to shift up in this car (11 November 2026): the engine's measured power curve (<see cref="CarPower"/>, from the
/// night's car_power.py) and the gear ratios as this session shows them (<see cref="DrivenRatios"/>: engine speed over road
/// speed per gear, so another final drive or other ratios in the setup are followed).
///  - The HUD's gear box flashes at the shift point of the gear when that lies before the limiter (<see cref="UpshiftRpm"/>);
///    it used to flash at 97% of the maximum engine speed for every car, and still does for a gear that goes to the limiter.
///  - Carlo answers "when do I shift?" (TalkBackAsk.ShiftPoints).
///  - Once a session, in practice, qualifying and time trial, Carlo says so when the driver holds the gears clearly too long
///    or shifts clearly too early (<see cref="ShiftAdvice"/>, judged in power given away, not in rpm).
/// Not on a rally stage, in drift or in the destruction mode. sync.log says what was found ("Awareness" lines).
/// </summary>
public partial class CoachingEngine
{
    /// <summary>The measured engine of this session's car, or null when it has none good enough to speak of.</summary>
    public CarPower? CarPower { get; private set; }

    private readonly DrivenRatios _gearRatios = new();
    private readonly ShiftWatch _shiftWatch = new();
    private bool _shiftAdviceSaid;
    private int _shiftLap = -1;
    private float _shiftPublishedAt = float.NegativeInfinity;
    /// <summary>For the HUD, which reads from another thread: per gear the engine speed to shift at, NaN where there is none.</summary>
    private volatile float[] _hudShiftRpm = Array.Empty<float>();
    private const int HudGears = 12;

    /// <summary>From AdoptCarLimit (session start).</summary>
    private void AdoptCarPower(TelemetryData t, string? gameName)
    {
        _gearRatios.Reset();
        _shiftWatch.Reset();
        _shiftAdviceSaid = false;
        _shiftLap = -1;
        _shiftPublishedAt = float.NegativeInfinity;
        _hudShiftRpm = Array.Empty<float>();
        var power = RallyMode || DriftMode || DestructionMode ? null : CarLimits.Power(gameName, t.CarName);
        CarPower = power is { Confidence: >= LimitConfidence.Medium } ? power : null;
        if (CarPower is not { } p)
        {
            OnAwareness?.Invoke($"Engine: none for {gameName} / {t.CarName}" + (power != null ? $" (measured, but only {power.Confidence})" : ""));
            return;
        }
        PublishShiftPoints();
        OnAwareness?.Invoke($"Engine: {p}; shift with the usual ratios: {ShiftText()}");
    }

    /// <summary>What the next gear drops the engine speed to: from this session's own ratios once both gears were driven, else the night's.</summary>
    private float? ShiftRatio(int gear)
    {
        if (_gearRatios.Of(gear) is { } here && _gearRatios.Of(gear + 1) is { } next && here > 0) return next / here;
        if (CarPower is { } p && p.Gears.TryGetValue(gear, out float k0) && p.Gears.TryGetValue(gear + 1, out float k1) && k0 > 0) return k1 / k0;
        return null;
    }

    /// <summary>Per gear that has a next gear: the engine speed to shift at, or null for "to the limiter".</summary>
    private List<(int Gear, float? Rpm)> ShiftPointsNow()
    {
        var points = new List<(int, float?)>();
        if (CarPower is not { } p) return points;
        for (int gear = 2; gear < HudGears; gear++)
            if (ShiftRatio(gear) is { } ratio) points.Add((gear, p.ShiftRpm(ratio)));
        return points;
    }

    private string ShiftText()
    {
        var points = ShiftPointsNow();
        return points.Count == 0 ? "no ratios yet"
            : string.Join(", ", points.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Gear}>{x.Gear + 1} {(x.Rpm is { } r ? r.ToString("0") : "limiter")}")));
    }

    private void PublishShiftPoints()
    {
        var table = new float[HudGears];
        Array.Fill(table, float.NaN);
        foreach (var (gear, rpm) in ShiftPointsNow())
            if (rpm is { } r) table[gear] = r;
        _hudShiftRpm = table;
    }

    /// <summary>
    /// For the HUD: the engine speed at which this gear is best left, or null when the car's engine is not known or this gear
    /// goes to the limiter (the HUD then keeps its own rule, just under the maximum). Safe to call from any thread.
    /// </summary>
    public float? UpshiftRpm(int gear)
    {
        var table = _hudShiftRpm;
        return gear >= 0 && gear < table.Length && !float.IsNaN(table[gear]) ? table[gear] : null;
    }

    /// <summary>Every telemetry frame (AnalyzeTelemetry).</summary>
    private void UpdateShiftPoints(TelemetryData t)
    {
        if (CarPower == null || t.GameState != GameState.IngamePlaying) return;
        float now = EngineerNow;
        _gearRatios.Add(t.Gear, t.RPM, t.Speed, t.Throttle, t.Brake);
        _shiftWatch.Add(now, t.Gear, t.RPM, t.Speed, t.Throttle, t.Brake);
        if (now - _shiftPublishedAt >= 2f || now < _shiftPublishedAt)
        {
            _shiftPublishedAt = now;
            PublishShiftPoints();
        }
        if (t.LapsCompleted == _shiftLap) return;
        bool first = _shiftLap < 0;
        _shiftLap = t.LapsCompleted;
        if (!first) SayShiftAdvice(t);
    }

    private void SayShiftAdvice(TelemetryData t)
    {
        if (_shiftAdviceSaid || CarPower is not { } p || !CarloEnabled) return;
        if (t.SessionState is not (SessionState.Practice or SessionState.Test or SessionState.Qualify or SessionState.TimeAttack)) return;
        var verdict = ShiftAdvice.Judge(p, ShiftRatio, _shiftWatch.Shifts, t.MaxRPM);
        if (verdict.Kind == ShiftVerdictKind.None) return;
        _shiftAdviceSaid = true;
        int best = ShiftPlan.Hundred(verdict.BestRpm), driven = ShiftPlan.Hundred(verdict.DrivenRpm);
        OnAwareness?.Invoke(string.Create(CultureInfo.InvariantCulture,
            $"Carlo shift advice: {verdict.Kind} out of gear {verdict.Gear}: best {verdict.BestRpm:0}, driven {verdict.DrivenRpm:0} over {verdict.Shifts} shifts, {verdict.Cost * 100:0}% of the power given away at the shift"));
        if (best == driven) return;
        EnqueueCarlo(new CoachMessage { Topic = "shift", Priority = 1, MaxDelay = 45f }
            .Add(verdict.Kind == ShiftVerdictKind.Late ? "ce_shift_late" : "ce_shift_early", best, driven));
    }

    /// <summary>For Carlo's answer to "when do I shift?" (TalkBack.Chat).</summary>
    private void FillShiftFacts(TalkBackFacts f)
    {
        if (CarPower == null) return;
        f.Shift = ShiftPlan.From(ShiftPointsNow());
    }
}
