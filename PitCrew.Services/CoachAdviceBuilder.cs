using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Jack's and Carlo's advice on the dashboard, from the numbers of the server's session analysis, in the chosen language.
///
/// The server wrote this advice in Dutch only (coach_formatter.py), so the English app showed Dutch under Carlo ("the strategy,
/// summary and everything underneath is still in Dutch", the 0.8.2 review on overtake.gg), and Jack's advice failed outright for a
/// session analysed before its laps arrived. The judgement (which numbers matter, the thresholds) follows the server's formatter.
/// </summary>
public static class CoachAdviceBuilder
{
    public static string Jack(JsonElement analysis)
    {
        var lines = new List<string>();
        var dm = Obj(analysis, "driving_metrics");
        var sm = Obj(analysis, "safety_metrics");
        var bench = Obj(analysis, "benchmark_context");

        var best = Num(dm, "best_lap");
        if (best is > 0)
        {
            lines.Add(L.Get("advice.jack.laps", LapText(best.Value), LapText(Num(dm, "average_lap") ?? 0), LapText(Num(dm, "worst_lap") ?? 0),
                            (int)(Num(analysis, "valid_laps") ?? 0)));
        }
        else
        {
            lines.Add(L.Get("advice.jack.no_laps"));
        }

        var track = Obj(bench, "track_benchmark");
        if (Num(track, "player_percentile") is { } pct && pct > 0)
        {
            if (Num(track, "player_position") is { } pos && Num(track, "total_ranked_drivers") is { } total && total >= 3)
                lines.Add(L.Get("advice.jack.rank", (int)pos, (int)total, pct));
            if (Num(track, "delta_to_top10_pct") is { } delta)
                lines.Add(delta <= 0 ? L.Get("advice.jack.top10") : L.Get(delta < 2 ? "advice.jack.top10_close" : "advice.jack.top10_far", delta));
        }

        if (Num(dm, "lap_consistency_std") is { } std && best is > 0)
            lines.Add(std > 5 ? L.Get("advice.jack.consistency_low", std)
                : std < 2 ? L.Get("advice.jack.consistency_great", std)
                : L.Get("advice.jack.consistency_ok", std));

        if (Num(dm, "improvement_trend") is { } trend)
        {
            if (trend < -1) lines.Add(L.Get("advice.jack.trend_better", -trend));
            else if (trend > 1) lines.Add(L.Get("advice.jack.trend_worse", trend));
        }

        if (Num(dm, "throttle_brake_overlap_pct") is { } overlap && overlap > 0)
        {
            if (overlap > 2) lines.Add(L.Get("advice.jack.overlap_high", overlap));
            else if (overlap < 1) lines.Add(L.Get("advice.jack.overlap_clean", overlap));
        }

        if (Num(sm, "off_track_pct") is { } offTrack && offTrack > 5)
            lines.Add(L.Get("advice.jack.off_track", offTrack));

        var ba = Obj(analysis, "braking_analysis");
        if (Num(ba, "trail_braking_ratio") is { } tb)
            lines.Add(L.Get(tb > 60 ? "advice.jack.trail_good" : tb > 30 ? "advice.jack.trail_some" : "advice.jack.trail_none", tb));
        if (Num(ba, "light_braking_pct") is > 40)
            lines.Add(L.Get("advice.jack.light_braking"));

        var ta = Obj(analysis, "throttle_analysis");
        if (Num(ta, "coasting_pct") is { } coast && coast > 15)
            lines.Add(L.Get("advice.jack.coasting", coast));
        if (Num(ta, "avg_throttle_when_accelerating") is { } thr && thr is > 0 and < 70)
            lines.Add(L.Get("advice.jack.throttle_soft", thr));

        if (Num(Obj(analysis, "steering_analysis"), "max_steering_angle") is > 80)
            lines.Add(L.Get("advice.jack.steering_high", Num(Obj(analysis, "steering_analysis"), "max_steering_angle")!.Value));

        if (Num(Obj(analysis, "gforce_analysis"), "max_lateral_g") is { } lat && lat is > 0 and < 1.5)
            lines.Add(L.Get("advice.jack.lateral_low", lat));

        // The sector with the largest gap between best and average.
        if (Obj(dm, "sector_deltas") is { ValueKind: JsonValueKind.Object } sd)
        {
            var sectors = sd.EnumerateObject()
                .Select(p => (Name: p.Name.Replace("sector", ""), Delta: Num(p.Value, "delta") ?? 0, Best: Num(p.Value, "best") ?? 0,
                              Avg: Num(p.Value, "average") ?? Num(p.Value, "avg") ?? 0))
                .Where(x => x.Best > 0).ToList();
            if (sectors.Count > 0)
            {
                var worst = sectors.OrderByDescending(x => x.Delta).First();
                lines.Add(worst.Delta > 0.5
                    ? L.Get("advice.jack.sector_worst", worst.Name, worst.Best, worst.Avg, worst.Delta)
                    : L.Get("advice.jack.sectors_consistent", worst.Delta));
            }
        }

        // The three corners that cost the most time per lap, with what to do about them.
        if (Obj(dm, "corner_analysis") is { ValueKind: JsonValueKind.Array } corners)
        {
            foreach (var c in corners.EnumerateArray().Where(c => (Num(c, "time_delta") ?? 0) > 0).Take(3))
            {
                double entry = Num(c, "avg_entry_speed") ?? 0, min = Num(c, "avg_min_speed") ?? 0, exit = Num(c, "avg_exit_speed") ?? 0;
                lines.Add(L.Get("advice.jack.corner", CornerNumber(c), Num(c, "time_delta") ?? 0, entry, min, exit));
                if (entry > 0 && min > 0)
                {
                    if (entry - min > 80) lines.Add(L.Get("advice.jack.corner_speed_loss", entry - min));
                    if (exit > 0 && exit - min < 30) lines.Add(L.Get("advice.jack.corner_slow_exit", exit - min));
                    if ((Num(c, "trail_braking_pct") ?? 0) < 20) lines.Add(L.Get("advice.jack.corner_no_trail"));
                }
            }
        }

        // Where the fastest drivers of the community gain the most on you.
        if (Obj(bench, "corner_benchmarks") is { ValueKind: JsonValueKind.Array } cb)
        {
            var top = cb.EnumerateArray()
                .Select(c => (C: c, Entry: (Num(c, "community_p90_entry") ?? 0) - (Num(c, "player_entry_speed") ?? 0),
                              Exit: (Num(c, "community_p90_exit") ?? 0) - (Num(c, "player_exit_speed") ?? 0)))
                .Where(x => x.Entry > 5 || x.Exit > 5)
                .OrderByDescending(x => x.Entry + x.Exit)
                .FirstOrDefault();
            if (top.C.ValueKind == JsonValueKind.Object)
            {
                var tips = new List<string>();
                if (top.Entry > 5) tips.Add(L.Get("advice.jack.opp_entry", top.Entry));
                if (top.Exit > 5) tips.Add(L.Get("advice.jack.opp_exit", top.Exit));
                if ((Num(top.C, "community_trail_braking") ?? 0) > 70 && (Num(top.C, "player_trail_braking") ?? 0) < 30)
                    tips.Add(L.Get("advice.jack.opp_trail"));
                lines.Add(L.Get("advice.jack.opportunity", CornerNumber(top.C), string.Join(", ", tips)));
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    public static string Carlo(JsonElement analysis)
    {
        var lines = new List<string>();
        var cm = Obj(analysis, "car_management");

        if (Obj(cm, "tyre_temp_avg") is { ValueKind: JsonValueKind.Object } tt && Num(tt, "fl") is > 0)
            lines.Add(L.Get("advice.carlo.tyre_temps", Num(tt, "fl") ?? 0, Num(tt, "fr") ?? 0, Num(tt, "rl") ?? 0, Num(tt, "rr") ?? 0));

        if (Num(cm, "tyre_balance_lr") is { } lr && Math.Abs(lr) > 5)
            lines.Add(L.Get(lr > 0 ? "advice.carlo.balance_left" : "advice.carlo.balance_right", Math.Abs(lr)));
        if (Num(cm, "tyre_balance_fr") is { } fr && Math.Abs(fr) > 5)
            lines.Add(L.Get(fr > 0 ? "advice.carlo.front_hot" : "advice.carlo.rear_hot", Math.Abs(fr)));

        if (Obj(cm, "brake_temp_max") is { ValueKind: JsonValueKind.Object } bt)
        {
            double max = bt.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetDouble() : 0).DefaultIfEmpty(0).Max();
            if (max > 800) lines.Add(L.Get("advice.carlo.brakes_critical", max));
            else if (max > 600) lines.Add(L.Get("advice.carlo.brakes_hot", max));
        }

        if (Num(cm, "fuel_per_lap_liters") is { } fpl && fpl > 0)
        {
            lines.Add(L.Get("advice.carlo.fuel", fpl, Num(cm, "fuel_capacity_liters") ?? 0, Num(cm, "fuel_start_liters") ?? 0, Num(cm, "fuel_end_liters") ?? 0));
            if ((Num(cm, "fuel_end_liters") ?? 99) / fpl < 2) lines.Add(L.Get("advice.carlo.fuel_low"));
        }

        if (Obj(cm, "tyre_pressure_avg") is { ValueKind: JsonValueKind.Object } tp)
        {
            var pressures = new[] { "fl", "fr", "rl", "rr" }.Select(w => Num(tp, w) ?? 0).Where(v => v > 0).ToList();
            if (pressures.Count > 1 && pressures.Max() - pressures.Min() > 3)
                lines.Add(L.Get("advice.carlo.pressure_spread", pressures.Max() - pressures.Min()));
        }

        var td = Obj(analysis, "tyre_degradation");
        if (Obj(td, "per_lap_tyre_temps") is { ValueKind: JsonValueKind.Array } perLap && perLap.GetArrayLength() > 1)
        {
            double trend = Num(td, "tyre_temp_trend") ?? 0;
            lines.Add(trend > 10 ? L.Get("advice.carlo.temp_trend_up", trend)
                : trend > 5 ? L.Get("advice.carlo.temp_trend_warm", trend)
                : trend < -5 ? L.Get("advice.carlo.temp_trend_down", -trend)
                : L.Get("advice.carlo.temp_stable"));
        }
        if (Obj(td, "total_wear") is { ValueKind: JsonValueKind.Object } wear)
        {
            var w = new[] { "fl", "fr", "rl", "rr" }.Select(k => Num(wear, k) ?? 0).ToList();
            if (w.Any(v => v > 0))
            {
                lines.Add(L.Get("advice.carlo.wear", w[0], w[1], w[2], w[3]));
                var worn = w.Where(v => v > 0).ToList();
                if (worn.Max() - worn.Min() > 5) lines.Add(L.Get("advice.carlo.wear_uneven"));
            }
        }

        if (Obj(analysis, "ride_height_analysis") is { ValueKind: JsonValueKind.Object } rha
            && rha.TryGetProperty("possible_bottoming", out var bottoming) && bottoming.ValueKind == JsonValueKind.True)
            lines.Add(L.Get("advice.carlo.bottoming"));

        if (Num(Obj(analysis, "gforce_analysis"), "max_lateral_g") is > 2.0)
            lines.Add(L.Get("advice.carlo.lateral_high", Num(Obj(analysis, "gforce_analysis"), "max_lateral_g")!.Value));

        if (lines.Count == 0) lines.Add(L.Get("advice.carlo.nothing"));
        return string.Join(Environment.NewLine, lines);
    }

    private static JsonElement Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    /// <summary>A number, or null when it is missing, null or not a number (the server stores None for "no laps yet").</summary>
    private static double? Num(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    private static string CornerNumber(JsonElement c) =>
        c.TryGetProperty("corner_number", out var n) ? n.ToString() : "?";

    private static string LapText(double seconds)
    {
        if (seconds <= 0) return "—";
        var ts = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));   // 124.32 is 124.3199999... as a double
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}.{ts.Milliseconds:000}";
    }
}
