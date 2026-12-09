using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Extracts summary statistics from the local SQLite database
/// for use as AI context in chat and analysis.
/// Enhanced with live telemetry snapshot for real-time coaching context.
/// </summary>
public class RaceDataSummarizer
{
    private readonly LocalTelemetryStore _store;

    // Live session snapshot (updated every ~5 seconds from MainWindow)
    private TelemetryData? _liveTelemetry;
    private TrackLayout? _liveTrack;
    private CornerAnalysisEngine? _liveCornerAnalysis;
    private CoachingEngine? _liveCoachingEngine;

    public RaceDataSummarizer(LocalTelemetryStore store)
    {
        _store = store;
    }

    /// <summary>
    /// Update the live session snapshot for AI chat context.
    /// Called from MainWindow.OnTelemetryTick every ~5 seconds.
    /// </summary>
    public void SetLiveSession(TelemetryData telemetry, TrackLayout? track, CornerAnalysisEngine? corners, CoachingEngine? coaching)
    {
        _liveTelemetry = telemetry;
        _liveTrack = track;
        _liveCornerAnalysis = corners;
        _liveCoachingEngine = coaching;
    }

    /// <summary>
    /// Generate a concise text summary of the driver's recent performance
    /// </summary>
    public string GetDriverSummary()
    {
        if (!_store.IsInitialized) return L.Get("race.no_data");

        var sb = new System.Text.StringBuilder();
        var sessions = _store.GetAllSessions();

        sb.AppendLine(L.Get("race.driver_profile_header"));
        sb.AppendLine(L.Get("race.total_sessions", sessions.Count));

        // Group by track for overview
        var byTrack = sessions.GroupBy(s => s.Track).ToList();
        sb.AppendLine(L.Get("race.tracks_driven", byTrack.Count));

        if (sessions.Count > 0)
        {
            // Show last 5 sessions with lap data
            sb.AppendLine(L.Get("race.recent_sessions_header"));
            foreach (var s in sessions.Take(5))
            {
                sb.AppendLine($"- {s.Track} / {s.Car} / {s.SessionType}");
                sb.AppendLine(L.Get("race.session_date", $"{s.StartedAt:g}"));

                var laps = _store.GetLapTimesForSession(s.Id);
                if (laps.Count > 0)
                {
                    var validLaps = laps.Where(l => l.Valid && l.LapTime > 0).ToList();
                    if (validLaps.Count > 0)
                    {
                        var bestLap = validLaps.Min(l => l.LapTime);
                        var avgLap = validLaps.Average(l => l.LapTime);
                        sb.AppendLine(L.Get("race.laps_best_avg", laps.Count, FormatTime(bestLap), FormatTime((float)avgLap)));
                    }
                }
            }

            // Per-track best times
            sb.AppendLine(L.Get("race.best_times_header"));
            foreach (var group in byTrack)
            {
                var allLaps = group.SelectMany(s => _store.GetLapTimesForSession(s.Id))
                    .Where(l => l.Valid && l.LapTime > 0).ToList();
                if (allLaps.Count > 0)
                {
                    var best = allLaps.Min(l => l.LapTime);
                    sb.AppendLine(L.Get("race.track_best_time", group.Key, FormatTime(best), allLaps.Count));
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Generate a summary filtered to a specific track
    /// </summary>
    public string GetDriverSummaryForTrack(string trackName)
    {
        if (!_store.IsInitialized) return L.Get("race.no_data");

        var sessions = _store.GetAllSessions()
            .Where(s => s.Track == trackName)
            .ToList();

        if (sessions.Count == 0)
            return L.Get("race.no_sessions_for_track", trackName);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(L.Get("race.track_analysis_header", trackName));
        sb.AppendLine(L.Get("race.session_count", sessions.Count));

        foreach (var s in sessions)
        {
            sb.AppendLine($"\n- {s.Car} / {s.SessionType}");
            sb.AppendLine(L.Get("race.session_date", $"{s.StartedAt:g}"));

            var laps = _store.GetLapTimesForSession(s.Id);
            if (laps.Count > 0)
            {
                var validLaps = laps.Where(l => l.Valid && l.LapTime > 0).ToList();
                if (validLaps.Count > 0)
                {
                    var bestLap = validLaps.Min(l => l.LapTime);
                    var avgLap = validLaps.Average(l => l.LapTime);
                    var worstLap = validLaps.Max(l => l.LapTime);
                    var consistency = validLaps.Count > 1
                        ? validLaps.Average(l => Math.Abs(l.LapTime - (float)avgLap))
                        : 0;
                    sb.AppendLine(L.Get("race.laps_total_valid", laps.Count, validLaps.Count));
                    sb.AppendLine(L.Get("race.best_avg_worst", FormatTime(bestLap), FormatTime((float)avgLap), FormatTime(worstLap)));
                    sb.AppendLine(L.Get("race.consistency_mad", $"{consistency:F3}"));
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Get context for a specific persona based on what data is relevant to them
    /// </summary>
    public string GetPersonaContext(string persona)
    {
        if (!_store.IsInitialized) return "";

        return persona switch
        {
            "Jack" => GetDrivingContext(),
            "Carlo" => GetEngineerContext(),
            "Fred" => GetCommentatorContext(),
            _ => GetDriverSummary()
        };
    }

    private string GetDrivingContext()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(L.Get("race.driving_style_header"));

        // Live session data (real-time)
        if (_liveTelemetry != null)
        {
            sb.AppendLine(L.Get("race.current_session", _liveTelemetry.TrackName, _liveTelemetry.CarName));
            sb.AppendLine(L.Get("race.session_type", _liveTelemetry.SessionState));
            sb.AppendLine(L.Get("race.lap_speed", _liveTelemetry.CurrentLap, $"{_liveTelemetry.SpeedKph:F0}"));
            sb.AppendLine(L.Get("race.best_lap_last_lap", FormatTime(_liveTelemetry.BestLapTime), FormatTime(_liveTelemetry.LastLapTime)));

            if (_liveTelemetry.SessionTimeRemaining > 0)
                sb.AppendLine(L.Get("race.session_time_remaining", $"{_liveTelemetry.SessionTimeRemaining / 60:F0}"));
            if (_liveTelemetry.LapsInEvent > 0)
                sb.AppendLine(L.Get("race.session_laps", _liveTelemetry.CurrentLap, _liveTelemetry.LapsInEvent));
        }

        // Corner analysis data
        if (_liveTrack != null && _liveTrack.Corners.Count > 0)
        {
            sb.AppendLine(L.Get("race.corners_analysis_header", _liveTrack.Corners.Count));

            if (_liveCornerAnalysis != null && _liveCornerAnalysis.AnalysisReady)
            {
                // Focus corners first
                foreach (var cornerNum in _liveCornerAnalysis.FocusCorners)
                {
                    var analysis = _liveCornerAnalysis.CurrentAnalysis.FirstOrDefault(a => a.CornerNumber == cornerNum);
                    var corner = _liveTrack.Corners.FirstOrDefault(c => c.CornerNumber == cornerNum);
                    if (analysis != null && corner != null)
                    {
                        sb.AppendLine(L.Get("race.focus_corner", cornerNum, corner.CornerType, corner.Direction));
                        sb.AppendLine(L.Get("race.corner_issue", analysis.PrimaryIssue));
                        sb.AppendLine(L.Get("race.corner_advice", analysis.Suggestion));
                        sb.AppendLine(L.Get("race.corner_times", $"{analysis.BestTime:F3}", $"{analysis.AverageTime:F3}", $"{analysis.TimeLostVsBest:F3}"));
                        sb.AppendLine(L.Get("race.corner_braking", $"{analysis.AverageBrakePoint:F0}", $"{analysis.OptimalBrakePoint:F0}", $"{analysis.BrakePointDelta:F0}"));
                    }
                }

                // Other corners summary
                var otherCorners = _liveCornerAnalysis.CurrentAnalysis
                    .Where(a => !_liveCornerAnalysis.FocusCorners.Contains(a.CornerNumber))
                    .OrderBy(a => a.CornerNumber).ToList();
                if (otherCorners.Count > 0)
                {
                    sb.AppendLine(L.Get("race.other_corners"));
                    foreach (var a in otherCorners)
                    {
                        sb.AppendLine(L.Get("race.corner_summary", a.CornerNumber, a.PrimaryIssue, $"{a.TimeLostVsBest:F3}"));
                    }
                }
            }
            else
            {
                sb.AppendLine(L.Get("race.corner_analysis_loading"));
            }
        }

        // Historical data (last 3 sessions) with research-tuned consistency analysis
        var sessions = _store.GetAllSessions();
        if (sessions.Count > 0)
        {
            sb.AppendLine(L.Get("race.recent_sessions_driving_header"));
            foreach (var s in sessions.Take(3))
            {
                var laps = _store.GetLapTimesForSession(s.Id);
                if (laps.Count < 2) continue;

                var validLaps = laps.Where(l => l.Valid && l.LapTime > 0).ToList();
                if (validLaps.Count == 0) continue;

                var best = validLaps.Min(l => l.LapTime);
                var worst = validLaps.Max(l => l.LapTime);
                var avg = validLaps.Average(l => l.LapTime);
                var mad = validLaps.Select(l => Math.Abs(l.LapTime - (float)avg)).Average();
                // Research-tuned consistency rating
                string consistencyRating = mad switch
                {
                    < 0.10f => L.Get("race.consistency_elite"),
                    < 0.30f => L.Get("race.consistency_good"),
                    < 0.50f => L.Get("race.consistency_average"),
                    < 1.0f => L.Get("race.consistency_weak"),
                    _ => L.Get("race.consistency_very_weak")
                };

                sb.AppendLine($"\n{s.Track} ({s.SessionType}):");
                sb.AppendLine(L.Get("race.laps_best_worst", validLaps.Count, FormatTime(best), FormatTime(worst)));
                sb.AppendLine(L.Get("race.avg_mad_consistency", FormatTime((float)avg), $"{mad:F3}", consistencyRating));
            }
        }

        return sb.ToString();
    }

    private string GetEngineerContext()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(L.Get("race.technical_data_header"));

        if (_liveTelemetry != null)
        {
            var t = _liveTelemetry;

            // Session context
            sb.AppendLine(L.Get("race.current_session", t.TrackName, t.CarName));
            sb.AppendLine(L.Get("race.engineer_session_type", t.SessionState));
            sb.AppendLine(L.Get("race.engineer_lap", t.CurrentLap));

            if (t.SessionTimeRemaining > 0)
                sb.AppendLine(L.Get("race.remaining_session_time", $"{t.SessionTimeRemaining / 60:F1}"));
            if (t.LapsInEvent > 0)
                sb.AppendLine(L.Get("race.laps_in_event", t.CurrentLap, t.LapsInEvent));

            // Carlo's eigen strategie (raceplan, verbruik, stops): dezelfde cijfers
            // als die hij over de radio geeft, zodat de chat niet iets anders zegt.
            if (_liveCoachingEngine?.CarloStrategyContext() is { Length: > 0 } strategy)
            {
                sb.AppendLine("Race strategy (your own calculation, use these numbers):");
                sb.AppendLine(strategy);
            }

            // Tyre temperatures (research-tuned windows: cold <70, optimal 80-105, hot >110, critical >125)
            sb.AppendLine(L.Get("race.tyre_temps_header"));
            string[] tyrePos = { L.Get("race.tyre_pos_fl"), L.Get("race.tyre_pos_fr"), L.Get("race.tyre_pos_rl"), L.Get("race.tyre_pos_rr") };
            for (int i = 0; i < 4; i++)
            {
                if (t.TyreTemp.Length > i)
                {
                    string status = t.TyreTemp[i] switch
                    {
                        < 70 => L.Get("race.tyre_cold"),
                        < 80 => L.Get("race.tyre_warming"),
                        <= 105 => L.Get("race.tyre_optimal"),
                        <= 110 => L.Get("race.tyre_warm"),
                        <= 125 => L.Get("race.tyre_overheated"),
                        _ => L.Get("race.tyre_critical_overheated")
                    };
                    sb.AppendLine(L.Get("race.tyre_temp_value", tyrePos[i], $"{t.TyreTemp[i]:F0}", status));
                }
            }
            // Left-right temperature analysis per axle
            if (t.TyreTemp.Length >= 4)
            {
                float frontDelta = Math.Abs(t.TyreTemp[0] - t.TyreTemp[1]);
                float rearDelta = Math.Abs(t.TyreTemp[2] - t.TyreTemp[3]);
                if (frontDelta > 8 || rearDelta > 8)
                {
                    sb.AppendLine(L.Get("race.temp_asymmetry", $"{frontDelta:F0}", $"{rearDelta:F0}"));
                    if (frontDelta > 15 || rearDelta > 15)
                        sb.AppendLine(L.Get("race.camber_pressure_issue"));
                }
            }

            // Tyre wear (research: cliff at 55-65% soft, 65-75% medium)
            if (t.TyreWear != null && t.TyreWear.Length >= 4)
            {
                sb.AppendLine(L.Get("race.tyre_wear_header"));
                for (int i = 0; i < 4; i++)
                {
                    float wearPct = (1.0f - t.TyreWear[i]) * 100f;
                    string condition = wearPct switch
                    {
                        < 20 => L.Get("race.wear_new"),
                        < 40 => L.Get("race.wear_good"),
                        < 55 => L.Get("race.wear_monitor"),
                        < 65 => L.Get("race.wear_cliff_zone"),
                        < 80 => L.Get("race.wear_past_cliff"),
                        _ => L.Get("race.wear_dangerous")
                    };
                    sb.AppendLine(L.Get("race.tyre_wear_value", tyrePos[i], $"{wearPct:F0}", condition));
                }
                // Uneven wear check
                float frontWearDelta = Math.Abs((1-t.TyreWear[0]) - (1-t.TyreWear[1])) * 100f;
                float rearWearDelta = Math.Abs((1-t.TyreWear[2]) - (1-t.TyreWear[3])) * 100f;
                if (frontWearDelta > 10 || rearWearDelta > 10)
                    sb.AppendLine(L.Get("race.uneven_wear", $"{frontWearDelta:F0}", $"{rearWearDelta:F0}"));
            }

            // Tyre wear per lap (from coaching engine)
            if (_liveCoachingEngine != null)
            {
                var wearPerLap = _liveCoachingEngine.TyreWearPerLap;
                if (wearPerLap != null && wearPerLap.Any(w => w > 0))
                {
                    sb.AppendLine(L.Get("race.wear_per_lap"));
                    for (int i = 0; i < 4 && i < wearPerLap.Length; i++)
                    {
                        if (wearPerLap[i] > 0)
                            sb.AppendLine(L.Get("race.wear_per_lap_value", tyrePos[i], $"{wearPerLap[i] * 100:F2}"));
                    }
                }
            }

            // Brake temperatures (research: optimal 350-500, fade 600, critical 700, failure 800)
            if (t.BrakeTemp != null && t.BrakeTemp.Length >= 4)
            {
                sb.AppendLine(L.Get("race.brake_temps_header"));
                for (int i = 0; i < 4; i++)
                {
                    string status = t.BrakeTemp[i] switch
                    {
                        < 200 => L.Get("race.brake_cold"),
                        < 350 => L.Get("race.brake_warming"),
                        <= 500 => L.Get("race.brake_optimal"),
                        <= 600 => L.Get("race.brake_warm"),
                        <= 700 => L.Get("race.brake_high"),
                        <= 800 => L.Get("race.brake_critical"),
                        _ => L.Get("race.brake_danger")
                    };
                    sb.AppendLine(L.Get("race.brake_temp_value", tyrePos[i], $"{t.BrakeTemp[i]:F0}", status));
                }
                // Front-rear bias analysis
                float frontBrakeAvg = (t.BrakeTemp[0] + t.BrakeTemp[1]) / 2;
                float rearBrakeAvg = (t.BrakeTemp[2] + t.BrakeTemp[3]) / 2;
                if (Math.Abs(frontBrakeAvg - rearBrakeAvg) > 50)
                {
                    string biasNote = rearBrakeAvg > frontBrakeAvg
                        ? L.Get("race.brake_bias_rear")
                        : L.Get("race.brake_bias_front");
                    sb.AppendLine(L.Get("race.brake_bias_analysis", $"{frontBrakeAvg:F0}", $"{rearBrakeAvg:F0}", biasNote));
                }
            }

            // Fuel
            sb.AppendLine(L.Get("race.fuel_header"));
            sb.AppendLine(L.Get("race.fuel_current_level", $"{t.FuelLiters:F1}", $"{t.FuelLevel * 100:F0}"));
            sb.AppendLine(L.Get("race.fuel_tank_capacity", $"{t.FuelCapacity:F0}"));

            if (_liveCoachingEngine != null && _liveCoachingEngine.FuelPerLap > 0)
            {
                float fuelPerLapLiters = _liveCoachingEngine.FuelPerLap * t.FuelCapacity;
                float remainingLaps = t.FuelLevel / _liveCoachingEngine.FuelPerLap;
                sb.AppendLine(L.Get("race.fuel_per_lap", $"{fuelPerLapLiters:F2}", $"{_liveCoachingEngine.FuelPerLap * 100:F2}"));
                sb.AppendLine(L.Get("race.fuel_remaining_laps", $"{remainingLaps:F1}"));

                // Compare with session remaining
                if (t.LapsInEvent > 0 && t.CurrentLap > 0)
                {
                    float sessionRemainingLaps = t.LapsInEvent - t.CurrentLap;
                    bool canFinish = remainingLaps >= sessionRemainingLaps;
                    sb.AppendLine(L.Get("race.session_remaining_laps", $"{sessionRemainingLaps:F0}"));
                    sb.AppendLine(canFinish ? L.Get("race.can_finish_yes") : L.Get("race.can_finish_no"));
                }
            }

            // Ride heights & suspension
            if (t.RideHeight != null && t.RideHeight.Length >= 4)
            {
                sb.AppendLine(L.Get("race.ride_height_header"));
                for (int i = 0; i < 4; i++)
                {
                    sb.AppendLine(L.Get("race.ride_height_value", tyrePos[i], $"{t.RideHeight[i] * 1000:F1}"));
                }
            }

            // Setup data
            sb.AppendLine(L.Get("race.setup_header"));
            sb.AppendLine(L.Get("race.brake_distribution", $"{t.BrakeBias * 100:F0}"));
            if (t.Wings != null && t.Wings.Length >= 2)
                sb.AppendLine(L.Get("race.wings", $"{t.Wings[0]:F0}", $"{t.Wings[1]:F0}"));
            sb.AppendLine(L.Get("race.abs_tc", t.AntiLockSetting, t.TractionControlSetting));

            // Weather with grip impact analysis
            sb.AppendLine(L.Get("race.conditions_header"));
            sb.AppendLine(L.Get("race.ambient_temp", $"{t.AmbientTemp:F0}"));
            sb.AppendLine(L.Get("race.track_temp", $"{t.TrackTemp:F0}"));
            if (t.RainDensity > 0.01f)
            {
                string rainLevel = t.RainDensity switch
                {
                    < 0.15f => L.Get("race.rain_light"),
                    < 0.40f => L.Get("race.rain_wet"),
                    < 0.70f => L.Get("race.rain_heavy"),
                    _ => L.Get("race.rain_extreme")
                };
                sb.AppendLine(L.Get("race.rain_value", $"{t.RainDensity * 100:F0}", rainLevel));
            }
            if (t.WindSpeed > 0)
                sb.AppendLine(L.Get("race.wind_value", $"{t.WindSpeed:F0}") + (t.WindSpeed > 5 ? L.Get("race.wind_noticeable") : ""));
        }
        else
        {
            sb.AppendLine(L.Get("race.no_active_session"));
            sb.AppendLine(GetDriverSummary());
        }

        return sb.ToString();
    }

    private string GetCommentatorContext()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(L.Get("race.race_overview_header"));

        // Live session context
        if (_liveTelemetry != null)
        {
            var t = _liveTelemetry;
            sb.AppendLine(L.Get("race.live_session", t.TrackName, t.CarName));
            sb.AppendLine(L.Get("race.position", t.Position, t.NumParticipants));
            sb.AppendLine(L.Get("race.commentator_lap_speed", t.CurrentLap, $"{t.SpeedKph:F0}"));
            sb.AppendLine(L.Get("race.commentator_best_lap", FormatTime(t.BestLapTime)));

            if (t.Participants != null)
            {
                var active = t.Participants.Where(p => p.IsActive).OrderBy(p => p.RacePosition).ToList();
                if (active.Count > 1)
                {
                    sb.AppendLine(L.Get("race.driver_count", active.Count));
                    var top3 = active.Take(3);
                    sb.AppendLine(L.Get("race.top_3", string.Join(", ", top3.Select(p => $"P{p.RacePosition} {p.Name}"))));
                }
            }
        }

        var sessions = _store.GetAllSessions();
        sb.AppendLine(L.Get("race.commentator_total_sessions", sessions.Count));

        var tracks = sessions.Select(s => s.Track).Distinct().ToList();
        sb.AppendLine(L.Get("race.tracks_list", string.Join(", ", tracks)));

        var cars = sessions.Select(s => s.Car).Distinct().ToList();
        sb.AppendLine(L.Get("race.cars_list", string.Join(", ", cars)));

        return sb.ToString();
    }

    private static string FormatTime(float seconds)
    {
        if (seconds <= 0) return "--:--.---";
        var mins = (int)(seconds / 60);
        var secs = seconds % 60;
        return mins > 0 ? $"{mins}:{secs:00.000}" : $"{secs:0.000}";
    }
}
