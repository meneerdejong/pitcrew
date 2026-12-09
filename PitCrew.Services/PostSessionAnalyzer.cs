using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Data.Common;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Post-session telemetry analysis engine — C# port of session_analyzer.py.
/// Queries the local SQLite database and computes deep metrics for coaching.
/// Works fully offline using stored telemetry data.
/// </summary>
public class PostSessionAnalyzer
{
    private const float MsToKmh = 3.6f;

    /// <summary>A tyre pressure in bar from what the game gave: kPa (AMS2, LMU: about 150-250), psi (AC: about 20-35) or bar.</summary>
    internal static float PressureBar(float value) => value switch
    {
        > 60f => value / 100f,
        > 8f => value * 0.0689476f,
        _ => value,
    };

    private readonly LocalTelemetryStore _store;

    public PostSessionAnalyzer(LocalTelemetryStore store)
    {
        _store = store;
    }

    /// <summary>
    /// Run full post-session analysis on a completed session.
    /// Returns a dictionary of analysis results matching the server's session_analyzer output.
    /// </summary>
    public SessionAnalysis AnalyzeSession(long sessionId)
    {
        var analysis = new SessionAnalysis { SessionId = sessionId };

        using var connection = _store.CreateReadConnection();
        connection.Open();

        // Load session metadata
        LoadSessionMeta(connection, sessionId, analysis);

        // Load lap times
        var lapTimes = LoadLapTimes(connection, sessionId);
        analysis.LapTimes = lapTimes;
        analysis.ValidLaps = lapTimes.Where(l => l.Valid).ToList();

        if (analysis.ValidLaps.Count == 0)
        {
            analysis.HasData = false;
            return analysis;
        }

        analysis.HasData = true;

        // Compute total frames for percentage calculations
        long totalFrames = CountTelemetryFrames(connection, sessionId);
        analysis.TotalFrames = totalFrames;

        // Core lap time statistics
        ComputeLapTimeStats(analysis);

        // Before the safety metrics: crashes per hour need it (it came last and the rate was always 0)
        try { analysis.DurationMinutes = CalcDurationMinutes(connection, sessionId, analysis); } catch { }

        // === ENHANCED TELEMETRY ANALYSIS ===
        try { analysis.BrakingAnalysis = CalcBrakingAnalysis(connection, sessionId); } catch { }
        try { analysis.ThrottleAnalysis = CalcThrottleAnalysis(connection, sessionId, totalFrames); } catch { }
        try { analysis.SteeringAnalysis = CalcSteeringAnalysis(connection, sessionId); } catch { }
        try { analysis.GForceAnalysis = CalcGForceAnalysis(connection, sessionId); } catch { }
        try { analysis.TyreDegradation = CalcTyreDegradation(connection, sessionId, analysis.ValidLaps); } catch { }
        try { analysis.RideHeightAnalysis = CalcRideHeightAnalysis(connection, sessionId); } catch { }
        try { analysis.TyreSurfaceAnalysis = CalcTyreSurfaceAnalysis(connection, sessionId); } catch { }
        try { analysis.DrivingMetrics = CalcDrivingMetrics(connection, sessionId, totalFrames); } catch { }
        try { analysis.SectorAnalysis = CalcSectorAnalysis(connection, sessionId); } catch { }
        try { analysis.CornerAnalysis = CalcCornerAnalysis(sessionId); } catch { }
        try { analysis.SafetyMetrics = CalcSafetyMetrics(connection, sessionId, analysis); } catch { }
        try { analysis.BrakeTemperatures = CalcBrakeTemperatures(connection, sessionId); } catch { }
        try { analysis.FuelAnalysis = CalcFuelAnalysis(connection, sessionId, analysis); } catch { }

        return analysis;
    }

    #region Session Metadata

    private void LoadSessionMeta(DbConnection conn, long sessionId, SessionAnalysis analysis)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT track, car, session_type, game_name, started_at, ended_at, " +
            "setup_brake_bias, setup_wing_front, setup_wing_rear, setup_fuel_capacity, " +
            "weather_ambient_temp, weather_track_temp, weather_rain_density, track_length, " +
            "setup_tyre_pressure_fl, setup_tyre_pressure_fr, setup_tyre_pressure_rl, setup_tyre_pressure_rr, " +
            "setup_anti_lock, setup_traction_control, " +
            "setup_ride_height_fl, setup_ride_height_fr, setup_ride_height_rl, setup_ride_height_rr " +
            "FROM sessions WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", sessionId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            analysis.Track = reader.GetString(0);
            analysis.Car = reader.GetString(1);
            analysis.SessionType = reader.GetString(2);
            analysis.GameName = reader.IsDBNull(3) ? "" : reader.GetString(3);
            analysis.StartedAt = reader.GetString(4);
            analysis.EndedAt = reader.IsDBNull(5) ? null : reader.GetString(5);
            analysis.SetupBrakeBias = reader.IsDBNull(6) ? 0 : reader.GetFloat(6);
            analysis.SetupWingFront = reader.IsDBNull(7) ? 0 : reader.GetFloat(7);
            analysis.SetupWingRear = reader.IsDBNull(8) ? 0 : reader.GetFloat(8);
            analysis.FuelCapacity = reader.IsDBNull(9) ? 0 : reader.GetFloat(9);
            analysis.AmbientTemp = reader.IsDBNull(10) ? 0 : reader.GetFloat(10);
            analysis.TrackTemp = reader.IsDBNull(11) ? 0 : reader.GetFloat(11);
            analysis.RainDensity = reader.IsDBNull(12) ? 0 : reader.GetFloat(12);
            analysis.TrackLength = reader.IsDBNull(13) ? 0 : reader.GetFloat(13);
            analysis.SetupTyrePressureFL = reader.IsDBNull(14) ? 0 : reader.GetFloat(14);
            analysis.SetupTyrePressureFR = reader.IsDBNull(15) ? 0 : reader.GetFloat(15);
            analysis.SetupTyrePressureRL = reader.IsDBNull(16) ? 0 : reader.GetFloat(16);
            analysis.SetupTyrePressureRR = reader.IsDBNull(17) ? 0 : reader.GetFloat(17);
            analysis.SetupAntiLock = reader.IsDBNull(18) ? 0 : reader.GetInt32(18);
            analysis.SetupTractionControl = reader.IsDBNull(19) ? 0 : reader.GetInt32(19);
            analysis.SetupRideHeightFL = reader.IsDBNull(20) ? 0 : reader.GetFloat(20);
            analysis.SetupRideHeightFR = reader.IsDBNull(21) ? 0 : reader.GetFloat(21);
            analysis.SetupRideHeightRL = reader.IsDBNull(22) ? 0 : reader.GetFloat(22);
            analysis.SetupRideHeightRR = reader.IsDBNull(23) ? 0 : reader.GetFloat(23);
        }
    }

    private List<LapTimeEntry> LoadLapTimes(DbConnection conn, long sessionId)
    {
        var laps = new List<LapTimeEntry>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT lap_number, lap_time, sector1, sector2, sector3, valid " +
            "FROM lap_times WHERE session_id = @sid ORDER BY lap_number";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            laps.Add(new LapTimeEntry
            {
                LapNumber = reader.GetInt32(0),
                LapTime = reader.GetFloat(1),
                Sector1 = reader.IsDBNull(2) ? 0 : reader.GetFloat(2),
                Sector2 = reader.IsDBNull(3) ? 0 : reader.GetFloat(3),
                Sector3 = reader.IsDBNull(4) ? 0 : reader.GetFloat(4),
                Valid = reader.GetBoolean(5)
            });
        }
        return laps;
    }

    private long CountTelemetryFrames(DbConnection conn, long sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM telemetry WHERE session_id = @sid";
        cmd.Parameters.AddWithValue("@sid", sessionId);
        return (long)cmd.ExecuteScalar()!;
    }

    #endregion

    #region Lap Time Statistics

    private void ComputeLapTimeStats(SessionAnalysis analysis)
    {
        var valid = analysis.ValidLaps;
        if (valid.Count == 0) return;

        var times = valid.Select(l => l.LapTime).ToList();
        analysis.BestLapTime = times.Min();
        analysis.WorstLapTime = times.Max();
        analysis.AvgLapTime = (float)times.Average();

        // Consistency the way Jack measures it while driving (CoachingEngine): over the laps within 2 % of the best. A lap
        // the game calls valid can still be an out-lap, a standing start, a pit stop or a spin: on the server 21 % of valid
        // laps were more than 7 % off their session's best (21 October 2026), and over all of them 87 % of sessions came
        // out "very weak" while Jack had told the same drivers they were consistent.
        float best = analysis.BestLapTime;
        var comparable = times.Where(t => t <= best * 1.07f).ToList();
        var close = times.Where(t => t <= best * 1.02f).ToList();
        var forConsistency = close.Count >= 3 ? close : comparable;
        float mean = (float)forConsistency.Average();
        analysis.LapTimeMAD = (float)forConsistency.Select(t => Math.Abs(t - mean)).Average();
        analysis.ConsistencyLaps = forConsistency.Count;
        float cmean = (float)comparable.Average();
        analysis.LapTimeStd = MathF.Sqrt((float)comparable.Select(t => (t - cmean) * (t - cmean)).Average());

        // Consistency rating (matching CoachingEngine thresholds)
        analysis.ConsistencyRating = analysis.LapTimeMAD switch
        {
            < 0.10f => L.Get("ui.analysis.cons_elite"),
            < 0.30f => L.Get("ui.analysis.cons_good"),
            < 0.50f => L.Get("ui.analysis.cons_average"),
            < 1.0f => L.Get("ui.analysis.cons_weak"),
            _ => L.Get("ui.analysis.cons_very_weak")
        };

        // Lap time trend (improving, stable, degrading), over the comparable laps in the order they were driven
        var inOrder = valid.Where(l => l.LapTime <= best * 1.07f).Select(l => l.LapTime).ToList();
        if (inOrder.Count >= 4)
        {
            int half = inOrder.Count / 2;
            var firstHalf = inOrder.Take(half).Average();
            var secondHalf = inOrder.Skip(half).Average();
            float delta = (float)(secondHalf - firstHalf);
            analysis.LapTimeTrendSeconds = delta;

            if (delta < -0.3f) analysis.LapTimeTrend = L.Get("ui.analysis.trend_improving");
            else if (delta > 0.3f) analysis.LapTimeTrend = L.Get("ui.analysis.trend_deteriorating");
            else analysis.LapTimeTrend = L.Get("ui.analysis.trend_stable");
        }

        // Per-lap detail
        analysis.LapTimesDetail = valid.Select(l => new LapDetail
        {
            Lap = l.LapNumber,
            Time = l.LapTime,
            DeltaToBest = l.LapTime - analysis.BestLapTime,
            Sector1 = l.Sector1,
            Sector2 = l.Sector2,
            Sector3 = l.Sector3
        }).ToList();
    }

    #endregion

    #region Braking Analysis

    private BrakingAnalysisResult CalcBrakingAnalysis(DbConnection conn, long sessionId)
    {
        var result = new BrakingAnalysisResult();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT AVG(brake), MAX(brake),
                   SUM(CASE WHEN brake > 0.05 AND ABS(steering) > 0.05 THEN 1 ELSE 0 END) as trail_count,
                   SUM(CASE WHEN brake > 0.05 THEN 1 ELSE 0 END) as brake_count,
                   SUM(CASE WHEN brake > 0.8 THEN 1 ELSE 0 END) as heavy_count,
                   SUM(CASE WHEN brake > 0.3 AND brake <= 0.8 THEN 1 ELSE 0 END) as medium_count,
                   SUM(CASE WHEN brake > 0.05 AND brake <= 0.3 THEN 1 ELSE 0 END) as light_count,
                   COUNT(*) as total
            FROM telemetry WHERE session_id = @sid AND speed > 10";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            result.AvgBrakePressure = GetFloatSafe(reader, 0);
            result.MaxBrakePressure = GetFloatSafe(reader, 1);
            long trailCount = GetLongSafe(reader, 2);
            long brakeCount = GetLongSafe(reader, 3);
            long heavyCount = GetLongSafe(reader, 4);
            long mediumCount = GetLongSafe(reader, 5);
            long lightCount = GetLongSafe(reader, 6);
            long total = GetLongSafe(reader, 7);

            result.TrailBrakingRatio = brakeCount > 0 ? (float)trailCount / brakeCount * 100 : 0;
            result.HeavyBrakingPct = total > 0 ? (float)heavyCount / total * 100 : 0;
            result.MediumBrakingPct = total > 0 ? (float)mediumCount / total * 100 : 0;
            result.LightBrakingPct = total > 0 ? (float)lightCount / total * 100 : 0;
        }

        // Brake-steer overlap (throttle-brake overlap counted separately)
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = @"
            SELECT SUM(CASE WHEN brake > 0.1 AND throttle > 0.1 THEN 1 ELSE 0 END),
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10";
        cmd2.Parameters.AddWithValue("@sid", sessionId);

        using var reader2 = cmd2.ExecuteReader();
        if (reader2.Read())
        {
            long overlap = GetLongSafe(reader2, 0);
            long total = GetLongSafe(reader2, 1);
            result.BrakeThrottleOverlapPct = total > 0 ? (float)overlap / total * 100 : 0;
        }

        return result;
    }

    #endregion

    #region Throttle Analysis

    private ThrottleAnalysisResult CalcThrottleAnalysis(DbConnection conn, long sessionId, long totalFrames)
    {
        var result = new ThrottleAnalysisResult();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT SUM(CASE WHEN throttle > 0.95 THEN 1 ELSE 0 END) as full_throttle,
                   SUM(CASE WHEN throttle > 0.3 AND throttle <= 0.95 THEN 1 ELSE 0 END) as partial,
                   SUM(CASE WHEN throttle > 0.05 AND throttle <= 0.3 THEN 1 ELSE 0 END) as light,
                   SUM(CASE WHEN throttle <= 0.05 AND brake <= 0.05 THEN 1 ELSE 0 END) as coasting,
                   AVG(CASE WHEN throttle > 0.05 THEN throttle ELSE NULL END) as avg_when_accel,
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            long fullThrottle = GetLongSafe(reader, 0);
            long partial = GetLongSafe(reader, 1);
            long light = GetLongSafe(reader, 2);
            long coasting = GetLongSafe(reader, 3);
            result.AvgThrottleWhenAccelerating = GetFloatSafe(reader, 4);
            long total = GetLongSafe(reader, 5);

            if (total > 0)
            {
                result.FullThrottlePct = (float)fullThrottle / total * 100;
                result.PartialThrottlePct = (float)partial / total * 100;
                result.LightThrottlePct = (float)light / total * 100;
                result.CoastingPct = (float)coasting / total * 100;
            }
        }

        return result;
    }

    #endregion

    #region Steering Analysis

    private SteeringAnalysisResult CalcSteeringAnalysis(DbConnection conn, long sessionId)
    {
        var result = new SteeringAnalysisResult();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT MAX(ABS(steering)), AVG(ABS(steering)),
                   SUM(CASE WHEN steering > 0.05 THEN 1 ELSE 0 END) as right_count,
                   SUM(CASE WHEN steering < -0.05 THEN 1 ELSE 0 END) as left_count,
                   SUM(CASE WHEN ABS(steering) <= 0.05 THEN 1 ELSE 0 END) as straight_count,
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            result.MaxSteeringAngle = GetFloatSafe(reader, 0);
            result.AvgSteeringAngle = GetFloatSafe(reader, 1);
            long right = GetLongSafe(reader, 2);
            long left = GetLongSafe(reader, 3);
            long straight = GetLongSafe(reader, 4);
            long total = GetLongSafe(reader, 5);

            if (total > 0)
            {
                result.TurningRightPct = (float)right / total * 100;
                result.TurningLeftPct = (float)left / total * 100;
                result.StraightPct = (float)straight / total * 100;
            }
        }

        return result;
    }

    #endregion

    #region G-Force Analysis

    private GForceAnalysisResult CalcGForceAnalysis(DbConnection conn, long sessionId)
    {
        var result = new GForceAnalysisResult();
        // Note: local_accel_x = lateral, local_accel_y = vertical, local_accel_z = longitudinal
        // Convert m/s² to G (divide by 9.81). +z points backwards, so braking is positive and
        // accelerating negative (as on the server, session_analyzer._calc_gforce_analysis).
        const float G = 9.81f;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT MAX(ABS(local_accel_x)) / @g,
                   AVG(ABS(local_accel_x)) / @g,
                   MAX(CASE WHEN local_accel_z > 0 THEN local_accel_z ELSE 0 END) / @g,
                   MAX(CASE WHEN local_accel_z < 0 THEN ABS(local_accel_z) ELSE 0 END) / @g
            FROM telemetry WHERE session_id = @sid AND speed > 20";
        cmd.Parameters.AddWithValue("@sid", sessionId);
        cmd.Parameters.AddWithValue("@g", G);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            result.MaxLateralG = GetFloatSafe(reader, 0);
            result.AvgLateralG = GetFloatSafe(reader, 1);
            result.MaxBrakingG = GetFloatSafe(reader, 2);
            result.MaxAccelerationG = GetFloatSafe(reader, 3);
        }

        return result;
    }

    #endregion

    #region Tyre Degradation

    private TyreDegradationResult CalcTyreDegradation(DbConnection conn, long sessionId, List<LapTimeEntry> validLaps)
    {
        var result = new TyreDegradationResult();
        result.PerLapData = new List<TyreLapData>();

        foreach (var lap in validLaps)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT AVG(tyre_temp_fl), AVG(tyre_temp_fr), AVG(tyre_temp_rl), AVG(tyre_temp_rr),
                       AVG(tyre_wear_fl), AVG(tyre_wear_fr), AVG(tyre_wear_rl), AVG(tyre_wear_rr)
                FROM telemetry WHERE session_id = @sid AND lap = @lap";
            cmd.Parameters.AddWithValue("@sid", sessionId);
            // lap_times-nummer ligt één hoger dan telemetry.lap voor dezelfde ronde
            cmd.Parameters.AddWithValue("@lap", LocalTelemetryStore.ResolveTelemetryLap(conn, sessionId, lap.LapNumber, lap.LapTime));

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                result.PerLapData.Add(new TyreLapData
                {
                    Lap = lap.LapNumber,
                    AvgTempFL = GetFloatSafe(reader, 0),
                    AvgTempFR = GetFloatSafe(reader, 1),
                    AvgTempRL = GetFloatSafe(reader, 2),
                    AvgTempRR = GetFloatSafe(reader, 3),
                    // The worn fraction (older AC recordings hold the grip left, 100 = new: TyreWearScale)
                    WearFL = TyreWearScale.ToWornFraction(GetFloatSafe(reader, 4)),
                    WearFR = TyreWearScale.ToWornFraction(GetFloatSafe(reader, 5)),
                    WearRL = TyreWearScale.ToWornFraction(GetFloatSafe(reader, 6)),
                    WearRR = TyreWearScale.ToWornFraction(GetFloatSafe(reader, 7))
                });
            }
        }

        // Calculate tyre temp trend
        if (result.PerLapData.Count >= 3)
        {
            var firstThird = result.PerLapData.Take(result.PerLapData.Count / 3);
            var lastThird = result.PerLapData.Skip(result.PerLapData.Count * 2 / 3);

            float firstAvg = firstThird.Average(d => (d.AvgTempFL + d.AvgTempFR + d.AvgTempRL + d.AvgTempRR) / 4);
            float lastAvg = lastThird.Average(d => (d.AvgTempFL + d.AvgTempFR + d.AvgTempRL + d.AvgTempRR) / 4);

            result.TempTrend = (lastAvg - firstAvg) switch
            {
                > 5 => L.Get("ui.analysis.temp_rising"),
                < -3 => L.Get("ui.analysis.temp_falling"),
                _ => L.Get("ui.analysis.trend_stable")
            };
        }

        // Total wear per wheel over the session, in percent: last lap minus first lap of the worn fraction. It was first minus
        // last, which only fits AC's falling grip value: AMS2 and LMU came out negative.
        if (result.PerLapData.Count >= 2)
        {
            var first = result.PerLapData.First();
            var last = result.PerLapData.Last();
            result.TotalWearFL = Math.Max(0, last.WearFL - first.WearFL) * 100;
            result.TotalWearFR = Math.Max(0, last.WearFR - first.WearFR) * 100;
            result.TotalWearRL = Math.Max(0, last.WearRL - first.WearRL) * 100;
            result.TotalWearRR = Math.Max(0, last.WearRR - first.WearRR) * 100;
        }

        return result;
    }

    #endregion

    #region Ride Height Analysis

    private RideHeightAnalysisResult CalcRideHeightAnalysis(DbConnection conn, long sessionId)
    {
        var result = new RideHeightAnalysisResult();

        // Stored in cm. Assetto Corsa sessions recorded before 22 October 2026 hold metres (0.07..0.33): a session whose highest
        // ride height stays under 1 is metres, as no car runs below 1 cm all session.
        double highest;
        using (var max = conn.CreateCommand())
        {
            max.CommandText = @"SELECT MAX(MAX(ride_height_fl, ride_height_fr, ride_height_rl, ride_height_rr))
                                FROM telemetry WHERE session_id = @sid AND speed > 30";
            max.Parameters.AddWithValue("@sid", sessionId);
            highest = max.ExecuteScalar() is double h ? h : 0;
        }
        double toCm = highest is > 0 and < 1 ? 100 : 1;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT AVG(ride_height_fl) * 10 * @cm, AVG(ride_height_fr) * 10 * @cm,
                   AVG(ride_height_rl) * 10 * @cm, AVG(ride_height_rr) * 10 * @cm,
                   MIN(ride_height_fl) * 10 * @cm, MIN(ride_height_fr) * 10 * @cm,
                   MIN(ride_height_rl) * 10 * @cm, MIN(ride_height_rr) * 10 * @cm,
                   SUM(CASE WHEN ride_height_fl * @cm < 0.5 OR ride_height_fr * @cm < 0.5
                            OR ride_height_rl * @cm < 0.5 OR ride_height_rr * @cm < 0.5 THEN 1 ELSE 0 END),
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 30";
        cmd.Parameters.AddWithValue("@sid", sessionId);
        cmd.Parameters.AddWithValue("@cm", toCm);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            result.AvgFL_mm = GetFloatSafe(reader, 0);
            result.AvgFR_mm = GetFloatSafe(reader, 1);
            result.AvgRL_mm = GetFloatSafe(reader, 2);
            result.AvgRR_mm = GetFloatSafe(reader, 3);
            result.MinFL_mm = GetFloatSafe(reader, 4);
            result.MinFR_mm = GetFloatSafe(reader, 5);
            result.MinRL_mm = GetFloatSafe(reader, 6);
            result.MinRR_mm = GetFloatSafe(reader, 7);

            long bottomingFrames = GetLongSafe(reader, 8);
            long totalFrames = GetLongSafe(reader, 9);
            result.BottomingPct = totalFrames > 0 ? (float)bottomingFrames / totalFrames * 100 : 0;

            // Rake = rear avg - front avg
            float frontAvg = (result.AvgFL_mm + result.AvgFR_mm) / 2;
            float rearAvg = (result.AvgRL_mm + result.AvgRR_mm) / 2;
            result.Rake_mm = rearAvg - frontAvg;
        }

        return result;
    }

    #endregion

    #region Tyre Surface Analysis

    private TyreSurfaceAnalysisResult CalcTyreSurfaceAnalysis(DbConnection conn, long sessionId)
    {
        var result = new TyreSurfaceAnalysisResult();
        result.Wheels = new List<WheelSurfaceData>();

        string[] wheelNames = { "fl", "fr", "rl", "rr" };
        string[] wheelLabels = { L.Get("tyre.fl"), L.Get("tyre.fr"), L.Get("tyre.rl"), L.Get("tyre.rr") };

        for (int i = 0; i < 4; i++)
        {
            string w = wheelNames[i];
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT AVG(tyre_temp_left_{w}), AVG(tyre_temp_center_{w}), AVG(tyre_temp_right_{w}),
                       AVG(tyre_temp_{w}), AVG(tyre_pressure_{w})
                FROM telemetry WHERE session_id = @sid AND speed > 30
                AND tyre_temp_left_{w} > 0";
            cmd.Parameters.AddWithValue("@sid", sessionId);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                float inner = GetFloatSafe(reader, 0);
                float center = GetFloatSafe(reader, 1);
                float outer = GetFloatSafe(reader, 2);
                float overall = GetFloatSafe(reader, 3);
                float pressure = PressureBar(GetFloatSafe(reader, 4));

                // Auto-diagnosis
                string diagnosis = "";
                if (inner > 0 && outer > 0 && center > 0)
                {
                    if (inner > outer + 10) diagnosis = L.Get("ui.analysis.diag_camber_high");
                    else if (outer > inner + 10) diagnosis = L.Get("ui.analysis.diag_camber_low");
                    else if (center > (inner + outer) / 2 + 8) diagnosis = L.Get("ui.analysis.diag_over");
                    else if (center < (inner + outer) / 2 - 8) diagnosis = L.Get("ui.analysis.diag_under");
                    else diagnosis = L.Get("ui.analysis.diag_balanced");
                }

                result.Wheels.Add(new WheelSurfaceData
                {
                    Wheel = wheelLabels[i],
                    InnerTemp = inner,
                    CenterTemp = center,
                    OuterTemp = outer,
                    OverallTemp = overall,
                    Pressure = pressure,
                    Diagnosis = diagnosis
                });
            }
        }

        return result;
    }

    #endregion

    #region Driving Metrics

    private DrivingMetricsResult CalcDrivingMetrics(DbConnection conn, long sessionId, long totalFrames)
    {
        var result = new DrivingMetricsResult();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT SUM(CASE WHEN throttle > 0.95 THEN 1 ELSE 0 END) as full_throttle,
                   SUM(CASE WHEN throttle <= 0.05 AND brake <= 0.05 THEN 1 ELSE 0 END) as coasting,
                   SUM(CASE WHEN brake > 0.05 THEN 1 ELSE 0 END) as braking,
                   MAX(speed) as max_speed,
                   AVG(speed) as avg_speed,
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10";   // moving, as the throttle analysis: standing in the box is no coasting
        cmd.Parameters.AddWithValue("@sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            long fullThrottle = GetLongSafe(reader, 0);
            long coasting = GetLongSafe(reader, 1);
            long braking = GetLongSafe(reader, 2);
            result.MaxSpeed = GetFloatSafe(reader, 3) * MsToKmh;   // stored in m/s, reported in km/h
            result.AvgSpeed = GetFloatSafe(reader, 4) * MsToKmh;
            long total = GetLongSafe(reader, 5);

            if (total > 0)
            {
                result.FullThrottlePct = (float)fullThrottle / total * 100;
                result.CoastingPct = (float)coasting / total * 100;
                result.BrakingPct = (float)braking / total * 100;
            }
        }

        return result;
    }

    #endregion

    #region Sector Analysis

    private SectorAnalysisResult CalcSectorAnalysis(DbConnection conn, long sessionId)
    {
        var result = new SectorAnalysisResult();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT MIN(sector1), AVG(sector1),
                   MIN(sector2), AVG(sector2),
                   MIN(sector3), AVG(sector3)
            FROM lap_times WHERE session_id = @sid AND valid = 1
            AND sector1 > 0 AND sector2 > 0 AND sector3 > 0";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            result.BestSector1 = GetFloatSafe(reader, 0);
            result.AvgSector1 = GetFloatSafe(reader, 1);
            result.BestSector2 = GetFloatSafe(reader, 2);
            result.AvgSector2 = GetFloatSafe(reader, 3);
            result.BestSector3 = GetFloatSafe(reader, 4);
            result.AvgSector3 = GetFloatSafe(reader, 5);

            // Theoretical best = sum of best sectors
            result.TheoreticalBest = result.BestSector1 + result.BestSector2 + result.BestSector3;

            // Time loss per sector = avg - best
            result.TimeLossSector1 = result.AvgSector1 - result.BestSector1;
            result.TimeLossSector2 = result.AvgSector2 - result.BestSector2;
            result.TimeLossSector3 = result.AvgSector3 - result.BestSector3;
        }

        return result;
    }

    #endregion

    #region Corner Analysis

    /// <summary>
    /// The corners as Jack measures them (SessionCorners): the circuit's corner numbers and the same time lost as Jack on
    /// track and the AI coaches' tools (owner, 15 Oct 2026: everything says the same corner number). Null when Jack can't
    /// measure the session: no corner map for the track yet, or (after 30 days) only the fastest lap's telemetry kept.
    ///
    /// The old corner table (corner_passes) is no longer used here. It numbered its corners in braking order, and placed on
    /// Jack's map by its brake points only about half of them matched Jack's minimum speed there on the eval sessions
    /// (22 Oct 2026; Laguna Seca 421: 1 of 9): it counts braking zones that are not corners. No corner section rather than
    /// one with the wrong corners.
    /// </summary>
    private CornerAnalysisResult? CalcCornerAnalysis(long sessionId) =>
        SessionCorners.Measure(_store, (int)sessionId)?.ToCornerAnalysis() is { WorstCorners.Count: > 0 } corners ? corners : null;

    #endregion

    #region Safety Metrics

    private SafetyMetricsResult CalcSafetyMetrics(DbConnection conn, long sessionId, SessionAnalysis analysis)
    {
        var result = new SafetyMetricsResult();

        // Valid laps percentage
        if (analysis.LapTimes.Count > 0)
            result.ValidLapsPct = (float)analysis.ValidLaps.Count / analysis.LapTimes.Count * 100;

        // Offs and crashes only where the game reports them: Automobilista 2 gives the surface under each wheel and a crash
        // state, the other readers store 0. Until 21 October 2026 any wheel on a surface above 1 counted as off track (a kerb,
        // bumpy asphalt, the painted concrete) and every off (crash state 1) as a crash. The rule is the server's
        // track_surface.py now: TrackSurface.IsOff, and a crash is hitting something, spinning or rolling.
        result.SurfaceKnown = analysis.GameName.Contains("Automobilista", StringComparison.OrdinalIgnoreCase);
        result.DamageComparable = result.SurfaceKnown
            || analysis.GameName.Contains("Le Mans Ultimate", StringComparison.OrdinalIgnoreCase);
        if (result.SurfaceKnown)
        {
            long driving;
            using (var count = conn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM telemetry WHERE session_id = @sid AND speed > 10";
                count.Parameters.AddWithValue("@sid", sessionId);
                driving = Convert.ToInt64(count.ExecuteScalar() ?? 0L);
            }
            var offIds = FrameIds(conn, sessionId, "speed > 10 AND " + OffFrameSql());
            result.OffTrackPct = driving > 0 ? (float)offIds.Count / driving * 100 : 0;
            result.OffTrackEvents = CountEvents(offIds, OffGapFrames);
            result.CrashCount = CountEvents(FrameIds(conn, sessionId, $"crash_state >= {CrashFrom}"), CrashGapFrames);
        }

        // Damage total
        using var cmd4 = conn.CreateCommand();
        cmd4.CommandText = @"
            SELECT MAX(COALESCE(aero_damage, 0)), MAX(COALESCE(engine_damage, 0))
            FROM telemetry WHERE session_id = @sid";
        cmd4.Parameters.AddWithValue("@sid", sessionId);
        using var reader4 = cmd4.ExecuteReader();
        if (reader4.Read())
        {
            result.DamageTotal = GetFloatSafe(reader4, 0) + GetFloatSafe(reader4, 1);
        }

        // Crashes per hour
        float durationHrs = analysis.DurationMinutes / 60f;
        result.CrashesPerHour = durationHrs > 0 ? result.CrashCount / durationHrs : 0;

        return result;
    }

    #endregion

    // AMS2 crash states (SharedMemory.h): 1 is off track (counted as an off), 2 hit a large object, 3 spinning, 4 rolling
    private const int CrashFrom = 2;
    // Frames (the app saves about 20 a second) without the condition before a new off or crash counts
    private const int OffGapFrames = 20;
    private const int CrashGapFrames = 40;

    /// <summary>SQL for TrackSurface.IsOff on a telemetry row: three wheels without grip, or two with none on the track.</summary>
    internal static string OffFrameSql()
    {
        static string Count(IEnumerable<uint> codes)
        {
            string list = string.Join(",", codes);
            return string.Join(" + ", new[] { "fl", "fr", "rl", "rr" }.Select(w => $"(terrain_{w} IN ({list}))"));
        }
        string noGrip = Count(PitCrewSharp.Core.Coaching.TrackSurface.NoGripCodes);
        string track = Count(PitCrewSharp.Core.Coaching.TrackSurface.TrackCodes);
        return $"(({noGrip}) >= 3 OR (({noGrip}) >= 2 AND ({track}) = 0))";
    }

    private static List<long> FrameIds(DbConnection conn, long sessionId, string condition)
    {
        var ids = new List<long>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id FROM telemetry WHERE session_id = @sid AND {condition} ORDER BY id";
        cmd.Parameters.AddWithValue("@sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>Separate events among the frame ids where something happened: a new one after more than <paramref name="gap"/> frames without.</summary>
    internal static int CountEvents(IReadOnlyList<long> ids, int gap)
    {
        int events = 0;
        long last = long.MinValue;
        foreach (var id in ids)
        {
            if (last == long.MinValue || id - last > gap) events++;
            last = id;
        }
        return events;
    }

    #region Brake Temperature Analysis

    private BrakeTemperatureResult CalcBrakeTemperatures(DbConnection conn, long sessionId)
    {
        var result = new BrakeTemperatureResult();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT AVG(brake_temp_fl), AVG(brake_temp_fr), AVG(brake_temp_rl), AVG(brake_temp_rr),
                   MAX(brake_temp_fl), MAX(brake_temp_fr), MAX(brake_temp_rl), MAX(brake_temp_rr)
            FROM telemetry WHERE session_id = @sid AND speed > 30
            AND brake_temp_fl > 0";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            result.AvgFL = GetFloatSafe(reader, 0);
            result.AvgFR = GetFloatSafe(reader, 1);
            result.AvgRL = GetFloatSafe(reader, 2);
            result.AvgRR = GetFloatSafe(reader, 3);
            result.MaxFL = GetFloatSafe(reader, 4);
            result.MaxFR = GetFloatSafe(reader, 5);
            result.MaxRL = GetFloatSafe(reader, 6);
            result.MaxRR = GetFloatSafe(reader, 7);
        }

        return result;
    }

    #endregion

    #region Fuel Analysis

    private FuelAnalysisResult CalcFuelAnalysis(DbConnection conn, long sessionId, SessionAnalysis analysis)
    {
        var result = new FuelAnalysisResult();

        // First fuel reading
        using var cmd1 = conn.CreateCommand();
        cmd1.CommandText = @"SELECT fuel_level FROM telemetry
            WHERE session_id = @sid AND fuel_level > 0 ORDER BY id LIMIT 1";
        cmd1.Parameters.AddWithValue("@sid", sessionId);
        var startObj = cmd1.ExecuteScalar();
        result.FuelStart = startObj != null ? Convert.ToSingle(startObj) : 0;

        // Last fuel reading
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = @"SELECT fuel_level FROM telemetry
            WHERE session_id = @sid AND fuel_level > 0 ORDER BY id DESC LIMIT 1";
        cmd2.Parameters.AddWithValue("@sid", sessionId);
        var endObj = cmd2.ExecuteScalar();
        result.FuelEnd = endObj != null ? Convert.ToSingle(endObj) : 0;

        // Every reader stores the fuel as a share of the tank (0..1): in litres with the tank's size, when the session has it
        if (analysis.FuelCapacity > 0 && result.FuelStart <= 1.0f)
        {
            result.FuelStart *= analysis.FuelCapacity;
            result.FuelEnd *= analysis.FuelCapacity;
        }
        result.FuelUsedTotal = result.FuelStart - result.FuelEnd;
        // Per lap: the median of what each completed lap burned (an invalid lap burns fuel too); a refuel, a reset in the
        // garage, a restart or a pit lap does not count. Start minus end divided by the valid laps overstated it, or went
        // negative after a refuel.
        float perLap = MedianLapBurn(conn, sessionId, analysis.LapTimes);
        if (perLap > 0 && analysis.FuelCapacity > 0) perLap *= analysis.FuelCapacity;
        int laps = analysis.LapTimes.Count;
        result.FuelPerLap = perLap > 0 ? perLap : laps > 0 ? result.FuelUsedTotal / laps : 0;

        // Wet session
        result.IsWet = analysis.RainDensity > 0.1f;

        return result;
    }

    #endregion

    /// <summary>The median of the fuel burned within each completed lap (share of the tank), from the drops between frames;
    /// rises and jumps of 2 % or more left out. 0 without data.</summary>
    private static float MedianLapBurn(DbConnection conn, long sessionId, List<LapTimeEntry> laps)
    {
        var telLaps = laps.Select(l => l.LapNumber - 1).ToHashSet();   // lap_times = telemetry.lap + 1
        var perLap = new List<float>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT lap, SUM(d) FROM (
                SELECT lap, LAG(fuel_level) OVER (PARTITION BY lap ORDER BY id) - fuel_level AS d FROM telemetry
                WHERE session_id = @sid AND fuel_level IS NOT NULL)
            WHERE d > 0 AND d < 0.02 GROUP BY lap";
        cmd.Parameters.AddWithValue("@sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (!reader.IsDBNull(0) && !reader.IsDBNull(1) && telLaps.Contains(reader.GetInt32(0)))
                perLap.Add(Convert.ToSingle(reader.GetValue(1)));
        if (perLap.Count == 0) return 0f;
        perLap.Sort();
        return perLap[perLap.Count / 2];
    }

    #region Duration

    private float CalcDurationMinutes(DbConnection conn, long sessionId, SessionAnalysis analysis)
    {
        if (!string.IsNullOrEmpty(analysis.StartedAt) && !string.IsNullOrEmpty(analysis.EndedAt))
        {
            if (DateTime.TryParse(analysis.StartedAt, out var start) &&
                DateTime.TryParse(analysis.EndedAt, out var end))
            {
                return (float)(end - start).TotalMinutes;
            }
        }
        // Not ended properly (the app closed, a crash): from the first to the last telemetry row
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MIN(timestamp), MAX(timestamp) FROM telemetry WHERE session_id = @sid";
        cmd.Parameters.AddWithValue("@sid", sessionId);
        using var reader = cmd.ExecuteReader();
        if (reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1)
            && DateTime.TryParse(reader.GetString(0), out var first) && DateTime.TryParse(reader.GetString(1), out var last))
            return (float)Math.Max(0, (last - first).TotalMinutes);
        return 0;
    }

    #endregion

    #region Helpers

    private static float GetFloatSafe(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return 0;
        try { return reader.GetFloat(ordinal); }
        catch { return (float)reader.GetDouble(ordinal); }
    }

    private static long GetLongSafe(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return 0;
        return reader.GetInt64(ordinal);
    }

    #endregion
}

#region Data Models

public class SessionAnalysis
{
    public long SessionId { get; set; }
    public bool HasData { get; set; }

    // Session metadata
    public string Track { get; set; } = "";
    public string Car { get; set; } = "";
    public string SessionType { get; set; } = "";
    public string GameName { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string? EndedAt { get; set; }
    public float SetupBrakeBias { get; set; }
    public float SetupWingFront { get; set; }
    public float SetupWingRear { get; set; }
    public float FuelCapacity { get; set; }
    public float AmbientTemp { get; set; }
    public float TrackTemp { get; set; }
    public float RainDensity { get; set; }
    public float TrackLength { get; set; }
    public long TotalFrames { get; set; }

    // Lap times
    public List<LapTimeEntry> LapTimes { get; set; } = new();
    public List<LapTimeEntry> ValidLaps { get; set; } = new();
    public float BestLapTime { get; set; }
    public float WorstLapTime { get; set; }
    public float AvgLapTime { get; set; }
    public float LapTimeMAD { get; set; }
    /// <summary>How many laps the consistency was measured over (within 2 % of the best, or 7 % with fewer than three).</summary>
    public int ConsistencyLaps { get; set; }
    /// <summary>Standard deviation over the laps within 7 % of the best (the server's lap_consistency_std).</summary>
    public float LapTimeStd { get; set; }
    public string ConsistencyRating { get; set; } = "";
    public string LapTimeTrend { get; set; } = "";
    /// <summary>Second half minus first half of the comparable laps, in seconds; NaN with fewer than four.</summary>
    public float LapTimeTrendSeconds { get; set; } = float.NaN;
    public bool TrendImproving => LapTimeTrendSeconds < -0.3f;
    public bool TrendDeteriorating => LapTimeTrendSeconds > 0.3f;
    public List<LapDetail> LapTimesDetail { get; set; } = new();

    // Analysis results
    public BrakingAnalysisResult? BrakingAnalysis { get; set; }
    public ThrottleAnalysisResult? ThrottleAnalysis { get; set; }
    public SteeringAnalysisResult? SteeringAnalysis { get; set; }
    public GForceAnalysisResult? GForceAnalysis { get; set; }
    public TyreDegradationResult? TyreDegradation { get; set; }
    public RideHeightAnalysisResult? RideHeightAnalysis { get; set; }
    public TyreSurfaceAnalysisResult? TyreSurfaceAnalysis { get; set; }
    public DrivingMetricsResult? DrivingMetrics { get; set; }
    public SectorAnalysisResult? SectorAnalysis { get; set; }
    public CornerAnalysisResult? CornerAnalysis { get; set; }

    // Safety & setup analysis (for RatingCalculator + SetupAdvisor)
    public SafetyMetricsResult? SafetyMetrics { get; set; }
    public BrakeTemperatureResult? BrakeTemperatures { get; set; }
    public FuelAnalysisResult? FuelAnalysis { get; set; }
    public float DurationMinutes { get; set; }

    // Setup data from session (for SetupAdvisor)
    public float SetupTyrePressureFL { get; set; }
    public float SetupTyrePressureFR { get; set; }
    public float SetupTyrePressureRL { get; set; }
    public float SetupTyrePressureRR { get; set; }
    public int SetupAntiLock { get; set; }
    public int SetupTractionControl { get; set; }
    public float SetupRideHeightFL { get; set; }
    public float SetupRideHeightFR { get; set; }
    public float SetupRideHeightRL { get; set; }
    public float SetupRideHeightRR { get; set; }
}

public class LapTimeEntry
{
    public int LapNumber { get; set; }
    public float LapTime { get; set; }
    public float Sector1 { get; set; }
    public float Sector2 { get; set; }
    public float Sector3 { get; set; }
    public bool Valid { get; set; }
}

public class LapDetail
{
    public int Lap { get; set; }
    public float Time { get; set; }
    public float DeltaToBest { get; set; }
    public float Sector1 { get; set; }
    public float Sector2 { get; set; }
    public float Sector3 { get; set; }
}

public class BrakingAnalysisResult
{
    public float AvgBrakePressure { get; set; }
    public float MaxBrakePressure { get; set; }
    public float TrailBrakingRatio { get; set; }
    public float HeavyBrakingPct { get; set; }
    public float MediumBrakingPct { get; set; }
    public float LightBrakingPct { get; set; }
    public float BrakeThrottleOverlapPct { get; set; }
}

public class ThrottleAnalysisResult
{
    public float FullThrottlePct { get; set; }
    public float PartialThrottlePct { get; set; }
    public float LightThrottlePct { get; set; }
    public float CoastingPct { get; set; }
    public float AvgThrottleWhenAccelerating { get; set; }
}

public class SteeringAnalysisResult
{
    public float MaxSteeringAngle { get; set; }
    public float AvgSteeringAngle { get; set; }
    public float TurningRightPct { get; set; }
    public float TurningLeftPct { get; set; }
    public float StraightPct { get; set; }
}

public class GForceAnalysisResult
{
    public float MaxLateralG { get; set; }
    public float AvgLateralG { get; set; }
    public float MaxBrakingG { get; set; }
    public float MaxAccelerationG { get; set; }
}

public class TyreDegradationResult
{
    public List<TyreLapData> PerLapData { get; set; } = new();
    public string TempTrend { get; set; } = "";
    public float TotalWearFL { get; set; }
    public float TotalWearFR { get; set; }
    public float TotalWearRL { get; set; }
    public float TotalWearRR { get; set; }
}

public class TyreLapData
{
    public int Lap { get; set; }
    public float AvgTempFL { get; set; }
    public float AvgTempFR { get; set; }
    public float AvgTempRL { get; set; }
    public float AvgTempRR { get; set; }
    public float WearFL { get; set; }
    public float WearFR { get; set; }
    public float WearRL { get; set; }
    public float WearRR { get; set; }
}

public class RideHeightAnalysisResult
{
    public float AvgFL_mm { get; set; }
    public float AvgFR_mm { get; set; }
    public float AvgRL_mm { get; set; }
    public float AvgRR_mm { get; set; }
    public float MinFL_mm { get; set; }
    public float MinFR_mm { get; set; }
    public float MinRL_mm { get; set; }
    public float MinRR_mm { get; set; }
    public float BottomingPct { get; set; }
    public float Rake_mm { get; set; }
}

public class TyreSurfaceAnalysisResult
{
    public List<WheelSurfaceData> Wheels { get; set; } = new();
}

public class WheelSurfaceData
{
    public string Wheel { get; set; } = "";
    public float InnerTemp { get; set; }
    public float CenterTemp { get; set; }
    public float OuterTemp { get; set; }
    public float OverallTemp { get; set; }
    public float Pressure { get; set; }
    public string Diagnosis { get; set; } = "";
}

public class DrivingMetricsResult
{
    public float FullThrottlePct { get; set; }
    public float CoastingPct { get; set; }
    public float BrakingPct { get; set; }
    public float MaxSpeed { get; set; }
    public float AvgSpeed { get; set; }
}

public class SectorAnalysisResult
{
    public float BestSector1 { get; set; }
    public float AvgSector1 { get; set; }
    public float BestSector2 { get; set; }
    public float AvgSector2 { get; set; }
    public float BestSector3 { get; set; }
    public float AvgSector3 { get; set; }
    public float TheoreticalBest { get; set; }
    public float TimeLossSector1 { get; set; }
    public float TimeLossSector2 { get; set; }
    public float TimeLossSector3 { get; set; }
}

public class CornerAnalysisResult
{
    public List<CornerData> Corners { get; set; } = new();
    public List<CornerData> WorstCorners { get; set; } = new();

    /// <summary>The session's fastest corners joined into one lap (CombinedLap, s); 0 when there is none worth showing.</summary>
    public float CombinedLapTime { get; set; }
    /// <summary>How much that lap is under the session's best lap (s), and how many laps it is made of.</summary>
    public float CombinedGain { get; set; }
    public int CombinedLaps { get; set; }
    /// <summary>The corner where the best lap leaves the most to it (0 for none) and how much (s).</summary>
    public int CombinedMostCorner { get; set; }
    public float CombinedMostGain { get; set; }
}

public class CornerData
{
    public int CornerNumber { get; set; }
    public int Passes { get; set; }
    public float AvgEntrySpeed { get; set; }
    public float AvgApexSpeed { get; set; }
    public float AvgExitSpeed { get; set; }
    public float AvgMinSpeed { get; set; }
    public float BestApexTime { get; set; }
    public float AvgApexTime { get; set; }
    public float AvgBrakeDistance { get; set; }
    public float AvgBrakePressure { get; set; }
    public float AvgTrailBraking { get; set; }
    public float AvgMaxSteering { get; set; }
    public float TimeLoss { get; set; }
    /// <summary>What Jack finds different from the best pass here (CornerDiagnosis), as the AI tool's differs_from_best.</summary>
    public List<PitCrewSharp.Core.Coaching.FindingKind> Findings { get; set; } = new();
}

public class SafetyMetricsResult
{
    /// <summary>False for a game that reports neither the surface nor a crash state: offs and crashes are then unknown.</summary>
    public bool SurfaceKnown { get; set; } = true;
    /// <summary>Damage as a share 0..1 (AMS2, LMU); Assetto Corsa's raw damage points do not compare.</summary>
    public bool DamageComparable { get; set; } = true;
    public float OffTrackPct { get; set; }
    public int OffTrackEvents { get; set; }
    public int CrashCount { get; set; }
    public float CrashesPerHour { get; set; }
    public float DamageTotal { get; set; }
    public float ValidLapsPct { get; set; }
}

public class BrakeTemperatureResult
{
    public float AvgFL { get; set; }
    public float AvgFR { get; set; }
    public float AvgRL { get; set; }
    public float AvgRR { get; set; }
    public float MaxFL { get; set; }
    public float MaxFR { get; set; }
    public float MaxRL { get; set; }
    public float MaxRR { get; set; }
}

public class FuelAnalysisResult
{
    public float FuelStart { get; set; }
    public float FuelEnd { get; set; }
    public float FuelPerLap { get; set; }
    public float FuelUsedTotal { get; set; }
    public bool IsWet { get; set; }
}

#endregion
