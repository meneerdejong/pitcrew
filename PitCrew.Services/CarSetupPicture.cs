using System;
using System.Collections.Generic;
using System.Linq;

namespace PitCrewSharp.Services;

/// <summary>
/// What Carlo's drawing of the car shows for one session: the setup the game reported (pressures, wings, ride heights,
/// brake bias, TC and ABS) next to what the car did with it (tyre temperatures across the tread, wear, brake temperatures,
/// ride height on the move and bottoming), and the settings Carlo would change. A value the game did not give stays NaN
/// and is left out of the drawing: a zero there read as a setting (15 November 2026: ACC gives no wings or ride heights).
/// </summary>
public sealed class CarSetupPicture
{
    /// <summary>Front left, front right, rear left, rear right.</summary>
    public CarSetupWheel[] Wheels { get; } = { new(), new(), new(), new() };

    public float BrakeBias { get; set; } = float.NaN;
    public float WingFront { get; set; } = float.NaN;
    public float WingRear { get; set; } = float.NaN;
    /// <summary>The setup's ride heights, per axle (mm).</summary>
    public float SetupRideFrontMm { get; set; } = float.NaN;
    public float SetupRideRearMm { get; set; } = float.NaN;
    /// <summary>Ride height on the move above 30 km/h, per axle (mm): the average and the lowest.</summary>
    public float RideFrontMm { get; set; } = float.NaN;
    public float RideRearMm { get; set; } = float.NaN;
    public float RideFrontMinMm { get; set; } = float.NaN;
    public float RideRearMinMm { get; set; } = float.NaN;
    /// <summary>Share of the time a corner of the car was under 5 mm (%).</summary>
    public float BottomingPct { get; set; } = float.NaN;
    public int TractionControl { get; set; } = -1;
    public int AntiLock { get; set; } = -1;

    /// <summary>What Carlo would change, by setting (tyre_pressure, brake_bias, wing_rear, spring_front, ...).</summary>
    public Dictionary<string, CarSetupMark> Marks { get; } = new();

    /// <summary>Rear minus front, from the ride height on the move, else from the setup (mm).</summary>
    public float RakeMm => Has(RideFrontMm) && Has(RideRearMm) ? RideRearMm - RideFrontMm
        : Has(SetupRideFrontMm) && Has(SetupRideRearMm) ? SetupRideRearMm - SetupRideFrontMm : float.NaN;

    public bool HasTopView => Wheels.Any(w => w.HasAnything) || Has(BrakeBias) || TractionControl >= 0 || AntiLock >= 0;
    public bool HasSideView => Has(WingFront) || Has(WingRear) || Has(SetupRideFrontMm) || Has(SetupRideRearMm)
        || Has(RideFrontMm) || Has(RideRearMm);
    public bool HasAnything => HasTopView || HasSideView;

    public static bool Has(float v) => !float.IsNaN(v);

    /// <summary>The mark for one of these settings, the most severe first; null when Carlo would change none of them.</summary>
    public CarSetupMark? MarkFor(params string[] settings)
    {
        CarSetupMark? best = null;
        foreach (var s in settings)
            if (Marks.TryGetValue(s, out var m) && (best == null || m.Rank < best.Rank)) best = m;
        return best;
    }

    /// <summary>
    /// The picture of a measured session, with the marks of Carlo's advice on it (null: no marks). A value counts when the
    /// game gave it: a setup value of 0 is "not given" (no car runs 0 bar, 0 mm or no wing at all in a game that reports it).
    /// </summary>
    public static CarSetupPicture Build(SessionAnalysis a, SetupAdviceResult? advice)
    {
        var p = new CarSetupPicture();
        static float Given(float v) => v > 0 ? v : float.NaN;

        // The front share: Assetto Corsa gives a fraction (0.7), the others a percentage
        if (a.SetupBrakeBias is > 0 and <= 1) p.BrakeBias = a.SetupBrakeBias * 100;
        else if (a.SetupBrakeBias is > 1 and < 100) p.BrakeBias = a.SetupBrakeBias;
        p.WingFront = Given(a.SetupWingFront);
        p.WingRear = Given(a.SetupWingRear);
        // The setup's ride heights are in cm (LocalSetupAdvisor.DiagnoseAero)
        p.SetupRideFrontMm = Axle(Given(a.SetupRideHeightFL), Given(a.SetupRideHeightFR)) * 10;
        p.SetupRideRearMm = Axle(Given(a.SetupRideHeightRL), Given(a.SetupRideHeightRR)) * 10;
        if (a.SetupTractionControl > 0) p.TractionControl = a.SetupTractionControl;
        if (a.SetupAntiLock > 0) p.AntiLock = a.SetupAntiLock;

        float[] setupPressure = { a.SetupTyrePressureFL, a.SetupTyrePressureFR, a.SetupTyrePressureRL, a.SetupTyrePressureRR };
        for (int i = 0; i < 4; i++)
            if (setupPressure[i] > 0) p.Wheels[i].SetupPressureBar = PostSessionAnalyzer.PressureBar(setupPressure[i]);

        // The analyzer lists the wheels FL, FR, RL, RR, and skips a wheel without temperatures
        if (a.TyreSurfaceAnalysis?.Wheels is { Count: 4 } surface)
            for (int i = 0; i < 4; i++)
            {
                var w = surface[i];
                if (w.InnerTemp > 0 && w.CenterTemp > 0 && w.OuterTemp > 0)
                {
                    // The analyzer's "inner" is the game's left column, its "outer" the right one
                    p.Wheels[i].LeftTemp = w.InnerTemp;
                    p.Wheels[i].MiddleTemp = w.CenterTemp;
                    p.Wheels[i].RightTemp = w.OuterTemp;
                }
                if (w.Pressure > 0) p.Wheels[i].HotPressureBar = w.Pressure;
            }

        if (a.TyreDegradation is { PerLapData.Count: >= 2 } deg)
        {
            float[] wear = { deg.TotalWearFL, deg.TotalWearFR, deg.TotalWearRL, deg.TotalWearRR };
            for (int i = 0; i < 4; i++)
                if (wear[i] is > 0 and <= 100) p.Wheels[i].WearPct = wear[i];
        }

        if (a.BrakeTemperatures is { } bt)
        {
            float[] brake = { bt.AvgFL, bt.AvgFR, bt.AvgRL, bt.AvgRR };
            // Assetto Corsa reports its brakes at the air temperature all session (26 °C at Spa, 15 November 2026): a brake
            // that never got above 60 °C on average was not measured
            for (int i = 0; i < 4; i++)
                if (brake[i] >= 60) p.Wheels[i].BrakeTemp = brake[i];
        }

        if (a.RideHeightAnalysis is { } rh && (rh.AvgFL_mm > 0 || rh.AvgRL_mm > 0))
        {
            p.RideFrontMm = Axle(Given(rh.AvgFL_mm), Given(rh.AvgFR_mm));
            p.RideRearMm = Axle(Given(rh.AvgRL_mm), Given(rh.AvgRR_mm));
            p.RideFrontMinMm = MinOf(rh.MinFL_mm, rh.MinFR_mm);
            p.RideRearMinMm = MinOf(rh.MinRL_mm, rh.MinRR_mm);
            p.BottomingPct = rh.BottomingPct;
        }

        if (advice != null)
            foreach (var rec in advice.Categories.SelectMany(c => c.Recommendations))
            {
                if (rec.Adjustments == null || (rec.Severity != "red" && rec.Severity != "yellow")) continue;
                foreach (var adj in rec.Adjustments)
                {
                    if (string.IsNullOrEmpty(adj.Setting)) continue;
                    var mark = new CarSetupMark(rec.Severity, adj.Direction, adj.Label);
                    if (!p.Marks.TryGetValue(adj.Setting, out var had) || mark.Rank < had.Rank) p.Marks[adj.Setting] = mark;
                }
            }
        return p;
    }

    private static float Axle(float left, float right) =>
        Has(left) && Has(right) ? (left + right) / 2 : Has(left) ? left : right;

    private static float MinOf(float left, float right)
    {
        var given = new[] { left, right }.Where(v => v > 0).ToList();
        return given.Count > 0 ? given.Min() : float.NaN;
    }
}

/// <summary>One wheel of <see cref="CarSetupPicture"/>; NaN where the game gave nothing.</summary>
public sealed class CarSetupWheel
{
    public float SetupPressureBar { get; set; } = float.NaN;
    /// <summary>The average pressure on the move above 30 km/h (bar).</summary>
    public float HotPressureBar { get; set; } = float.NaN;
    /// <summary>Tread temperature across the tyre as the game gives it: its left, middle and right column (°C).</summary>
    public float LeftTemp { get; set; } = float.NaN;
    public float MiddleTemp { get; set; } = float.NaN;
    public float RightTemp { get; set; } = float.NaN;
    /// <summary>Wear over the session (%).</summary>
    public float WearPct { get; set; } = float.NaN;
    /// <summary>Average brake temperature (°C).</summary>
    public float BrakeTemp { get; set; } = float.NaN;

    public bool HasTemps => CarSetupPicture.Has(LeftTemp);
    public bool HasAnything => HasTemps || CarSetupPicture.Has(SetupPressureBar) || CarSetupPicture.Has(HotPressureBar)
        || CarSetupPicture.Has(WearPct) || CarSetupPicture.Has(BrakeTemp);
}

/// <summary>A setting Carlo would change: "red" or "yellow", the way ("up", "down", ...), and his words for it.</summary>
public sealed record CarSetupMark(string Severity, string Direction, string Label)
{
    public int Rank => Severity == "red" ? 0 : 1;
}
