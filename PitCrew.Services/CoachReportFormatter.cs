using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Formats PostSessionAnalysis data into persona-specific coaching reports.
/// C# port of coach_formatter.py — produces 10x more detailed output than before.
/// Works fully offline; optionally injects KnowledgeBase context.
/// </summary>
public class CoachReportFormatter
{
    private readonly KnowledgeBase? _knowledgeBase;

    public CoachReportFormatter(KnowledgeBase? knowledgeBase = null)
    {
        _knowledgeBase = knowledgeBase;
    }

    /// <summary>
    /// Format analysis for a specific persona. Returns the formatted text summary
    /// and optional system prompt for AI injection.
    /// </summary>
    public CoachReport FormatForPersona(string persona, SessionAnalysis analysis)
    {
        if (!analysis.HasData)
            return new CoachReport { Summary = L.Get("coach.report.no_data"), SystemPrompt = "" };

        string summary = persona.ToLower() switch
        {
            "jack" => FormatJack(analysis),
            "carlo" => FormatCarlo(analysis),
            "fred" => FormatFred(analysis),
            _ => FormatJack(analysis)
        };

        // Build system prompt with optional knowledge injection
        string systemPrompt = GetSystemPrompt(persona);
        string knowledgeContext = BuildKnowledgeContext(persona, analysis);
        if (!string.IsNullOrEmpty(knowledgeContext))
            systemPrompt += L.Get("coach.report.domain_knowledge_header") + knowledgeContext;

        return new CoachReport
        {
            Summary = summary,
            SystemPrompt = systemPrompt,
            Persona = persona
        };
    }

    #region Jack — Driving Coach

    private string FormatJack(SessionAnalysis a)
    {
        var sb = new StringBuilder();

        // Header
        sb.AppendLine(L.Get("coach.report.jack.header", a.Track));
        sb.AppendLine(L.Get("coach.report.jack.car_session_game", a.Car, a.SessionType, a.GameName));
        sb.AppendLine();

        // 1. Overview
        sb.AppendLine(L.Get("coach.report.jack.overview_header"));
        sb.AppendLine(L.Get("coach.report.jack.total_laps", a.ValidLaps.Count));
        sb.AppendLine(L.Get("coach.report.jack.best_lap", FormatTime(a.BestLapTime)));
        sb.AppendLine(L.Get("coach.report.jack.average", FormatTime(a.AvgLapTime), $"{a.LapTimeMAD:F3}"));
        sb.AppendLine(L.Get("coach.report.jack.consistency", a.ConsistencyRating));
        sb.AppendLine(L.Get("coach.report.jack.trend", a.LapTimeTrend));
        sb.AppendLine();

        // 2. Braking technique
        if (a.BrakingAnalysis != null)
        {
            var b = a.BrakingAnalysis;
            sb.AppendLine(L.Get("coach.report.jack.braking_header"));
            sb.AppendLine(L.Get("coach.report.jack.avg_brake_pressure", $"{b.AvgBrakePressure * 100:F1}"));
            sb.AppendLine(L.Get("coach.report.jack.max_brake_pressure", $"{b.MaxBrakePressure * 100:F1}"));
            sb.AppendLine(L.Get("coach.report.jack.trail_braking_ratio", $"{b.TrailBrakingRatio:F1}"));

            if (b.TrailBrakingRatio < 30)
                sb.AppendLine(L.Get("coach.report.jack.trail_braking_abrupt"));
            else if (b.TrailBrakingRatio > 60)
                sb.AppendLine(L.Get("coach.report.jack.trail_braking_excellent"));
            else
                sb.AppendLine(L.Get("coach.report.jack.trail_braking_decent"));

            sb.AppendLine(L.Get("coach.report.jack.brake_distribution", $"{b.HeavyBrakingPct:F1}", $"{b.MediumBrakingPct:F1}", $"{b.LightBrakingPct:F1}"));
            sb.AppendLine(L.Get("coach.report.jack.brake_throttle_overlap", $"{b.BrakeThrottleOverlapPct:F1}"));

            if (b.BrakeThrottleOverlapPct > 5)
                sb.AppendLine(L.Get("coach.report.jack.high_overlap"));
            sb.AppendLine();
        }

        // 3. Throttle application
        if (a.ThrottleAnalysis != null)
        {
            var t = a.ThrottleAnalysis;
            sb.AppendLine(L.Get("coach.report.jack.throttle_header"));
            sb.AppendLine(L.Get("coach.report.jack.throttle_full", $"{t.FullThrottlePct:F1}", $"{t.PartialThrottlePct:F1}"));
            sb.AppendLine(L.Get("coach.report.jack.throttle_light", $"{t.LightThrottlePct:F1}", $"{t.CoastingPct:F1}"));
            sb.AppendLine(L.Get("coach.report.jack.avg_throttle_accel", $"{t.AvgThrottleWhenAccelerating * 100:F1}"));

            if (t.CoastingPct > 15)
                sb.AppendLine(L.Get("coach.report.jack.too_much_coasting"));
            if (t.FullThrottlePct < 30)
                sb.AppendLine(L.Get("coach.report.jack.low_full_throttle"));
            sb.AppendLine();
        }

        // 4. Steering input
        if (a.SteeringAnalysis != null)
        {
            var s = a.SteeringAnalysis;
            sb.AppendLine(L.Get("coach.report.jack.steering_header"));
            sb.AppendLine(L.Get("coach.report.jack.max_steering_angle", $"{s.MaxSteeringAngle * 100:F1}"));
            sb.AppendLine(L.Get("coach.report.jack.avg_steering_angle", $"{s.AvgSteeringAngle * 100:F1}"));
            sb.AppendLine(L.Get("coach.report.jack.steering_distribution", $"{s.TurningRightPct:F1}", $"{s.TurningLeftPct:F1}", $"{s.StraightPct:F1}"));

            if (s.MaxSteeringAngle > 0.8f)
                sb.AppendLine(L.Get("coach.report.jack.large_corrections"));
            sb.AppendLine();
        }

        // 5. G-forces
        if (a.GForceAnalysis != null)
        {
            var g = a.GForceAnalysis;
            sb.AppendLine(L.Get("coach.report.jack.gforce_header"));
            sb.AppendLine(L.Get("coach.report.jack.gforce_lateral", $"{g.MaxLateralG:F2}", $"{g.AvgLateralG:F2}"));
            sb.AppendLine(L.Get("coach.report.jack.gforce_long", $"{g.MaxBrakingG:F2}", $"{g.MaxAccelerationG:F2}"));

            if (g.MaxLateralG > 3.0f)
                sb.AppendLine(L.Get("coach.report.jack.high_lateral_g"));
            sb.AppendLine();
        }

        // 6. Sector analysis
        if (a.SectorAnalysis != null && a.SectorAnalysis.BestSector1 > 0)
        {
            var s = a.SectorAnalysis;
            sb.AppendLine(L.Get("coach.report.jack.sector_header"));
            sb.AppendLine(L.Get("coach.report.jack.sector_line", "1", FormatTime(s.BestSector1), FormatTime(s.AvgSector1), $"{s.TimeLossSector1:F3}"));
            sb.AppendLine(L.Get("coach.report.jack.sector_line", "2", FormatTime(s.BestSector2), FormatTime(s.AvgSector2), $"{s.TimeLossSector2:F3}"));
            sb.AppendLine(L.Get("coach.report.jack.sector_line", "3", FormatTime(s.BestSector3), FormatTime(s.AvgSector3), $"{s.TimeLossSector3:F3}"));
            sb.AppendLine(L.Get("coach.report.jack.theoretical_best", FormatTime(s.TheoreticalBest)));
            sb.AppendLine(L.Get("coach.report.jack.time_to_gain", FormatTime(a.BestLapTime - s.TheoreticalBest)));
            sb.AppendLine();
        }

        // 7. Corner-by-corner analysis (top 5 worst corners)
        if (a.CornerAnalysis?.WorstCorners != null && a.CornerAnalysis.WorstCorners.Count > 0)
        {
            sb.AppendLine(L.Get("coach.report.jack.corner_header"));
            // The session's fastest corners as one lap (CombinedLap): what these laps already show is possible
            if (a.CornerAnalysis.CombinedLapTime > 0)
            {
                sb.AppendLine(L.Get("coach.report.jack.best_corners_together", FormatTime(a.CornerAnalysis.CombinedLapTime),
                    $"{a.CornerAnalysis.CombinedGain:F3}", a.CornerAnalysis.CombinedLaps));
                if (a.CornerAnalysis.CombinedMostCorner > 0)
                    sb.AppendLine(L.Get("coach.report.jack.best_corners_most", a.CornerAnalysis.CombinedMostCorner, $"{a.CornerAnalysis.CombinedMostGain:F3}"));
            }
            foreach (var c in a.CornerAnalysis.WorstCorners)
            {
                sb.AppendLine(L.Get("coach.report.jack.corner_title", c.CornerNumber, $"{c.TimeLoss:F3}", c.Passes));
                sb.AppendLine(L.Get("coach.report.jack.corner_speeds", $"{c.AvgEntrySpeed:F0}", $"{c.AvgApexSpeed:F0}", $"{c.AvgExitSpeed:F0}", $"{c.AvgMinSpeed:F0}"));
                // A corner taken without braking (a fast kink) has no brake point, and no abrupt braking to point at
                bool braked = c.AvgBrakeDistance > 0;
                if (braked)
                    sb.AppendLine(L.Get("coach.report.jack.corner_braking", $"{c.AvgBrakeDistance:F0}", $"{c.AvgBrakePressure * 100:F0}", $"{c.AvgTrailBraking * 100:F0}"));

                // Diagnosis: what Jack finds against the best pass here. Not entry against exit speed: Jack measures the entry
                // at the brake point, so every braking corner "lost speed" (Donington 286: under all five corners)
                if (braked && c.Findings.Contains(PitCrewSharp.Core.Coaching.FindingKind.ReleaseTooEarly))
                    sb.AppendLine(L.Get("coach.report.jack.corner_abrupt_braking"));
                if (c.Findings.Contains(PitCrewSharp.Core.Coaching.FindingKind.ExitSlow) || c.Findings.Contains(PitCrewSharp.Core.Coaching.FindingKind.ThrottleLate))
                    sb.AppendLine(L.Get("coach.report.jack.corner_speed_loss"));
            }
            sb.AppendLine();
        }

        // 8. Lap-by-lap evolution
        if (a.LapTimesDetail.Count > 0)
        {
            sb.AppendLine(L.Get("coach.report.jack.lap_evolution_header"));
            foreach (var l in a.LapTimesDetail)
            {
                string delta = l.DeltaToBest == 0 ? L.Get("coach.report.jack.lap_best_marker") : $"+{l.DeltaToBest:F3}s";
                sb.AppendLine(L.Get("coach.report.jack.lap_line", l.Lap, FormatTime(l.Time), delta));
            }
        }

        return sb.ToString();
    }

    #endregion

    #region Carlo — Race Engineer

    private string FormatCarlo(SessionAnalysis a)
    {
        var sb = new StringBuilder();

        sb.AppendLine(L.Get("coach.report.carlo.header", a.Track));
        sb.AppendLine(L.Get("coach.report.carlo.car_session", a.Car, a.SessionType));
        sb.AppendLine(L.Get("coach.report.carlo.conditions", $"{a.TrackTemp:F0}", $"{a.AmbientTemp:F0}") +
            (a.RainDensity > 0.01 ? L.Get("coach.report.carlo.conditions_rain", $"{a.RainDensity * 100:F0}") : ""));
        sb.AppendLine();

        // 1. Performance overview
        sb.AppendLine(L.Get("coach.report.carlo.performance_header"));
        sb.AppendLine(L.Get("coach.report.carlo.best_lap", FormatTime(a.BestLapTime)));
        sb.AppendLine(L.Get("coach.report.carlo.consistency_mad", $"{a.LapTimeMAD:F3}", a.ConsistencyRating));
        sb.AppendLine(L.Get("coach.report.carlo.trend", a.LapTimeTrend));
        if (a.DrivingMetrics != null)
        {
            sb.AppendLine(L.Get("coach.report.carlo.max_avg_speed", $"{a.DrivingMetrics.MaxSpeed:F0}", $"{a.DrivingMetrics.AvgSpeed:F0}"));
        }
        sb.AppendLine();

        // 2. Tyre surface analysis (inner/center/outer)
        if (a.TyreSurfaceAnalysis?.Wheels != null && a.TyreSurfaceAnalysis.Wheels.Count > 0)
        {
            sb.AppendLine(L.Get("coach.report.carlo.tyre_surface_header"));
            foreach (var w in a.TyreSurfaceAnalysis.Wheels)
            {
                sb.AppendLine(L.Get("coach.report.carlo.tyre_wheel_temps", w.Wheel, $"{w.InnerTemp:F0}", $"{w.CenterTemp:F0}", $"{w.OuterTemp:F0}"));
                sb.AppendLine(L.Get("coach.report.carlo.tyre_pressure_diag", $"{w.Pressure:F1}", w.Diagnosis));
            }
            sb.AppendLine();
        }

        // 3. Tyre degradation
        if (a.TyreDegradation != null)
        {
            var td = a.TyreDegradation;
            sb.AppendLine(L.Get("coach.report.carlo.degradation_header"));
            sb.AppendLine(L.Get("coach.report.carlo.temp_trend", td.TempTrend));
            sb.AppendLine(L.Get("coach.report.carlo.total_wear", $"{td.TotalWearFL:F1}", $"{td.TotalWearFR:F1}", $"{td.TotalWearRL:F1}", $"{td.TotalWearRR:F1}"));

            float maxWear = Math.Max(Math.Max(td.TotalWearFL, td.TotalWearFR),
                                     Math.Max(td.TotalWearRL, td.TotalWearRR));
            if (maxWear > 0)
            {
                float frontTotal = (td.TotalWearFL + td.TotalWearFR) / 2;
                float rearTotal = (td.TotalWearRL + td.TotalWearRR) / 2;
                if (frontTotal > rearTotal * 1.5f)
                    sb.AppendLine(L.Get("coach.report.carlo.front_wear_faster"));
                else if (rearTotal > frontTotal * 1.5f)
                    sb.AppendLine(L.Get("coach.report.carlo.rear_wear_faster"));
            }

            // Per-lap temperature evolution
            if (td.PerLapData.Count > 3)
            {
                sb.AppendLine(L.Get("coach.report.carlo.temp_per_lap_header"));
                foreach (var lap in td.PerLapData)
                {
                    float avg = (lap.AvgTempFL + lap.AvgTempFR + lap.AvgTempRL + lap.AvgTempRR) / 4;
                    string status = avg switch
                    {
                        < 70 => L.Get("coach.report.carlo.temp_status_cold"),
                        < 80 => L.Get("coach.report.carlo.temp_status_warming"),
                        <= 105 => L.Get("coach.report.carlo.temp_status_optimal"),
                        <= 125 => L.Get("coach.report.carlo.temp_status_hot"),
                        _ => L.Get("coach.report.carlo.temp_status_critical")
                    };
                    sb.AppendLine(L.Get("coach.report.carlo.temp_lap_line", lap.Lap, $"{avg:F0}", status));
                }
            }
            sb.AppendLine();
        }

        // 4. Ride height & suspension
        if (a.RideHeightAnalysis != null)
        {
            var rh = a.RideHeightAnalysis;
            sb.AppendLine(L.Get("coach.report.carlo.ride_height_header"));
            sb.AppendLine(L.Get("coach.report.carlo.ride_avg", $"{rh.AvgFL_mm:F1}", $"{rh.AvgFR_mm:F1}", $"{rh.AvgRL_mm:F1}", $"{rh.AvgRR_mm:F1}"));
            sb.AppendLine(L.Get("coach.report.carlo.ride_min", $"{rh.MinFL_mm:F1}", $"{rh.MinFR_mm:F1}", $"{rh.MinRL_mm:F1}", $"{rh.MinRR_mm:F1}"));
            sb.AppendLine(L.Get("coach.report.carlo.ride_rake_bottoming", $"{rh.Rake_mm:F1}", $"{rh.BottomingPct:F1}"));

            if (rh.BottomingPct > 5)
                sb.AppendLine(L.Get("coach.report.carlo.significant_bottoming"));
            if (rh.Rake_mm < 0)
                sb.AppendLine(L.Get("coach.report.carlo.negative_rake"));
            sb.AppendLine();
        }

        // 5. G-forces (setup context)
        if (a.GForceAnalysis != null)
        {
            var g = a.GForceAnalysis;
            sb.AppendLine(L.Get("coach.report.carlo.gforce_header"));
            sb.AppendLine(L.Get("coach.report.carlo.gforce_lateral", $"{g.MaxLateralG:F2}"));
            sb.AppendLine(L.Get("coach.report.carlo.gforce_long", $"{g.MaxBrakingG:F2}", $"{g.MaxAccelerationG:F2}"));

            float brakeForceRatio = g.MaxBrakingG > 0 ? g.MaxBrakingG / g.MaxLateralG : 0;
            if (brakeForceRatio > 1.5f)
                sb.AppendLine(L.Get("coach.report.carlo.brake_force_ratio"));
            sb.AppendLine();
        }

        // 6. Braking data (engineering perspective)
        if (a.BrakingAnalysis != null)
        {
            var b = a.BrakingAnalysis;
            sb.AppendLine(L.Get("coach.report.carlo.brake_data_header"));
            sb.AppendLine(L.Get("coach.report.carlo.brake_overlap", $"{b.BrakeThrottleOverlapPct:F1}"));
            sb.AppendLine(L.Get("coach.report.carlo.trail_braking", $"{b.TrailBrakingRatio:F1}"));
            sb.AppendLine(L.Get("coach.report.carlo.setup_brake_bias", $"{a.SetupBrakeBias * 100:F0}"));
            sb.AppendLine(L.Get("coach.report.carlo.wings", $"{a.SetupWingFront:F0}", $"{a.SetupWingRear:F0}"));
            sb.AppendLine();
        }

        // 7. Setup recommendations
        sb.AppendLine(L.Get("coach.report.carlo.setup_header"));
        GenerateSetupRecommendations(sb, a);

        return sb.ToString();
    }

    private void GenerateSetupRecommendations(StringBuilder sb, SessionAnalysis a)
    {
        int count = 0;

        // Tyre surface recommendations
        if (a.TyreSurfaceAnalysis?.Wheels != null)
        {
            foreach (var w in a.TyreSurfaceAnalysis.Wheels)
            {
                if (w.Diagnosis.Contains("camber") || w.Diagnosis.Contains("druk"))
                {
                    sb.AppendLine($"  {++count}. {w.Wheel}: {w.Diagnosis}");
                }
            }
        }

        // Bottoming
        if (a.RideHeightAnalysis?.BottomingPct > 3)
        {
            sb.AppendLine(L.Get("coach.report.carlo.setup_ride_height", ++count, $"{a.RideHeightAnalysis.BottomingPct:F1}"));
        }

        // Degradation balance
        if (a.TyreDegradation != null)
        {
            float frontWear = (a.TyreDegradation.TotalWearFL + a.TyreDegradation.TotalWearFR) / 2;
            float rearWear = (a.TyreDegradation.TotalWearRL + a.TyreDegradation.TotalWearRR) / 2;
            if (frontWear > rearWear * 1.3f && frontWear > 1)
                sb.AppendLine(L.Get("coach.report.carlo.setup_front_wear", ++count));
            if (rearWear > frontWear * 1.3f && rearWear > 1)
                sb.AppendLine(L.Get("coach.report.carlo.setup_rear_wear", ++count));
        }

        if (count == 0)
            sb.AppendLine(L.Get("coach.report.carlo.setup_balanced"));
    }

    #endregion

    #region Fred — Commentator

    private string FormatFred(SessionAnalysis a)
    {
        var sb = new StringBuilder();

        sb.AppendLine(L.Get("coach.report.fred.header", a.Track));
        sb.AppendLine(L.Get("coach.report.fred.car", a.Car));
        sb.AppendLine();

        // Intro paragraph
        sb.AppendLine(L.Get("coach.report.fred.story_header"));
        sb.AppendLine(L.Get("coach.report.fred.intro_session", a.SessionType, a.Track));
        sb.AppendLine(L.Get("coach.report.fred.intro_laps", a.Car, a.ValidLaps.Count));
        sb.AppendLine(L.Get("coach.report.fred.intro_fastest", FormatTime(a.BestLapTime)));
        sb.AppendLine(L.Get("coach.report.fred.intro_consistency", a.ConsistencyRating.ToLower(), $"{a.LapTimeMAD:F3}"));
        sb.AppendLine();

        // Driving style paragraph
        if (a.DrivingMetrics != null)
        {
            sb.AppendLine(L.Get("coach.report.fred.style_header"));
            sb.AppendLine(L.Get("coach.report.fred.top_speed", $"{a.DrivingMetrics.MaxSpeed:F0}"));
            sb.AppendLine(L.Get("coach.report.fred.style_pcts", $"{a.DrivingMetrics.FullThrottlePct:F0}", $"{a.DrivingMetrics.BrakingPct:F0}", $"{a.DrivingMetrics.CoastingPct:F0}"));
        }

        // Ed's data analysis insert (ALINEA 2.5)
        if (a.BrakingAnalysis != null && a.GForceAnalysis != null)
        {
            sb.AppendLine();
            sb.AppendLine(L.Get("coach.report.fred.data_header"));
            sb.AppendLine(L.Get("coach.report.fred.trail_braking", $"{a.BrakingAnalysis.TrailBrakingRatio:F1}"));
            sb.AppendLine(L.Get("coach.report.fred.max_lateral_g", $"{a.GForceAnalysis.MaxLateralG:F2}"));
            sb.AppendLine(L.Get("coach.report.fred.brake_overlap", $"{a.BrakingAnalysis.BrakeThrottleOverlapPct:F1}"));
        }

        // Sector story
        if (a.SectorAnalysis != null && a.SectorAnalysis.BestSector1 > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.Get("coach.report.fred.sector_header"));

            // Find weakest sector
            float maxLoss = Math.Max(a.SectorAnalysis.TimeLossSector1,
                Math.Max(a.SectorAnalysis.TimeLossSector2, a.SectorAnalysis.TimeLossSector3));
            string weakSector = maxLoss == a.SectorAnalysis.TimeLossSector1 ? "1" :
                maxLoss == a.SectorAnalysis.TimeLossSector2 ? "2" : "3";

            sb.AppendLine(L.Get("coach.report.fred.sector_time_loss", weakSector, $"{maxLoss:F3}"));
            sb.AppendLine(L.Get("coach.report.fred.sector_theoretical", FormatTime(a.SectorAnalysis.TheoreticalBest)));
        }

        // Lap evolution narrative
        if (a.LapTimesDetail.Count >= 3)
        {
            sb.AppendLine();
            sb.AppendLine(L.Get("coach.report.fred.evolution_header"));
            var best = a.LapTimesDetail.OrderBy(l => l.Time).First();
            sb.AppendLine(L.Get("coach.report.fred.best_lap_narrative", best.Lap, FormatTime(best.Time)));
            sb.AppendLine(L.Get("coach.report.fred.session_trend", a.LapTimeTrend.ToLower()));
        }

        return sb.ToString();
    }

    #endregion

    #region Knowledge Base Context

    private string BuildKnowledgeContext(string persona, SessionAnalysis analysis)
    {
        if (_knowledgeBase == null) return "";

        var topics = new List<string>();

        switch (persona.ToLower())
        {
            case "jack":
                topics.AddRange(new[] { "braking", "racing_line", "consistency" });
                // Add car_control if crashes or off-track (matches server logic)
                if ((analysis.SafetyMetrics?.CrashCount ?? 0) > 0 || (analysis.SafetyMetrics?.OffTrackPct ?? 0) > 3)
                    topics.Add("car_control");
                // Add mental if poor improvement trend
                if (analysis.TrendDeteriorating)
                    topics.Add("mental_framework");
                topics.Add("telemetry_analysis");
                topics.AddRange(new[] { "ams2_specifics", "assetto_corsa_specifics" });
                break;

            case "carlo":
                topics.AddRange(new[] { "dampers", "springs", "anti_roll_bars", "aero_balance", "brake_setup" });
                // Add tire_management if extreme temps
                if (analysis.TyreSurfaceAnalysis?.Wheels != null)
                {
                    float maxTemp = 0, minTemp = float.MaxValue;
                    foreach (var w in analysis.TyreSurfaceAnalysis.Wheels)
                    {
                        float avg = (w.InnerTemp + w.CenterTemp + w.OuterTemp) / 3;
                        if (avg > maxTemp) maxTemp = avg;
                        if (avg < minTemp) minTemp = avg;
                    }
                    if (maxTemp > 100 || minTemp < 60)
                        topics.Add("tire_management");
                }
                // Add endurance_strategy if fuel data available
                if (analysis.FuelAnalysis?.FuelPerLap > 0)
                    topics.Add("endurance_strategy");
                topics.AddRange(new[] { "telemetry_analysis", "ams2_specifics", "assetto_corsa_specifics" });
                break;

            case "fred":
                topics.AddRange(new[] { "track_guides", "ams2_specifics", "assetto_corsa_specifics", "telemetry_analysis" });
                break;

        }

        // Rally and drift sessions (9 October 2026): their own topics, from Docs/research/rally-drift-notes.md
        string game = (analysis.GameName ?? "").ToLowerInvariant(), track = (analysis.Track ?? "").ToLowerInvariant();
        bool jack = persona.Equals("jack", StringComparison.OrdinalIgnoreCase), carlo = persona.Equals("carlo", StringComparison.OrdinalIgnoreCase);
        if (game.Contains("rally"))
        {
            if (jack) topics.Add("rally");
            if (carlo) topics.Add("rally_setup");
        }
        else if (game.Contains("beamng") || track.Contains("drift"))
        {
            if (jack) topics.Add("drifting");
            if (carlo) topics.Add("drift_setup");
        }

        return _knowledgeBase.GetMultiTopicContext(persona, topics);
    }

    #endregion

    #region System Prompts

    private string GetSystemPrompt(string persona)
    {
        string key = persona.ToLower() switch
        {
            "jack" => "coach.report.jack.system_prompt",
            "carlo" => "coach.report.carlo.system_prompt",
            "fred" => "coach.report.fred.system_prompt",
            _ => "coach.report.jack.system_prompt"
        };
        return L.Get(key);
    }

    #endregion

    #region Helpers

    private static string FormatTime(float seconds)
    {
        if (seconds <= 0) return "--:--.---";
        var mins = (int)(seconds / 60);
        var secs = seconds % 60;
        return mins > 0 ? $"{mins}:{secs:00.000}" : $"{secs:0.000}";
    }

    #endregion
}

/// <summary>
/// Output from formatting session analysis for a specific coach persona.
/// </summary>
public class CoachReport
{
    /// <summary>Formatted data summary for the AI prompt.</summary>
    public string Summary { get; set; } = "";

    /// <summary>System prompt (with optional knowledge injection).</summary>
    public string SystemPrompt { get; set; } = "";

    /// <summary>Persona name.</summary>
    public string Persona { get; set; } = "";
}
