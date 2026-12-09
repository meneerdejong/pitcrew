using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Local setup advisor — C# port of setup_advisor.py.
/// Diagnoses setup problems from telemetry symptoms using Carlo's 7-step system.
/// 6 diagnostic categories + optional community setup comparison.
/// </summary>
public class LocalSetupAdvisor
{
    /// <summary>
    /// Run all diagnostic checks and return structured advice.
    /// Port of SetupAdvisor.diagnose()
    /// </summary>
    public SetupAdviceResult Diagnose(SessionAnalysis analysis, CommunitySetupBenchmark? communitySetup = null)
    {
        var categories = new List<SetupCategory>
        {
            DiagnoseAero(analysis),
            DiagnoseTyres(analysis),
            DiagnoseBrakes(analysis),
            DiagnoseSuspension(analysis),
            DiagnoseElectronics(analysis),
            DiagnoseFuelStrategy(analysis)
        };

        // Community setup comparison (optional)
        var community = DiagnoseCommunitySetup(analysis, communitySetup);
        if (community != null) categories.Add(community);

        // Collect and sort all recommendations by severity
        var allRecs = new List<SetupRecommendation>();
        foreach (var cat in categories)
        {
            foreach (var rec in cat.Recommendations)
            {
                rec.Category = cat.Category;
                allRecs.Add(rec);
            }
        }
        allRecs.Sort((a, b) => SeverityOrder(a.Severity).CompareTo(SeverityOrder(b.Severity)));

        return new SetupAdviceResult
        {
            Categories = categories,
            PriorityRecommendations = allRecs.Take(5).ToList(),
            Narrative = BuildNarrative(categories, allRecs, analysis),
            Track = analysis.Track,
            Car = analysis.Car,
            IsWet = analysis.RainDensity > 0.1f
        };
    }

    #region Aerodynamics

    private SetupCategory DiagnoseAero(SessionAnalysis a)
    {
        var recs = new List<SetupRecommendation>();
        var current = new Dictionary<string, object>();

        float wingFront = a.SetupWingFront;
        float wingRear = a.SetupWingRear;
        float rhFL = a.SetupRideHeightFL, rhFR = a.SetupRideHeightFR;
        float rhRL = a.SetupRideHeightRL, rhRR = a.SetupRideHeightRR;

        float frontRH = (rhFL + rhFR) / 2;
        float rearRH = (rhRL + rhRR) / 2;
        float rakeMm = (rearRH - frontRH) * 10;   // the setup's ride heights are in cm (AMS2; the LMU reader converts to cm)

        if (wingFront > 0 || wingRear > 0)
        {
            current["wing_front"] = wingFront;
            current["wing_rear"] = wingRear;
        }
        if (frontRH > 0 || rearRH > 0)
        {
            current["front_ride_height_mm"] = MathF.Round(frontRH * 10, 1);
            current["rear_ride_height_mm"] = MathF.Round(rearRH * 10, 1);
            current["rake_mm"] = MathF.Round(rakeMm, 1);
        }

        // Rake analysis
        if (frontRH > 0 && rearRH > 0)
        {
            if (rakeMm < 0)
            {
                recs.Add(new SetupRecommendation
                {
                    Severity = "red",
                    Text = L.Get("setup.aero.negative_rake"),
                    Detail = L.Get("setup.aero.negative_rake_detail", $"{rearRH * 10:F1}", $"{frontRH * 10:F1}"),
                    Adjustments = new() { new("ride_height_rear", "up", L.Get("setup.aero.rear_ride_height_up")) }
                });
            }
            else if (rakeMm < 1.0f && wingRear > 0)
            {
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.aero.rake_low"),
                    Detail = L.Get("setup.aero.rake_low_detail", $"{rakeMm:F1}"),
                    Adjustments = new() { new("ride_height_rear", "up", L.Get("setup.aero.rear_ride_height_up")) }
                });
            }
        }

        // Wing analysis based on speed
        float maxSpd = a.DrivingMetrics?.MaxSpeed ?? 0;
        float avgSpd = a.DrivingMetrics?.AvgSpeed ?? 0;
        // (PostSessionAnalyzer gives km/h since 17 Oct 2026; this converted from m/s here)

        if (wingRear > 0 && maxSpd > 0)
        {
            if (maxSpd < 200 && avgSpd > 120)
            {
                recs.Add(new SetupRecommendation
                {
                    Severity = "green",
                    Text = L.Get("setup.aero.wing_appropriate"),
                    Detail = L.Get("setup.aero.wing_appropriate_detail", $"{maxSpd:F0}")
                });
            }
            else if (maxSpd > 280 && wingRear > 15)
            {
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.aero.consider_lower_rear_wing"),
                    Detail = L.Get("setup.aero.consider_lower_rear_wing_detail", $"{maxSpd:F0}", $"{wingRear}"),
                    Adjustments = new()
                    {
                        new("wing_rear", "down", L.Get("setup.aero.rear_wing_down")),
                        new("ride_height_rear", "down", L.Get("setup.aero.rear_ride_height_down"))
                    }
                });
            }
        }

        if (recs.Count == 0)
        {
            recs.Add(new SetupRecommendation
            {
                Severity = "green",
                Text = L.Get("setup.aero.data_limited"),
                Detail = L.Get("setup.aero.data_limited_detail")
            });
        }

        return new SetupCategory(L.Get("setup.category.aerodynamics"), recs, current);
    }

    #endregion

    #region Tyres

    private SetupCategory DiagnoseTyres(SessionAnalysis a)
    {
        var recs = new List<SetupRecommendation>();
        var current = new Dictionary<string, object>();

        // Get tyre temps from surface analysis
        var wheels = a.TyreSurfaceAnalysis?.Wheels;
        if (wheels == null || wheels.Count < 4) goto wear;

        float fl = wheels[0].OverallTemp, fr = wheels[1].OverallTemp;
        float rl = wheels[2].OverallTemp, rr = wheels[3].OverallTemp;
        float frontAvg = (fl + fr) / 2, rearAvg = (rl + rr) / 2;
        float leftAvg = (fl + rl) / 2, rightAvg = (fr + rr) / 2;

        current["temp_fl"] = fl; current["temp_fr"] = fr;
        current["temp_rl"] = rl; current["temp_rr"] = rr;

        // Front-rear balance → understeer/oversteer
        float frDelta = frontAvg - rearAvg;
        if (frontAvg > 0 && rearAvg > 0)
        {
            if (frDelta > 12)
                recs.Add(new SetupRecommendation
                {
                    Severity = "red",
                    Text = L.Get("setup.tyres.understeer_severe", $"{frDelta:F0}"),
                    Detail = L.Get("setup.tyres.understeer_severe_detail"),
                    Adjustments = new()
                    {
                        new("wing_front", "down", L.Get("setup.tyres.front_wing_down")),
                        new("arb_front", "down", L.Get("setup.tyres.front_arb_down")),
                        new("brake_bias", "down", L.Get("setup.tyres.brake_bias_down"))
                    }
                });
            else if (frDelta > 8)
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.tyres.understeer_mild", $"{frDelta:F0}"),
                    Detail = L.Get("setup.tyres.understeer_mild_detail"),
                    Adjustments = new()
                    {
                        new("wing_front", "down", L.Get("setup.tyres.front_wing_down")),
                        new("ride_height_rear", "up", L.Get("setup.aero.rear_ride_height_up"))
                    }
                });
            else if (frDelta < -12)
                recs.Add(new SetupRecommendation
                {
                    Severity = "red",
                    Text = L.Get("setup.tyres.oversteer_severe", $"{MathF.Abs(frDelta):F0}"),
                    Detail = L.Get("setup.tyres.oversteer_severe_detail"),
                    Adjustments = new()
                    {
                        new("wing_rear", "up", L.Get("setup.tyres.rear_wing_up")),
                        new("arb_rear", "down", L.Get("setup.tyres.rear_arb_down")),
                        new("traction_control", "up", L.Get("setup.tyres.traction_control_up"))
                    }
                });
            else if (frDelta < -8)
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.tyres.oversteer_mild", $"{MathF.Abs(frDelta):F0}"),
                    Detail = L.Get("setup.tyres.oversteer_mild_detail"),
                    Adjustments = new()
                    {
                        new("wing_rear", "up", L.Get("setup.tyres.rear_wing_up")),
                        new("arb_rear", "down", L.Get("setup.tyres.rear_arb_down"))
                    }
                });
        }

        // Left-right asymmetry
        float lrDelta = MathF.Abs(leftAvg - rightAvg);
        if (leftAvg > 0 && rightAvg > 0 && lrDelta > 10)
        {
            string warmerSide = leftAvg > rightAvg ? L.Get("setup.tyres.side_left") : L.Get("setup.tyres.side_right");
            recs.Add(new SetupRecommendation
            {
                Severity = "yellow",
                Text = L.Get("setup.tyres.temp_asymmetry", warmerSide, $"{lrDelta:F0}"),
                Detail = L.Get("setup.tyres.temp_asymmetry_detail")
            });
        }

        // Absolute temperature warnings
        float maxTemp = MathF.Max(MathF.Max(fl, fr), MathF.Max(rl, rr));
        if (maxTemp > 125)
            recs.Add(new SetupRecommendation
            {
                Severity = "red",
                Text = L.Get("setup.tyres.overheated", $"{maxTemp:F0}"),
                Detail = L.Get("setup.tyres.overheated_detail"),
                Adjustments = new()
                {
                    new("spring_front", "down", L.Get("setup.tyres.springs_down")),
                    new("tyre_pressure", "down", L.Get("setup.tyres.pressure_down"))
                }
            });
        else if (maxTemp < 70 && maxTemp > 0)
            recs.Add(new SetupRecommendation
            {
                Severity = "yellow",
                Text = L.Get("setup.tyres.too_cold", $"{maxTemp:F0}"),
                Detail = L.Get("setup.tyres.too_cold_detail"),
                Adjustments = new() { new("tyre_pressure", "up", L.Get("setup.tyres.pressure_up")) }
            });

    wear:
        // Wear analysis from degradation data
        var deg = a.TyreDegradation;
        if (deg != null)
        {
            float maxWear = MathF.Max(
                MathF.Max(deg.TotalWearFL, deg.TotalWearFR),
                MathF.Max(deg.TotalWearRL, deg.TotalWearRR));

            if (maxWear > 80)
                recs.Add(new SetupRecommendation { Severity = "red", Text = L.Get("setup.tyres.heavy_wear", $"{maxWear:F0}"), Detail = L.Get("setup.tyres.heavy_wear_detail") });
            else if (maxWear > 60)
                recs.Add(new SetupRecommendation { Severity = "yellow", Text = L.Get("setup.tyres.wear_approaching_cliff", $"{maxWear:F0}"), Detail = L.Get("setup.tyres.wear_approaching_cliff_detail") });

            // Front-rear wear imbalance
            float frontWear = (deg.TotalWearFL + deg.TotalWearFR) / 2;
            float rearWear = (deg.TotalWearRL + deg.TotalWearRR) / 2;
            if (MathF.Abs(frontWear - rearWear) > 15)
            {
                string faster = frontWear > rearWear ? L.Get("setup.tyres.front_tyres") : L.Get("setup.tyres.rear_tyres");
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.tyres.wearing_faster", faster),
                    Detail = L.Get("setup.tyres.wearing_faster_detail")
                });
            }
        }

        return new SetupCategory(L.Get("setup.category.tyres"), recs);
    }

    #endregion

    #region Brakes

    private SetupCategory DiagnoseBrakes(SessionAnalysis a)
    {
        var recs = new List<SetupRecommendation>();
        var current = new Dictionary<string, object>();
        var bt = a.BrakeTemperatures;

        if (bt == null || (bt.AvgFL == 0 && bt.AvgFR == 0))
        {
            recs.Add(new SetupRecommendation { Severity = "green", Text = L.Get("setup.brakes.no_data"), Detail = L.Get("setup.brakes.no_data_detail") });
            return new SetupCategory(L.Get("setup.category.brakes"), recs);
        }

        float frontAvg = (bt.AvgFL + bt.AvgFR) / 2;
        float rearAvg = (bt.AvgRL + bt.AvgRR) / 2;
        float overallAvg = (frontAvg + rearAvg) / 2;
        float maxTemp = MathF.Max(MathF.Max(bt.MaxFL, bt.MaxFR), MathF.Max(bt.MaxRL, bt.MaxRR));

        current["avg_front"] = frontAvg;
        current["avg_rear"] = rearAvg;
        current["max_temp"] = maxTemp;

        // Average temp analysis (matches server thresholds)
        if (overallAvg > 650)
            recs.Add(new SetupRecommendation
            {
                Severity = "red",
                Text = L.Get("setup.brakes.overheated", $"{overallAvg:F0}"),
                Detail = L.Get("setup.brakes.overheated_detail"),
                Adjustments = new() { new("brake_duct", "up", L.Get("setup.brakes.brake_cooling_up")) }
            });
        else if (overallAvg > 500)
            recs.Add(new SetupRecommendation
            {
                Severity = "yellow",
                Text = L.Get("setup.brakes.temp_high", $"{overallAvg:F0}"),
                Detail = L.Get("setup.brakes.temp_high_detail")
            });
        else if (overallAvg < 200 && overallAvg > 0)
            recs.Add(new SetupRecommendation
            {
                Severity = "yellow",
                Text = L.Get("setup.brakes.too_cold", $"{overallAvg:F0}"),
                Detail = L.Get("setup.brakes.too_cold_detail")
            });

        // Front-rear imbalance → brake bias issue
        if (rearAvg > frontAvg + 100)
            recs.Add(new SetupRecommendation
            {
                Severity = "yellow",
                Text = L.Get("setup.brakes.rear_overheated", $"{rearAvg - frontAvg:F0}"),
                Detail = L.Get("setup.brakes.rear_overheated_detail", $"{a.SetupBrakeBias:F1}"),
                Adjustments = new() { new("brake_bias", "up", L.Get("setup.brakes.brake_bias_up")) }
            });

        if (recs.Count == 0)
            recs.Add(new SetupRecommendation { Severity = "green", Text = L.Get("setup.brakes.well_balanced"), Detail = L.Get("setup.brakes.well_balanced_detail", $"{overallAvg:F0}") });

        return new SetupCategory(L.Get("setup.category.brakes"), recs, current);
    }

    #endregion

    #region Suspension

    private SetupCategory DiagnoseSuspension(SessionAnalysis a)
    {
        var recs = new List<SetupRecommendation>();
        var rh = a.RideHeightAnalysis;

        if (rh == null)
        {
            recs.Add(new SetupRecommendation { Severity = "green", Text = L.Get("setup.suspension.no_data"), Detail = L.Get("setup.suspension.no_data_detail") });
            return new SetupCategory(L.Get("setup.category.suspension"), recs);
        }

        // Bottoming risk
        float minRH = MathF.Min(MathF.Min(rh.MinFL_mm, rh.MinFR_mm), MathF.Min(rh.MinRL_mm, rh.MinRR_mm));
        if (minRH < 20 && minRH > 0)
            recs.Add(new SetupRecommendation
            {
                Severity = "yellow",
                Text = L.Get("setup.suspension.bottoming_risk", $"{minRH:F0}"),
                Detail = L.Get("setup.suspension.bottoming_risk_detail"),
                Adjustments = new()
                {
                    new("ride_height_front", "up", L.Get("setup.suspension.ride_height_front_up")),
                    new("ride_height_rear", "up", L.Get("setup.suspension.ride_height_rear_up"))
                }
            });

        if (rh.BottomingPct > 5)
            recs.Add(new SetupRecommendation
            {
                Severity = "red",
                Text = L.Get("setup.suspension.frequent_bottoming", $"{rh.BottomingPct:F1}"),
                Detail = L.Get("setup.suspension.frequent_bottoming_detail")
            });

        // Symptom-based from tyre temps
        var wheels = a.TyreSurfaceAnalysis?.Wheels;
        if (wheels != null && wheels.Count >= 4)
        {
            float frontT = (wheels[0].OverallTemp + wheels[1].OverallTemp) / 2;
            float rearT = (wheels[2].OverallTemp + wheels[3].OverallTemp) / 2;

            if (frontT > rearT + 10 && frontT > 100)
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.suspension.stiff_front_suspected"),
                    Detail = L.Get("setup.suspension.stiff_front_suspected_detail"),
                    Adjustments = new()
                    {
                        new("spring_front", "down", L.Get("setup.suspension.front_springs_down")),
                        new("arb_front", "down", L.Get("setup.suspension.front_arb_down"))
                    }
                });
            else if (rearT > frontT + 10 && rearT > 100)
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.suspension.stiff_rear_suspected"),
                    Detail = L.Get("setup.suspension.stiff_rear_suspected_detail"),
                    Adjustments = new()
                    {
                        new("spring_rear", "down", L.Get("setup.suspension.rear_springs_down")),
                        new("arb_rear", "down", L.Get("setup.tyres.rear_arb_down"))
                    }
                });
        }

        if (recs.Count == 0)
            recs.Add(new SetupRecommendation { Severity = "green", Text = L.Get("setup.suspension.suspension_ok"), Detail = L.Get("setup.suspension.suspension_ok_detail") });

        return new SetupCategory(L.Get("setup.category.suspension"), recs);
    }

    #endregion

    #region Electronics

    private SetupCategory DiagnoseElectronics(SessionAnalysis a)
    {
        var recs = new List<SetupRecommendation>();
        int tc = a.SetupTractionControl;
        int abs = a.SetupAntiLock;
        bool isWet = a.RainDensity > 0.1f;

        var current = new Dictionary<string, object>
        {
            ["traction_control"] = tc,
            ["anti_lock"] = abs
        };

        if (isWet)
        {
            if (tc < 5 && tc > 0)
                recs.Add(new SetupRecommendation
                {
                    Severity = "red",
                    Text = L.Get("setup.electronics.tc_low_wet", $"{tc}"),
                    Detail = L.Get("setup.electronics.tc_low_wet_detail"),
                    Adjustments = new() { new("traction_control", "up", L.Get("setup.electronics.tc_up_wet")) }
                });

            recs.Add(new SetupRecommendation
            {
                Severity = "green",
                Text = L.Get("setup.electronics.wet_detected"),
                Detail = L.Get("setup.electronics.wet_detected_detail")
            });
        }
        else
        {
            // Dry conditions
            float offTrack = a.SafetyMetrics?.OffTrackPct ?? 0;
            int crashes = a.SafetyMetrics?.CrashCount ?? 0;

            if (tc <= 3 && tc > 0 && (offTrack > 5 || crashes > 2))
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.electronics.tc_possibly_low", $"{tc}"),
                    Detail = L.Get("setup.electronics.tc_possibly_low_detail"),
                    Adjustments = new() { new("traction_control", "up", L.Get("setup.tyres.traction_control_up")) }
                });
            else if (tc >= 8 && crashes == 0 && offTrack < 2)
                recs.Add(new SetupRecommendation
                {
                    Severity = "green",
                    Text = L.Get("setup.electronics.tc_can_lower", $"{tc}"),
                    Detail = L.Get("setup.electronics.tc_can_lower_detail"),
                    Adjustments = new() { new("traction_control", "down", L.Get("setup.electronics.tc_down")) }
                });
        }

        if (recs.Count == 0)
            recs.Add(new SetupRecommendation { Severity = "green", Text = L.Get("setup.electronics.settings_appropriate"), Detail = L.Get("setup.electronics.settings_appropriate_detail") });

        return new SetupCategory(L.Get("setup.category.electronics"), recs, current);
    }

    #endregion

    #region Fuel Strategy

    private SetupCategory DiagnoseFuelStrategy(SessionAnalysis a)
    {
        var recs = new List<SetupRecommendation>();
        var fuel = a.FuelAnalysis;

        if (fuel == null || fuel.FuelStart == 0)
        {
            recs.Add(new SetupRecommendation { Severity = "green", Text = L.Get("setup.fuel.no_data"), Detail = L.Get("setup.fuel.no_data_detail") });
            return new SetupCategory(L.Get("setup.category.fuel"), recs);
        }

        var current = new Dictionary<string, object>
        {
            ["fuel_start"] = fuel.FuelStart,
            ["fuel_end"] = fuel.FuelEnd,
            ["fuel_per_lap"] = fuel.FuelPerLap
        };

        if (fuel.FuelEnd < 0.02f * fuel.FuelStart && fuel.FuelEnd > 0)
            recs.Add(new SetupRecommendation
            {
                Severity = "red",
                Text = L.Get("setup.fuel.almost_empty"),
                Detail = L.Get("setup.fuel.almost_empty_detail", $"{fuel.FuelEnd:F1}")
            });

        if (fuel.FuelPerLap > 0.05f * fuel.FuelStart && a.SessionType.Contains("Race", StringComparison.OrdinalIgnoreCase))
            recs.Add(new SetupRecommendation
            {
                Severity = "yellow",
                Text = L.Get("setup.fuel.high_consumption", $"{fuel.FuelPerLap:F2}"),
                Detail = L.Get("setup.fuel.high_consumption_detail")
            });

        if (recs.Count == 0)
            recs.Add(new SetupRecommendation { Severity = "green", Text = L.Get("setup.fuel.strategy_ok"), Detail = L.Get("setup.fuel.strategy_ok_detail", $"{fuel.FuelPerLap:F2}") });

        return new SetupCategory(L.Get("setup.category.fuel"), recs, current);
    }

    #endregion

    #region Community Setup Comparison

    private SetupCategory? DiagnoseCommunitySetup(SessionAnalysis a, CommunitySetupBenchmark? bench)
    {
        if (bench == null) return null;

        var recs = new List<SetupRecommendation>();

        // Wing comparison
        if (bench.AvgWingRear.HasValue && a.SetupWingRear > 0)
        {
            float delta = a.SetupWingRear - bench.AvgWingRear.Value;
            if (MathF.Abs(delta) > 3)
            {
                string dir = delta > 0 ? L.Get("setup.community.higher") : L.Get("setup.community.lower");
                recs.Add(new SetupRecommendation
                {
                    Severity = "yellow",
                    Text = L.Get("setup.community.rear_wing_diff", $"{MathF.Abs(delta):F0}", dir),
                    Detail = L.Get("setup.community.rear_wing_diff_detail", $"{a.SetupWingRear}", $"{bench.AvgWingRear.Value:F0}"),
                    Adjustments = new() { new("wing_rear", delta > 0 ? "down" : "up", L.Get("setup.community.rear_wing_target", $"{bench.AvgWingRear.Value:F0}")) }
                });
            }
        }

        // Brake bias comparison
        if (bench.AvgBrakeBias.HasValue && a.SetupBrakeBias > 0)
        {
            float delta = a.SetupBrakeBias - bench.AvgBrakeBias.Value;
            if (MathF.Abs(delta) > 3)
                recs.Add(new SetupRecommendation
                {
                    Severity = "green",
                    Text = L.Get("setup.community.brake_bias_diff", $"{delta:+0.0;-0.0}"),
                    Detail = L.Get("setup.community.brake_bias_diff_detail", $"{a.SetupBrakeBias:F1}", $"{bench.AvgBrakeBias.Value:F1}")
                });
        }

        // TC comparison
        if (bench.AvgTractionControl.HasValue && a.SetupTractionControl > 0)
        {
            float delta = a.SetupTractionControl - bench.AvgTractionControl.Value;
            if (MathF.Abs(delta) >= 2)
                recs.Add(new SetupRecommendation
                {
                    Severity = "green",
                    Text = L.Get("setup.community.tc_diff", $"{a.SetupTractionControl}", $"{bench.AvgTractionControl.Value:F0}"),
                    Detail = L.Get("setup.community.tc_diff_detail")
                });
        }

        if (recs.Count == 0) return null;

        return new SetupCategory(L.Get("setup.category.community"), recs);
    }

    #endregion

    #region Narrative Builder

    private string BuildNarrative(List<SetupCategory> categories, List<SetupRecommendation> allRecs, SessionAnalysis a)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("setup.narrative.analysis_for", a.Car, a.Track));

        if (a.RainDensity > 0.1f)
            sb.AppendLine(L.Get("setup.narrative.wet_warning"));

        // Red recommendations first
        var reds = allRecs.Where(r => r.Severity == "red").ToList();
        if (reds.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.Get("setup.narrative.priority"));
            foreach (var r in reds)
                sb.AppendLine($"  🔴 [{r.Category}] {r.Text}");
        }

        // Yellow recommendations
        var yellows = allRecs.Where(r => r.Severity == "yellow").ToList();
        if (yellows.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.Get("setup.narrative.attention_points"));
            foreach (var y in yellows)
                sb.AppendLine($"  🟡 [{y.Category}] {y.Text}");
        }

        if (reds.Count == 0 && yellows.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.Get("setup.narrative.well_balanced"));
        }
        else if (allRecs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.Get("setup.narrative.top_recommendation", allRecs[0].Text, allRecs[0].Detail));
        }

        return sb.ToString();
    }

    #endregion

    #region Helpers

    private static int SeverityOrder(string severity) => severity switch
    {
        "red" => 0,
        "yellow" => 1,
        _ => 2
    };

    #endregion
}

#region Setup Advisor Data Models

public class SetupAdviceResult
{
    public List<SetupCategory> Categories { get; set; } = new();
    public List<SetupRecommendation> PriorityRecommendations { get; set; } = new();
    public string Narrative { get; set; } = "";
    public string Track { get; set; } = "";
    public string Car { get; set; } = "";
    public bool IsWet { get; set; }
}

public class SetupCategory
{
    public string Category { get; set; } = "";
    public string Status { get; set; } = "green";
    public Dictionary<string, object> CurrentValues { get; set; } = new();
    public List<SetupRecommendation> Recommendations { get; set; } = new();

    public SetupCategory() { }

    public SetupCategory(string category, List<SetupRecommendation> recs, Dictionary<string, object>? current = null)
    {
        Category = category;
        Recommendations = recs;
        CurrentValues = current ?? new();
        // Status = worst severity in recommendations
        if (recs.Any(r => r.Severity == "red")) Status = "red";
        else if (recs.Any(r => r.Severity == "yellow")) Status = "yellow";
        else Status = "green";
    }
}

public class SetupRecommendation
{
    public string Severity { get; set; } = "green";
    public string Text { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Category { get; set; }
    public List<SetupAdjustment>? Adjustments { get; set; }
}

public class SetupAdjustment
{
    public string Setting { get; set; } = "";
    public string Direction { get; set; } = "";
    public string Label { get; set; } = "";

    public SetupAdjustment() { }
    public SetupAdjustment(string setting, string direction, string label)
    {
        Setting = setting;
        Direction = direction;
        Label = label;
    }
}

#endregion
